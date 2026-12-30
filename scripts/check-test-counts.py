#!/usr/bin/env python3
"""Validate and summarize the suite's TRX results.

Read the newest report in `tests/<Project>/TestResults/` for each live test project. If reports
are absent or older than their assemblies, run the Release suite to produce them. CI passes
--no-run after running the whole solution without a filter. TRX describes the tests selected
for execution and cannot establish which other tests were discoverable. CI splits the suite in two
and passes --only and --except with the same project, so each leg answers for its own projects and
none is left out. Pass --self-check to exercise result discovery, project selection and staleness
checks against a synthetic tree.
"""

from __future__ import annotations

import argparse
import os
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TRX_GLOB = "tests/*/TestResults/*.trx"
PROJECT_GLOB = "tests/*/*.csproj"
TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def project_dirs(root: Path = ROOT) -> set[Path]:
    """Find the live test project directories under `tests/`."""
    return {csproj.parent for csproj in root.glob(PROJECT_GLOB)}


def select_projects(
    projects: set[Path], only: str | None = None, excluded: str | None = None
) -> set[Path]:
    """Narrow the live projects to one, or to all but one.

    An unknown name is an error rather than an empty or a full selection: after a rename, the two
    halves of a split suite would otherwise stop adding up to the whole.
    """
    name = only or excluded
    if name is None:
        return projects

    named = {project for project in projects if project.name == name}
    if not named:
        raise ValueError(f"No test project is named {name}.")
    return named if only else projects - named


def find_trx(root: Path = ROOT) -> tuple[list[Path], list[Path]]:
    """The newest TRX per live test project, plus the orphaned results directories skipped.

    Newest-per-project stops a stale results file from an earlier run voting. Live-project-only
    stops a *retired* project voting at all, which is a failure the newest-per-project rule cannot
    see and the staleness guard cannot either: `bin/`, `obj/` and `TestResults/` are gitignored, so
    moving a project to `attic/` leaves all three sitting in the working copy, and the leftover TRX
    is not older than the leftover DLL — it was written by the run that built it. On 2026-08-22 the
    leftovers of Parakeet.Engine.Sortformer.Tests and Parakeet.Engine.Marian.Tests added 46 and 31
    tests to a suite that no longer contains them, and the check reported 854 against a documented
    777 with every per-assembly line looking reasonable.

    The orphans are returned rather than dropped so the caller can name them. A directory silently
    ignored is a directory nobody deletes, and the next person to see a count they cannot explain
    should be told where the extra results came from.
    """
    live = project_dirs(root)
    newest: dict[Path, Path] = {}
    orphans: set[Path] = set()

    for path in root.glob(TRX_GLOB):
        directory = path.parent
        if directory.parent not in live:
            orphans.add(directory)
            continue
        if directory not in newest or path.stat().st_mtime > newest[directory].stat().st_mtime:
            newest[directory] = path

    return sorted(newest.values()), sorted(orphans)


def stale_trx(files: list[Path]) -> list[tuple[str, Path]]:
    """Results files older than the assembly they claim to count.

    Picking the newest TRX per project is not enough, and the gap is not hypothetical: a plain
    `dotnet test` writes no TRX at all, so after one this script reads whatever an earlier session
    left behind and reports it as today's number. On 2026-08-21 that made it pass three documents
    that were four tests out of date — the guard failing open, which is worse than no guard,
    because a green check is taken as an answer.

    The assembly's timestamp is the comparison because it is what was actually run: results that
    predate the binary describe a different binary. Sources are deliberately not compared — a source
    newer than the assembly is a stale *build*, which the suite fixes by rebuilding, and folding the
    two together would make this fail for a reason it cannot name precisely.
    """
    stale: list[tuple[str, Path]] = []
    for trx in files:
        project = trx.parent.parent
        built = [
            candidate for candidate in project.glob(f"bin/**/{project.name}.dll")
        ]
        if not built:
            # Nothing to compare against — a results file with no build beside it is a clone that
            # has been cleaned, not a stale number, and read_counters will still describe it.
            continue

        newest = max(candidate.stat().st_mtime for candidate in built)
        if newest > trx.stat().st_mtime:
            stale.append((project.name, trx))

    return sorted(stale)


def run_suite() -> None:
    print("TRX results are missing or stale. Running the Release suite.", flush=True)
    subprocess.run(
        [
            "dotnet", "test", "Uindosill.slnx",
            "--configuration", "Release",
            "--logger", "trx;LogFileName=results.trx",
        ],
        cwd=ROOT,
        check=True,
    )


def read_counters(files: list[Path]) -> tuple[dict[str, int], dict[str, int]]:
    """Sum the TRX counters, and key each project's total by its test project directory name."""
    totals = {"total": 0, "passed": 0, "failed": 0, "skipped": 0}
    per_project: dict[str, int] = {}

    for path in files:
        try:
            run = ET.parse(path).getroot()
        except (ET.ParseError, OSError) as error:
            raise ValueError(f"Cannot read TRX file {path}. {error}") from error

        if run.tag != f"{TRX_NS}TestRun":
            raise ValueError(f"{path} has no TRX <TestRun> root.")
        summary = run.find(f"{TRX_NS}ResultSummary")
        if summary is None:
            raise ValueError(f"{path} has no TRX <ResultSummary> element.")
        counters = summary.find(f"{TRX_NS}Counters")
        if counters is None:
            raise ValueError(f"{path} has no TRX <Counters> element.")

        try:
            total, executed, passed, failed = (
                int(counters.attrib[name]) for name in ("total", "executed", "passed", "failed")
            )
        except (KeyError, ValueError) as error:
            raise ValueError(f"{path} has missing or invalid TRX counters. {error}") from error
        if total == 0:
            raise ValueError(f"{path} reports zero tests.")
        if not 0 <= executed <= total or min(passed, failed) < 0 or passed + failed != executed:
            raise ValueError(f"{path} has inconsistent TRX counters.")

        results = run.find(f"{TRX_NS}Results")
        # The solution's xUnit reports have one flat result per test. Other TRX reporters may
        # include containers with nested data rows, which a count of top-level results cannot check.
        if results is not None and len(results) != total and all(
            row.tag == f"{TRX_NS}UnitTestResult" and row.find(f"{TRX_NS}InnerResults") is None
            for row in results
        ):
            raise ValueError(f"{path} reports {total} tests and contains {len(results)} individual results.")

        outcome = summary.get("outcome")
        if outcome not in ("Completed", "Passed") and not (outcome == "Failed" and failed):
            raise ValueError(f"{path} reports an unsuccessful TRX outcome ({outcome!r}).")

        totals["total"] += total
        totals["passed"] += passed
        totals["failed"] += failed
        # Skips are total-minus-executed rather than the notExecuted attribute, which xUnit's
        # dynamic skips (Assert.SkipUnless) leave at zero while still not executing the test.
        totals["skipped"] += total - executed

        # tests/<Project>/TestResults/results.trx
        per_project[path.parent.parent.name] = total

    return totals, per_project


def _fake_trx(path: Path, *, total: int, executed: int, mtime: float) -> None:
    """The smallest file read_counters will accept, at a chosen timestamp."""
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        # TRX_NS is the ElementTree `{uri}` form; the document wants the bare uri.
        f'<TestRun xmlns="{TRX_NS[1:-1]}">\n'
        '  <ResultSummary outcome="Completed">\n'
        f'    <Counters total="{total}" executed="{executed}" passed="{executed}" failed="0" />\n'
        "  </ResultSummary>\n"
        "</TestRun>\n",
        encoding="utf-8",
    )
    os.utime(path, (mtime, mtime))


def _fake_dll(path: Path, *, mtime: float) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(b"MZ")
    os.utime(path, (mtime, mtime))


def self_check() -> int:
    """Check TRX discovery and counters against a synthetic tree.

    Exercise a live project with two reports of different ages alongside a retired project's
    leftover report and build. Rebuild the assemblies to exercise staleness.

    It touches nothing outside a temporary directory and needs no toolchain, which is what makes it
    cheap enough for CI to run beside the real check.
    """
    checks: list[tuple[str, bool]] = []

    def expect(description: str, ok: bool) -> None:
        checks.append((description, ok))

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        live = root / "tests" / "Live.Tests"
        retired = root / "tests" / "Retired.Tests"

        # A live project: a csproj, an assembly, and two results files so newest-per-project has
        # something to choose between. The older one claims 99 tests; picking it would be loud.
        live.mkdir(parents=True, exist_ok=True)
        (live / "Live.Tests.csproj").write_text("<Project />\n", encoding="utf-8")
        _fake_dll(live / "bin" / "Release" / "net10.0" / "Live.Tests.dll", mtime=1000)
        _fake_trx(live / "TestResults" / "older.trx", total=99, executed=99, mtime=1500)
        _fake_trx(live / "TestResults" / "results.trx", total=7, executed=6, mtime=2000)

        # A retired project: no csproj, and a TRX that is *newer* than its own assembly, so the
        # staleness guard has nothing to say about it. This is the shape that reported 854.
        _fake_dll(retired / "bin" / "Release" / "net10.0" / "Retired.Tests.dll", mtime=1000)
        _fake_trx(retired / "TestResults" / "results.trx", total=46, executed=46, mtime=2000)

        expect("project_dirs sees only the project with a csproj", project_dirs(root) == {live})

        files, orphans = find_trx(root)
        expect(
            "find_trx returns one file, the newest of the live project's two",
            files == [live / "TestResults" / "results.trx"],
        )
        expect(
            "the retired project's TestResults is reported as an orphan",
            orphans == [retired / "TestResults"],
        )

        totals, per_project = read_counters(files)
        expect("the orphan's 46 tests stay out of the total", totals["total"] == 7)
        expect("skipped is total minus executed", totals["skipped"] == 1)
        expect("the orphan contributes no per-assembly line", per_project == {"Live.Tests": 7})

        expect("results newer than their assembly are not stale", stale_trx(files) == [])

        # Splitting the suite across CI legs is only sound while the two selections make a whole.
        (root / "tests" / "Other.Tests").mkdir()
        (root / "tests" / "Other.Tests" / "Other.Tests.csproj").write_text("<Project />\n", encoding="utf-8")
        everything = project_dirs(root)
        only = select_projects(everything, only="Live.Tests")
        others = select_projects(everything, excluded="Live.Tests")
        expect(
            "--only and --except split the projects with no gap or overlap",
            only == {live} and only | others == everything and not only & others,
        )
        for option in ("only", "excluded"):
            try:
                select_projects(everything, **{option: "Renamed.Tests"})
                refused = False
            except ValueError:
                refused = True
            expect(f"an unknown project is refused as {option}", refused)

        # The live assembly is rebuilt: the guard from 7abad16 must still fire.
        os.utime(live / "bin" / "Release" / "net10.0" / "Live.Tests.dll", (3000, 3000))
        expect(
            "a rebuilt live assembly makes its results stale",
            [name for name, _ in stale_trx(files)] == ["Live.Tests"],
        )

        # And the orphan cannot fail the run either, however old its leftovers are: it is excluded
        # before staleness is considered at all.
        os.utime(retired / "bin" / "Release" / "net10.0" / "Retired.Tests.dll", (9000, 9000))
        files, orphans = find_trx(root)
        expect(
            "an orphan with a rebuilt assembly is still only an orphan",
            [name for name, _ in stale_trx(files)] == ["Live.Tests"]
            and orphans == [retired / "TestResults"],
        )

    for description, ok in checks:
        print(f"  {'ok  ' if ok else 'FAIL'}  {description}")

    failed = [description for description, ok in checks if not ok]
    if failed:
        print(f"\n::error::{len(failed)} of {len(checks)} self-checks failed.")
        return 1

    print(f"\nAll {len(checks)} self-checks passed.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument(
        "--no-run",
        action="store_true",
        help="validate existing TRX files without running the suite",
    )
    parser.add_argument(
        "--self-check",
        action="store_true",
        help="check TRX discovery and counters against a synthetic tree and exit",
    )
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--only", metavar="PROJECT", help="validate this test project alone")
    selection.add_argument(
        "--except", dest="excluded", metavar="PROJECT", help="validate every test project but this one"
    )
    args = parser.parse_args()

    if args.self_check:
        return self_check()
    if (args.only or args.excluded) and not args.no_run:
        parser.error("--only and --except validate existing reports. Pass --no-run with them.")

    try:
        projects = select_projects(project_dirs(), args.only, args.excluded)
    except ValueError as error:
        print(f"::error::{error}")
        return 1

    files, orphans = find_trx()
    files = [path for path in files if path.parent.parent in projects]
    stale = stale_trx(files)

    if projects and not args.no_run and (len(files) < len(projects) or stale):
        try:
            run_suite()
        except subprocess.CalledProcessError as error:
            print(f"::error::The Release suite exited with status {error.returncode}.")
            return 1
        files, orphans = find_trx()
        stale = stale_trx(files)

    # Named, not merely skipped: the leftovers of a retired project are invisible to `git status`
    # and this is the only place that looks at them.
    if orphans:
        listed = ", ".join(str(d.relative_to(ROOT)).replace("\\", "/") for d in orphans)
        print(f"note: ignoring orphaned test results in {listed} (no *.csproj beside them).")

    if not projects:
        print(f"::error::No test projects found under {PROJECT_GLOB}.")
        return 1

    if not files:
        print(f"::error::No TRX files under {TRX_GLOB}. Run the suite with --logger trx first.")
        return 1

    if stale:
        for project, trx in stale:
            print(
                f"::error::{trx.relative_to(ROOT)} is older than the {project} assembly it would "
                f"be counted as, so it describes a build that no longer exists."
            )
        print(
            "::error::Run `dotnet test Uindosill.slnx -c Release --logger trx` and check again. "
            "A plain `dotnet test` writes no results file, which is how these came to be stale."
        )
        return 1

    reported = {path.parent.parent for path in files}
    missing = sorted(project.name for project in projects - reported)
    if missing:
        print(f"::error::No test results for {', '.join(missing)}. Run the whole suite with --logger trx.")
        return 1

    try:
        totals, per_project = read_counters(files)
    except ValueError as error:
        print(f"::error::{error}")
        return 1

    report = (
        f"{totals['total']} tests: {totals['passed']} passed, {totals['skipped']} skipped, "
        f"{totals['failed']} failed, across {len(files)} assemblies."
    )
    print(report)
    for name, count in sorted(per_project.items()):
        print(f"  {count:>5}  {name}")

    if summary_path := os.environ.get("GITHUB_STEP_SUMMARY"):
        with Path(summary_path).open("a", encoding="utf-8") as summary:
            summary.write(f"### Test results\n\n{report}\n\n")

    if totals["failed"]:
        print("::error::The TRX results contain failed tests.")
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
