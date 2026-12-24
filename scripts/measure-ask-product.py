#!/usr/bin/env python3
"""Run the Ask view model against pinned synthetic transcripts and report observed outputs."""
import argparse
import hashlib
import itertools
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "tests/fixtures/ask-evaluation/cases.json"
PROJECT = "tests/Parakeet.App.Tests"
FILTER = "FullyQualifiedName~AskProductEvaluationTests.EvaluateAskProductPath"


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def write_json(path, payload):
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def long_recording():
    themes = ("public services", "transport operations", "safety planning")
    facts = {
        1: "The team opened a community clinic.",
        41: "The team moved the depot to the waterfront.",
        80: "The team closed the final safety review.",
    }
    # A recording longer than one section and the automatic whole-transcript threshold.
    # Repeat neutral material with no additional required facts or accidental answer spans.
    sentences = (
        "The committee reviewed routine business and asked everyone to verify the paperwork. ",
        "Several members discussed ordinary scheduling and recalled the usual review process. ",
        "This recurring agenda item did not result in any additional decisions. ",
    )
    segments = []
    for index in range(1, 81):
        topic = themes[(index - 1) // 27]
        background = f"The next agenda item concerned {topic}. " + "".join(sentences) * 7
        segments.append([(index - 1) * 140, "Chair", facts.get(index, "") + (" " if index in facts else "") + background])
    return {"language": "en", "segments": segments}


def write_fixtures(output, requested):
    fixtures = output / "fixtures"
    fixtures.mkdir(exist_ok=True)
    source = read_json(FIXTURE)
    source["recordings"]["long"] = long_recording()
    all_conversations = source["conversations"]
    conversations = [case for case in all_conversations if not requested or case["id"] in requested]
    missing = set(requested) - {case["id"] for case in conversations}
    if missing:
        raise ValueError("Unknown --case id(s) " + ", ".join(sorted(missing)))

    for recording in dict.fromkeys(case["recording"] for case in conversations):
        doc = source["recordings"][recording]
        segments = [{"start": start, "end": start + 10, "speaker": speaker, "text": text}
                    for start, speaker, text in doc["segments"]]
        pin_bytes = "".join(f"{s['start']}\n{s['end']}\n{s['text']}\n" for s in segments).encode("utf-8")
        sha = hashlib.sha256(pin_bytes).hexdigest()
        path = fixtures / f"{recording}.json"
        write_json(path, {"source": f"Synthetic {recording}", "language": doc["language"],
                          "audioDurationSec": segments[-1]["end"], "segments": segments})
        recall = []
        for case in (case for case in conversations if case["recording"] == recording):
            case.update(transcriptPath=str(path), sha256=sha)
            for turn in case["turns"]:
                gold = dict(turn["gold"])
                facts = gold.pop("facts", [])
                gold["requiredFacts"] = facts
                gold["segments"] = [span for fact in facts for span in fact["alternatives"]]
                recall.append({**turn, "gold": gold})
        write_json(fixtures / f"{recording}-questions.json", {
            "status": "labelled", "transcript": {"segments": len(segments), "sha256": sha}, "questions": recall,
        })
    return conversations


def _ppid_children_map(proc):
    children_by_ppid = {}
    try:
        entries = list(proc.iterdir())
    except OSError:
        return children_by_ppid
    for entry in entries:
        if not entry.name.isdigit():
            continue
        try:
            status = (entry / "status").read_bytes()
        except OSError:
            continue
        for line in status.splitlines():
            if line.startswith(b"PPid:"):
                parts = line.split()
                if len(parts) >= 2:
                    children_by_ppid.setdefault(int(parts[1]), []).append(int(entry.name))
                break
    return children_by_ppid


def _task_children(root):
    children = []
    saw_children_file = False
    saw_live_task_without_children = False
    for attempt in range(2):
        churned = False
        try:
            tasks = list((root / "task").iterdir())
        except OSError:
            return children, saw_children_file or not root.is_dir()
        for task in tasks:
            try:
                children.extend(map(int, (task / "children").read_bytes().split()))
                saw_children_file = True
            except FileNotFoundError:
                if task.is_dir():
                    saw_live_task_without_children = True
                else:
                    churned = True
            except OSError:
                churned = True
        if not churned or attempt == 1:
            break
    return children, saw_children_file or not saw_live_task_without_children


def linux_rss_bytes(pid, proc=Path("/proc")):
    """Snapshot of the dotnet/test/native subprocesses. Linux RSS includes shared pages."""
    if not proc.is_dir():
        return None
    total = 0
    sampled = False
    pending = [pid]
    seen = set()
    ppid_map = None
    while pending:
        current = pending.pop()
        if current in seen:
            continue
        seen.add(current)
        root = proc / str(current)
        try:
            status = (root / "status").read_bytes()
        except OSError:
            continue
        for line in status.splitlines():
            if line.startswith(b"VmRSS:"):
                parts = line.split()
                if len(parts) >= 2:
                    total += int(parts[1]) * 1024
                    sampled = True
                break
        # Linux lists children under their spawning thread. A testhost worker can
        # launch llama-server, and its child can move to another thread as it exits.
        children, used_task_children = _task_children(root)
        if not used_task_children:
            if ppid_map is None:
                ppid_map = _ppid_children_map(proc)
            children.extend(ppid_map.get(current, ()))
        for child in children:
            if child not in seen:
                pending.append(child)
    return total if sampled else None


def run_logged(args, cwd, env, log, sample=False):
    clock = time.monotonic()
    peak = None
    with log.open("w", encoding="utf-8") as stream:
        with subprocess.Popen(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT) as child:
            if sample:
                while True:
                    rss = linux_rss_bytes(child.pid)
                    if rss is not None:
                        peak = max(peak or 0, rss)
                    try:
                        child.wait(timeout=0.25)
                        break
                    except subprocess.TimeoutExpired:
                        continue
            code = child.wait()
    if code:
        raise RuntimeError(f"Command exited {code}. See {log}")
    return {"elapsedSeconds": time.monotonic() - clock, "sampledProcessTreePeakRssBytes": peak,
            "sampleIntervalSeconds": 0.25 if peak is not None else None}


def span_ids(spans):
    return {index for start, end in spans for index in range(start, end + 1)}


def fact_coverage(facts, spans):
    if not facts:
        return None
    covered = span_ids(spans)
    return sum(any(set(range(a, b + 1)) <= covered for a, b in fact["alternatives"]) for fact in facts) / len(facts)


def section_segments(turn):
    return span_ids((window["firstSegment"], window["lastSegment"])
                    for call in turn["calls"] if call["stage"] == "Section"
                    for window in call["evidence"])


def annotate(turn, segment_count):
    facts = turn["gold"].get("facts", [])
    calls = turn["calls"]
    evidence = [(row["firstSegment"], row["lastSegment"]) for row in turn["evidence"] or []]
    cited = [(citation["startSegment"], citation["endSegment"])
             for claim in turn["claims"] for citation in claim["parsedCitations"]
             if citation["startSegment"] and citation["endSegment"]
             and 1 <= citation["startSegment"] <= citation["endSegment"] <= segment_count]
    sections = section_segments(turn)
    turn["mode"] = calls[-1]["mode"] if calls else None
    turn["languageHint"] = calls[-1]["language"] if calls else None
    turn["selectedFactCoverage"] = fact_coverage(facts, evidence)
    turn["emittedCitationFactCoverage"] = fact_coverage(facts, cited)
    turn["emittedClaimCount"] = len(turn["claims"])
    anchored = [(citation["startSegment"], citation["endSegment"])
                for claim in turn["claims"]
                for citation, chip in zip(claim["parsedCitations"], claim["citations"])
                if citation["startSegment"] and citation["endSegment"] and chip["isResolved"]]
    turn["playableCitationFactCoverage"] = fact_coverage(facts, anchored)
    turn["sectionTranscriptCoverage"] = len(sections) / segment_count if sections else None

    expected = turn["gold"].get("previous")
    if expected or turn["gold"].get("checkPrevious"):
        turn["historyMatches"] = (turn["previousTurn"] or {}).get("speaker") == expected
    else:
        turn["historyMatches"] = None
    # A repeated request over an identical section can be retried for different reasons.
    # Include the raw per-call records so a reviewer can distinguish corrections from growth.
    key = [tuple((row["firstSegment"], row["lastSegment"]) for row in call["evidence"])
           for call in calls if call["stage"] == "Section"]
    turn["repeatedSectionRequests"] = len(key) - len(set(key)) if key else None
    turn["expectedOutcome"] = "abstain" if turn["gold"].get("abstain") else "answerable" if facts else "diagnostic"
    return turn


def process_report(path, metadata):
    report = read_json(path)
    report["process"] = {**metadata, "platform": platform.platform(), "machine": platform.machine()}
    scored = []
    for conversation in report["conversations"]:
        segment_count = len(read_json(Path(conversation["transcriptPath"]))["segments"])
        turns = []
        for item in conversation["turns"]:
            turn = annotate(item["result"], segment_count)
            turn["broader"] = annotate(item["broader"], segment_count) if item["broader"] else None
            continuation = item.get("continuation")
            if continuation:
                continued = annotate(continuation["result"], segment_count)
                first_sections, continued_sections = map(section_segments, (turn, continued))
                continuation["rereadSegmentCount"] = len(first_sections & continued_sections)
                continuation["combinedSectionCoverage"] = len(first_sections | continued_sections) / segment_count
            turn["continuation"] = continuation
            turns.append(turn)
        conversation["turns"] = turns
        scored.extend(t for t in turns if t["expectedOutcome"] != "diagnostic")

    counts = {status: sum(t["disposition"] == status for t in scored)
              for status in ("answered", "abstained", "unverified", "failed", "empty")}
    # Fault injection is useful for checking status handling, but those replies cannot measure model quality.
    metrics = [t for t in scored if report["model"]["file"] or t["kind"] != "contradiction"]
    true = sum(t["expectedOutcome"] == "abstain" and t["disposition"] == "abstained" for t in metrics)
    predictions = sum(t["disposition"] == "abstained" for t in metrics)
    expected = sum(t["expectedOutcome"] == "abstain" for t in metrics)
    report["metrics"] = {"dispositions": counts, "abstention": {
        "truePositive": true, "predictedAbstentions": predictions, "expectedAbstentions": expected,
        "precision": true / predictions if predictions else None,
        "recall": true / expected if expected else None,
    }}
    write_json(path, report)
    return report


def resumed_summary_matches(row):
    resume = row["continuation"]
    if row["disposition"] != "failed" or row["canCopy"] or not resume:
        return False
    continued = resume["result"]
    return (resume["sameEntry"] and resume["additionalModelLoads"] == 0 and resume["rereadSegmentCount"] == 0
            and resume["combinedSectionCoverage"] == 1
            and continued["disposition"] == "answered" and continued["canCopy"]
            and continued["coverageNotice"] and continued["coverageNotice"] in (continued["copied"] or "")
            and len(continued["calls"][-1]["omittedRanges"] or []) == 1
            and continued["playableCitationFactCoverage"] == 2 / 3)


def verify_candidate(results):
    turns = {turn["id"]: turn for conv in results["conversations"] for turn in conv["turns"]}
    checks = {
        "atlas-decision-budget": lambda row: row["selectedFactCoverage"] == row["playableCitationFactCoverage"] == 1,
        "supplier-final": lambda row: row["selectedFactCoverage"] == row["playableCitationFactCoverage"] == 1,
        "followup": lambda row: row["historyMatches"] and row["playableCitationFactCoverage"] == 1,
        "switch-topic": lambda row: row["historyMatches"],
        "followup-after-switch": lambda row: row["historyMatches"] and row["playableCitationFactCoverage"] == 1,
        "unknown-amount": lambda row: row["disposition"] == "abstained",
        "spanish-summary": lambda row: row["mode"] == "WholeTranscript" and row["languageHint"] == "es",
        "japanese-question": lambda row: row["languageHint"] == "ja" and row["selectedFactCoverage"] == 1,
        "wrong-signed-quote": lambda row: row["disposition"] == "unverified",
        "invalid-history": lambda row: row["historyMatches"] is True,
        "long-coverage": lambda row: row["sectionTranscriptCoverage"] == 1 and row["emittedCitationFactCoverage"] == 1,
        "long-recovery": lambda row: row["sectionTranscriptCoverage"] == 1 and (row["repeatedSectionRequests"] or 0) >= 1
                                     and row["emittedCitationFactCoverage"] == 1,
        "long-partial": lambda row: row["disposition"] == "answered" and row["calls"][-1]["omittedRanges"]
                                    and 0 < row["emittedCitationFactCoverage"] < 1,
        "long-resume": resumed_summary_matches,
        "broader-scope": lambda row: row["broader"] and row["broader"]["mode"] == "WholeTranscript"
                                     and row["broader"]["selectedFactCoverage"] == 1,
    }
    return [key for key, test in checks.items() if key in turns and not test(turns[key])]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=ROOT, help="checkout to execute, with the lab C# test installed")
    parser.add_argument("--output", type=Path, help="results directory (default: temporary directory)")
    parser.add_argument("--case", action="append", default=[], help="conversation id to include; repeat as needed")
    parser.add_argument("--depth", action="append", type=int, choices=(4, 6, 8), help="evidence depth; default: 4, 6, 8")
    parser.add_argument("--mode", action="append", choices=("Automatic", "Retrieval", "WholeTranscript"), help="routing mode; default: Automatic")
    parser.add_argument("--model", action="append", type=Path, help="installed answering GGUF to compare; default: scripted")
    parser.add_argument("--server-root", type=Path, help="runtime llm directory containing cpu, vulkan or cuda")
    parser.add_argument("--backend", choices=("Cpu", "Vulkan", "Cuda"), default="Cpu")
    parser.add_argument("--think", action="store_true")
    parser.add_argument("--draft", action="store_true", help="use an installed compatible draft head if found")
    parser.add_argument("--expert-placement", choices=("Automatic", "SystemMemory", "Device"), default="Automatic")
    parser.add_argument("--no-build", action="store_true", help="use the existing Release build of App.Tests")
    parser.add_argument("--fixtures-only", action="store_true", help="write pinned transcript and gold JSON for RecallOnly")
    parser.add_argument("--verify", action="store_true", help="assert selected candidate scripted regressions")
    args = parser.parse_args()
    if args.model:
        if not args.server_root or not all(p.is_file() and p.suffix.lower() == ".gguf" for p in args.model):
            parser.error("--model requires existing GGUF file(s) and --server-root")
        server = args.server_root / args.backend.lower() / ("llama-server.exe" if os.name == "nt" else "llama-server")
        if not server.is_file():
            parser.error(f"Installed llama-server executable was not found at {server}")
    if args.verify and (args.model or args.mode and args.mode != ["Automatic"]):
        parser.error("--verify requires scripted responses and Automatic routing")

    output = args.output.resolve() if args.output else Path(tempfile.mkdtemp(prefix="uindosill-ask-eval-"))
    output.mkdir(parents=True, exist_ok=True)
    try:
        conversations = write_fixtures(output, args.case)
        if args.fixtures_only:
            print(output / "fixtures")
            return
        repo = args.repo.resolve()
        if not (repo / PROJECT / "AskProductEvaluationTests.cs").is_file():
            raise ValueError(f"Copy AskProductEvaluationTests.cs into {repo / PROJECT} before running")
        env = dict(os.environ)
        exe = shutil.which("dotnet")
        if not exe:
            raise ValueError("The .NET SDK is required")
        if not args.no_build:
            cache = env.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))
            run_logged([exe, "restore", PROJECT, "--source", cache, "-p:NuGetAudit=false"], repo, env, output / "restore.log")
            run_logged([exe, "build", PROJECT, "-c", "Release", "--no-restore"], repo, env, output / "build.log")
        index = []
        failed = []
        configs = itertools.product(args.model or [None], args.mode or ["Automatic"], args.depth or [4, 6, 8])
        for number, (model, mode, depth) in enumerate(configs, 1):
            arm = output / f"arm-{number:02}"
            arm.mkdir(exist_ok=True)
            config = arm / "manifest.json"
            results = arm / "results.json"
            if results.exists():
                raise ValueError(f"Result already exists at {results}. Choose a new --output path.")
            write_json(config, {"modelPath": str(model.resolve()) if model else None,
                               "resultsPath": str(results), "backend": args.backend,
                               "serverRoot": str(args.server_root.resolve()) if args.server_root else None,
                               "think": args.think, "draft": args.draft, "expertPlacement": args.expert_placement,
                               "depth": depth, "mode": mode, "conversations": conversations})
            env["UINDOSILL_ASK_EVAL_MANIFEST"] = str(config)
            process = run_logged([exe, "test", PROJECT, "-c", "Release", "--no-build", "--no-restore", "--filter", FILTER],
                                 repo, env, arm / "test.log", sample=True)
            if not results.exists():
                raise RuntimeError(f"Lab produced no result. See {arm / 'test.log'}")
            if model:
                process["modelBytes"] = model.stat().st_size
                process["serverExecutable"] = str(server.resolve())
                with server.open("rb") as binary:
                    digest = hashlib.sha256()
                    for block in iter(lambda: binary.read(1024 * 1024), b""):
                        digest.update(block)
                    process["serverSha256"] = digest.hexdigest()
                process["thinkingEnabled"] = args.think
                process["draftRequested"] = args.draft
                process["expertPlacement"] = args.expert_placement
            report = process_report(results, process)
            if model and report["engineLoads"] and all(load["error"] for load in report["engineLoads"]):
                failed.append(f"{results} all model loads failed")
            if args.verify:
                failed.extend(f"{results} {key}" for key in verify_candidate(report))
            index.append({"results": str(results), "model": report["model"], "mode": mode, "depth": depth,
                          "metrics": report["metrics"]})
        write_json(output / "index.json", index)
        print(output / "index.json")
        if failed:
            parser.exit(1, "Product evaluation failures\n" + "\n".join(failed) + "\n")
    except (OSError, RuntimeError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
