#!/usr/bin/env python3
"""Hold the test counts written into the documentation against the counts the suite reports.

Compare current README and phase status counts to the whole suite and the CLI assembly.
On Linux, check the documented Linux result. On Windows, check the distinct Windows CI
expectation. Missing or duplicate current claims fail the guard.

Dated milestone records in PHASES and UNPROVEN describe runs at earlier revisions. They
keep those results even as the current suite grows.

Reads the TRX files `dotnet test --logger trx` leaves under `tests/*/TestResults/`, and runs the
suite itself if none are there — or if the ones there are older than the assemblies they would be
counted as, which is the same situation wearing a green tick. Pass --no-run to fail instead, which
is what CI does: the workflow has already run the tests by this point, and a silent re-run would
hide a reordered job.

Only a directory whose project still exists is counted — `tests/<Project>/TestResults/` beside a
`tests/<Project>/*.csproj`. Retiring a project moves the sources to `attic/` and leaves its
gitignored `bin/`, `obj/` and `TestResults/` behind in the working copy, where the leftover TRX and
the leftover DLL are perfectly consistent with each other and sail through the staleness guard
above. Pass --self-check to exercise that rule against a synthetic tree.
"""

from __future__ import annotations

import argparse
import contextlib
import io
import os
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TRX_GLOB = "tests/*/TestResults/*.trx"
PROJECT_GLOB = "tests/*/*.csproj"
TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"

# Each claim names its file, optional level-two heading prefix, and the TRX counters captured.
README = "README.md"
PHASES = "docs/PHASES.md"
CORE = "Phase 1 — core"
CLI = "Phase 3 — CLI"
CLAIMS = (
    (README, None, r"(?m)^\| \*\*Current source: (\d+) tests\*\* \|", ("total",)),
    (PHASES, CORE, r"The current Release suite has (\d+) tests\.", ("total",)),
    (PHASES, CLI, r"The suite includes (\d+) CLI tests\.", ("Parakeet.Cli.Tests",)),
)
PASS_SKIP = ("passed", "skipped")
LINUX_PASS_SKIP = (
    (README, None, r"(?m)^\| \*\*Current source:[^\n]*? (\d+) passed and (\d+) skipped on Linux", PASS_SKIP),
    (PHASES, CORE, r"In the offline Linux run,\s+(\d+) passed and (\d+) skipped\.", PASS_SKIP),
)
WINDOWS_PASS_SKIP = (
    (PHASES, CORE, r"The Windows CI expectation is (\d+) passed,\s+(\d+) skipped\.", PASS_SKIP),
)


def project_dirs(root: Path = ROOT) -> set[Path]:
    """The test projects that still exist: the directories under `tests/` holding a `*.csproj`.

    This is the same set the `missing` check uses, and it is deliberately the same set: a project
    counts if and only if it is one the solution can build.
    """
    return {csproj.parent for csproj in root.glob(PROJECT_GLOB)}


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
    print("No TRX files found; running the suite to produce them.", flush=True)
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
        counters = ET.parse(path).getroot().find(f"{TRX_NS}ResultSummary/{TRX_NS}Counters")
        if counters is None:
            sys.exit(f"error: {path} has no <Counters> element; is it a TRX file?")

        total = int(counters.get("total", 0))
        executed = int(counters.get("executed", 0))
        totals["total"] += total
        totals["passed"] += int(counters.get("passed", 0))
        totals["failed"] += int(counters.get("failed", 0))
        # Skips are total-minus-executed rather than the notExecuted attribute, which xUnit's
        # dynamic skips (Assert.SkipUnless) leave at zero while still not executing the test.
        totals["skipped"] += total - executed

        # tests/<Project>/TestResults/results.trx
        per_project[path.parent.parent.name] = total

    return totals, per_project


def line_of(text: str, offset: int) -> int:
    return text.count("\n", 0, offset) + 1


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
    """Check result discovery and documented counts against a synthetic tree.

    Every failure this script guards against needs a working copy in a specific state — a retired
    project's leftovers, a results file older than its assembly — and a checkout is in exactly one
    state at a time. So the states are built here instead: a live project with two results files of
    different ages, and beside it the gitignored remains of a retired one, consistent with
    themselves and belonging to nothing.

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

        (root / "docs").mkdir()
        phases = root / "docs/PHASES.md"
        live_readme = "| **Current source: 7 tests** | 6 passed and 1 skipped on Linux. |"
        historical = ("## The honest summary\nOn 2026-08-25, 900 tests ran, with 895 passed and 5 skipped.\n"
                      "At the time the suite included 100 CLI tests. Windows run recorded 894 passed, 6 skipped.\n")
        current = (
            "## Phase 1 — core — **DONE**\n"
            "The current Release suite has 7 tests. In the offline Linux run,\n6 passed and 1 skipped. "
            "The Windows CI expectation is 7 passed, 0 skipped.\n"
            "## Phase 3 — CLI — **DONE**\nThe suite includes 3 CLI tests.\n"
        )
        phases.write_text(current + historical, encoding="utf-8")
        expected = {**totals, "Parakeet.Cli.Tests": 3}
        readme = root / "README.md"
        for text, status in [
            (live_readme, 0),
            (live_readme.replace("7 tests", "6 tests"), 1),
            (live_readme.replace("6 passed", "5 passed"), 1),
            ("no count", 1),
        ]:
            readme.write_text(text, encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as output:
                result = check_claims(root, expected, windows=False)
            expect(
                f"README.md with '{text}' is {'accepted' if status == 0 else 'rejected'}",
                result == status and "README.md" in output.getvalue(),
            )

        readme.write_text(live_readme, encoding="utf-8")
        windows_expected = {**expected, "passed": 7, "skipped": 0}
        with contextlib.redirect_stdout(io.StringIO()):
            expect("Windows checks its own pass and skip expectation", check_claims(root, windows_expected, windows=True) == 0)
            expect("Windows rejects Linux counts", check_claims(root, expected, windows=True) == 1)
            expect("Linux rejects Windows counts", check_claims(root, windows_expected, windows=False) == 1)
            phases.write_text(current.replace("The Windows CI expectation is 7 passed, 0 skipped.", "") + historical, encoding="utf-8")
            expect("Windows requires its own current expectation", check_claims(root, windows_expected, windows=True) == 1)
            phases.write_text(current.replace("Phase 3 — CLI", "Unrelated section") + historical, encoding="utf-8")
            expect("A historical CLI count cannot replace a removed current status section", check_claims(root, expected, windows=False) == 1)
            phases.write_text(current.replace("The suite includes 3 CLI tests.", "The suite includes 2 CLI tests.") + historical, encoding="utf-8")
            expect("A stale current CLI count fails even with archival figures present", check_claims(root, expected, windows=False) == 1)
            phases.write_text(current.replace("The suite includes 3 CLI tests.", "The suite includes 3 CLI tests. The suite includes 4 CLI tests.") + historical, encoding="utf-8")
            expect("Two competing claims in the same live section fail", check_claims(root, expected, windows=False) == 1)

        expect("results newer than their assembly are not stale", stale_trx(files) == [])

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
        help="fail if no TRX files exist rather than running the suite to produce them",
    )
    parser.add_argument(
        "--self-check",
        action="store_true",
        help="check TRX discovery and documented counts against a synthetic tree and exit",
    )
    args = parser.parse_args()

    if args.self_check:
        return self_check()

    files, orphans = find_trx()
    stale = stale_trx(files)

    # Missing and stale are the same situation — there are no results for the code as it stands —
    # so they get the same treatment: run the suite, unless the caller said not to.
    if (not files or stale) and not args.no_run:
        run_suite()
        files, orphans = find_trx()
        stale = stale_trx(files)

    # Named, not merely skipped: the leftovers of a retired project are invisible to `git status`
    # and this is the only place that looks at them.
    if orphans:
        listed = ", ".join(str(d.relative_to(ROOT)).replace("\\", "/") for d in orphans)
        print(f"note: not counting {listed} — no *.csproj beside them, so they are a retired "
              f"project's leftovers rather than results.")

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

    totals, per_project = read_counters(files)

    # A project whose results are missing makes every total here too low, and the documents would
    # be blamed for it. Fail on the real cause instead: this is a partial run, not a stale number.
    missing = sorted({d.name for d in project_dirs()} - per_project.keys())
    if missing:
        print(
            f"::error::No test results for {', '.join(missing)}. That is a partial run rather "
            f"than a stale document — run the whole suite before checking the counts."
        )
        return 1

    print(
        f"{totals['total']} tests: {totals['passed']} passed, {totals['skipped']} skipped, "
        f"{totals['failed']} failed, across {len(files)} assemblies"
    )
    for name, count in sorted(per_project.items()):
        print(f"  {count:>5}  {name}")
    print()

    return check_claims(ROOT, {**totals, **per_project}, windows=os.name == "nt")


def check_claims(root: Path, expected: dict[str, int], *, windows: bool) -> int:
    annotate = os.environ.get("GITHUB_ACTIONS") == "true"
    failures = 0
    pass_skip = WINDOWS_PASS_SKIP if windows else LINUX_PASS_SKIP

    for relative, heading, pattern, counters in (*CLAIMS, *pass_skip):
        text = (root / relative).read_text(encoding="utf-8")
        scope, offset = text, 0
        if heading is not None:
            headings = list(re.finditer(
                rf"^## {re.escape(heading)}(?= —|$)[^\n]*\n(.*?)(?=^## |\Z)",
                text,
                flags=re.MULTILINE | re.DOTALL,
            ))
            if len(headings) != 1:
                failures += 1
                message = f"{relative} requires one current section for {heading}, found {len(headings)}."
                print(f"::error file={relative}::{message}" if annotate else f"FAIL  {message}")
                continue
            scope, offset = headings[0].group(1), headings[0].start(1)

        matches = list(re.finditer(pattern, scope))
        if len(matches) != 1:
            failures += 1
            message = f"{relative} requires one current claim matching /{pattern}/, found {len(matches)}."
            print(f"::error file={relative}::{message}" if annotate else f"FAIL  {message}")
            continue

        match = matches[0]
        line = line_of(text, offset + match.start())
        claimed = [int(group) for group in match.groups()]
        want = [expected[counter] for counter in counters]
        phrase = " ".join(match.group(0).split())

        if claimed == want:
            print(f"  ok    {relative}:{line}  \"{phrase}\"")
            continue

        failures += 1
        detail = ", ".join(
            f"{counter} is {right}, document says {left}"
            for counter, left, right in zip(counters, claimed, want)
            if left != right
        )
        message = f"\"{phrase}\" is out of date: {detail}."
        print(
            f"::error file={relative},line={line}::{message}"
            if annotate
            else f"  FAIL  {relative}:{line}  {message}"
        )

    if failures:
        print(f"\n{failures} stale test count(s). Update the documents to the numbers above.")
        return 1

    print("\nEvery documented test count matches the suite.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
