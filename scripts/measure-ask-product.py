#!/usr/bin/env python3
"""Run the Ask view model against pinned synthetic transcripts and report observed outputs."""
import argparse
import ctypes
import hashlib
import itertools
import json
import math
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "tests/fixtures/ask-evaluation/cases.json"
PROJECT = "tests/Parakeet.App.Tests"
TEST_ASSEMBLY = "Parakeet.App.Tests"
TEST_METHOD = "Parakeet.App.Tests.AskProductEvaluationTests.EvaluateAskProductPath"
FILTER = "FullyQualifiedName~AskProductEvaluationTests.EvaluateAskProductPath"
GIB = 1024**3
CPU_RAM_WEIGHT_MULTIPLIER = 1.25
CPU_RAM_OVERHEAD_BYTES = int(1.5 * GIB)
CPU_RAM_COMFORT_MULTIPLIER = 2.0
GPU_HOST_RAM_WARN_BYTES = 2 * GIB
DRAFT_PREFIX = "mtp-"
DRAFT_EXTENSION = ".gguf"
# Measured on the whole process. Arms that share a process all report the same values.
PROCESS_WIDE_FIELDS = (
    "sampledProcessTreePeakRssBytes", "sampledProcessTreePeakSwapBytes",
    "hostMemAvailableBytesBefore", "hostMemAvailableBytesAfter",
    "hostSwapUsedBytesBefore", "hostSwapUsedBytesAfter", "hostSwapDeltaBytes",
)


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


def select_conversations(requested):
    source = read_json(FIXTURE)
    all_conversations = source["conversations"]
    requested_unique = list(dict.fromkeys(requested))
    conversations = [case for case in all_conversations if not requested_unique or case["id"] in requested_unique]
    missing = set(requested_unique) - {case["id"] for case in conversations}
    if missing:
        raise ValueError("Unknown --case id(s) " + ", ".join(sorted(missing)))
    return source, conversations


def write_fixtures(output, requested):
    fixtures = output / "fixtures"
    fixtures.mkdir(exist_ok=True)
    source, conversations = select_conversations(requested)
    source["recordings"]["long"] = long_recording()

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


def sha256_file(path):
    digest = hashlib.sha256()
    with path.open("rb") as binary:
        for block in iter(lambda: binary.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def _is_draft_head(name):
    lower = name.lower()
    return lower.startswith(DRAFT_PREFIX) and lower.endswith(DRAFT_EXTENSION) and len(lower) > len(DRAFT_PREFIX) + len(DRAFT_EXTENSION)


def find_draft_beside(model_path):
    """Match DraftModelLocator.FindBeside: longest mtp-<stem>.gguf prefix beside the model."""
    model = Path(model_path)
    model_name = model.name
    if _is_draft_head(model_name):
        return None
    directory = model.parent
    if not directory.is_dir():
        return None
    model_lower = model_name.lower()
    best = None
    best_stem_len = 0
    try:
        entries = sorted(directory.iterdir(), key=lambda p: p.name.lower())
    except OSError:
        return None
    for candidate in entries:
        if not candidate.is_file() or not _is_draft_head(candidate.name):
            continue
        stem = candidate.name[len(DRAFT_PREFIX):-len(DRAFT_EXTENSION)]
        if len(stem) <= best_stem_len or not model_lower.startswith(stem.lower()):
            continue
        best = candidate.resolve()
        best_stem_len = len(stem)
    return best


def host_memory_info(meminfo=Path("/proc/meminfo")):
    """Read available host RAM and swap in bytes on Linux or Windows."""
    if meminfo.is_file():
        values = {}
        try:
            content = meminfo.read_bytes()
        except OSError:
            return None
        for line in content.splitlines():
            for key in (b"MemTotal:", b"MemAvailable:", b"SwapTotal:", b"SwapFree:"):
                if line.startswith(key):
                    parts = line.split()
                    if len(parts) >= 2:
                        values[key[:-1].decode("ascii")] = int(parts[1]) * 1024
                    break
        if "MemTotal" not in values or "MemAvailable" not in values:
            return None
        swap_total = values.get("SwapTotal", 0)
        swap_free = values.get("SwapFree", swap_total)
        return {
            "memTotalBytes": values["MemTotal"],
            "memAvailableBytes": values["MemAvailable"],
            "swapTotalBytes": swap_total,
            "swapUsedBytes": max(0, swap_total - swap_free),
        }
    if os.name == "nt":
        class MemoryStatusEx(ctypes.Structure):
            _fields_ = [
                ("dwLength", ctypes.c_ulong),
                ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong),
                ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong),
                ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong),
                ("ullAvailVirtual", ctypes.c_ulonglong),
                ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
            ]
        status = MemoryStatusEx()
        status.dwLength = ctypes.sizeof(MemoryStatusEx)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            swap_total = max(0, int(status.ullTotalPageFile) - int(status.ullTotalPhys))
            swap_avail = max(0, int(status.ullAvailPageFile) - int(status.ullAvailPhys))
            return {
                "memTotalBytes": int(status.ullTotalPhys),
                "memAvailableBytes": int(status.ullAvailPhys),
                "swapTotalBytes": swap_total,
                "swapUsedBytes": max(0, swap_total - swap_avail),
            }
    return None


def arm_label(arm):
    return f"arm-{arm['number']:02}"


def plan_arms(models, modes, depths):
    """Number the distinct arms, and list each requested arm that repeats one of them."""
    depths = depths or [4, 6, 8]
    planned = {}
    requested = []
    for model, mode, depth in itertools.product(models or [None], modes or ["Automatic"], depths):
        # The app reads the evidence depth only when it retrieves, never for a whole transcript.
        effective = max(depths) if mode == "WholeTranscript" else depth
        key = (model, mode, effective)
        requested.append((key, depth))
        if key not in planned:
            planned[key] = {"number": len(planned) + 1, "model": model, "mode": mode, "depth": effective}
    omitted = []
    ran = set()
    for key, depth in requested:
        arm = planned[key]
        if depth == arm["depth"] and key not in ran:
            ran.add(key)
            continue
        omitted.append({
            "model": str(arm["model"]) if arm["model"] else None,
            "mode": arm["mode"],
            "depth": depth,
            "coveredBy": arm_label(arm),
            "reason": "repeated selector" if depth == arm["depth"] else "WholeTranscript ignores evidence depth",
        })
    return list(planned.values()), omitted


def group_arm_batches(arms, *, batch_per_model=True):
    """Group contiguous arms sharing the same model so they can run in one process."""
    if not batch_per_model:
        return [[arm] for arm in arms]
    batches = []
    for arm in arms:
        if batches and batches[-1][0]["model"] == arm["model"]:
            batches[-1].append(arm)
        else:
            batches.append([arm])
    return batches


def supports_batched_arms(repo):
    test_file = Path(repo) / PROJECT / "AskProductEvaluationTests.cs"
    try:
        text = test_file.read_text(encoding="utf-8")
    except OSError:
        return False
    return "ArmConfig" in text and "config.Arms" in text


def _restore_succeeded(project):
    # A failed restore also writes project.assets.json. Only project.nuget.cache records the outcome.
    try:
        return ((project / "obj/project.assets.json").is_file()
                and read_json(project / "obj/project.nuget.cache").get("success") is True)
    except (OSError, ValueError):
        return False


def needs_restore(repo):
    root = Path(repo)
    project = root / PROJECT
    if not _restore_succeeded(project):
        return True
    assets = project / "obj/project.assets.json"
    try:
        libraries = read_json(assets).get("libraries", {}).values()
    except (OSError, ValueError):
        return True
    references = [project / library["path"] for library in libraries if library.get("type") == "project"]
    if not all(_restore_succeeded(reference.parent) for reference in references):
        return True
    assets_mtime = assets.stat().st_mtime
    inputs = [
        root / "global.json",
        root / "Directory.Build.props",
        root / "Directory.Build.targets",
        root / "Directory.Packages.props",
        root / "tests" / "Directory.Build.props",
        *project.glob("*.csproj"),
        *root.glob("src/*/*.csproj"),
    ]
    return any(path.is_file() and path.stat().st_mtime > assets_mtime for path in inputs)


def resolve_test_command(repo, dotnet_exe):
    """Run the compiled xUnit v3 assembly directly to avoid dotnet test / VSTest wrapper overhead."""
    # The apphost beside it starts no faster, and cannot find a runtime that is only on PATH.
    dll = Path(repo) / PROJECT / "bin" / "Release" / "net10.0" / f"{TEST_ASSEMBLY}.dll"
    if dll.is_file():
        return [dotnet_exe, "exec", str(dll), "-method", TEST_METHOD], "dotnet-exec"
    return [dotnet_exe, "test", PROJECT, "-c", "Release", "--no-build", "--no-restore", "--filter", FILTER], "dotnet-test"


def evaluate_memory_preflight(models, *, backend, draft, min_available_ram_gib=None, host_memory=None):
    """Assess whether requested live model runs fit host RAM before building or launching."""
    info = host_memory if host_memory is not None else host_memory_info()
    avail = info["memAvailableBytes"] if info else None
    blockers = []
    warnings = []
    model_reports = []
    unique_models = [model for model in dict.fromkeys(models or ()) if model is not None]
    for model in unique_models:
        model_path = Path(model).resolve()
        model_bytes = model_path.stat().st_size
        draft_path = find_draft_beside(model_path) if draft else None
        draft_bytes = draft_path.stat().st_size if draft_path else 0
        weights_bytes = model_bytes + draft_bytes
        if min_available_ram_gib is not None:
            if not math.isfinite(min_available_ram_gib * GIB) or min_available_ram_gib <= 0:
                raise ValueError(f"min_available_ram_gib must be a finite positive number, got {min_available_ram_gib!r}")
            min_required = int(min_available_ram_gib * GIB)
        elif backend == "Cpu":
            min_required = int(weights_bytes * CPU_RAM_WEIGHT_MULTIPLIER) + CPU_RAM_OVERHEAD_BYTES
        else:
            min_required = None
        model_blockers = []
        model_warnings = []
        if avail is not None:
            if min_required is not None and avail < min_required:
                model_blockers.append(
                    f"{model_path.name} ({weights_bytes / GIB:.2f} GiB weights"
                    + (f" incl. {draft_path.name}" if draft_path else "")
                    + f") requires at least {min_required / GIB:.2f} GiB available RAM for {backend} inference; "
                    + f"host has {avail / GIB:.2f} GiB MemAvailable. Pass --allow-low-memory to override."
                )
            elif backend == "Cpu" and avail < int(weights_bytes * CPU_RAM_COMFORT_MULTIPLIER):
                model_warnings.append(
                    f"{model_path.name} ({weights_bytes / GIB:.2f} GiB weights) has tight CPU RAM headroom "
                    f"({avail / GIB:.2f} GiB MemAvailable); inference with 16k context may spill into swap."
                )
            elif backend != "Cpu" and avail < GPU_HOST_RAM_WARN_BYTES:
                model_warnings.append(
                    f"Host MemAvailable is low ({avail / GIB:.2f} GiB) for {backend} staging and test host."
                )
        blockers.extend(model_blockers)
        warnings.extend(model_warnings)
        model_reports.append({
            "model": str(model_path),
            "modelBytes": model_bytes,
            "draftModel": str(draft_path) if draft_path else None,
            "draftModelBytes": draft_bytes if draft_path else None,
            "weightsBytes": weights_bytes,
            "minimumAvailableRamBytes": min_required,
            "feasible": not model_blockers,
            "blockers": model_blockers,
            "warnings": model_warnings,
        })
    return {
        "feasible": not blockers,
        "backend": backend,
        "hostMemory": info,
        "models": model_reports,
        "blockers": blockers,
        "warnings": warnings,
    }


def linux_memory_bytes(pid, proc=Path("/proc")):
    """Snapshot (rss_bytes, swap_bytes) across the dotnet/test/native subprocess tree."""
    if not proc.is_dir():
        return None
    total_rss = 0
    total_swap = 0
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
        found_rss = False
        found_swap = False
        for line in status.splitlines():
            if not found_rss and line.startswith(b"VmRSS:"):
                parts = line.split()
                if len(parts) >= 2:
                    total_rss += int(parts[1]) * 1024
                    sampled = True
                found_rss = True
            elif not found_swap and line.startswith(b"VmSwap:"):
                parts = line.split()
                if len(parts) >= 2:
                    total_swap += int(parts[1]) * 1024
                found_swap = True
            if found_rss and found_swap:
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
    return (total_rss, total_swap) if sampled else None


def linux_rss_bytes(pid, proc=Path("/proc")):
    """Snapshot of the dotnet/test/native subprocesses. Linux RSS includes shared pages."""
    sample = linux_memory_bytes(pid, proc)
    return None if sample is None else sample[0]


def run_logged(args, cwd, env, log, sample=False, check=True):
    clock = time.monotonic()
    peak_rss = None
    peak_swap = None
    host_before = host_memory_info() if sample else None
    with log.open("w", encoding="utf-8") as stream:
        with subprocess.Popen(args, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT) as child:
            if sample:
                while True:
                    mem = linux_memory_bytes(child.pid)
                    if mem is not None:
                        rss, swap = mem
                        peak_rss = max(peak_rss or 0, rss)
                        peak_swap = max(peak_swap or 0, swap)
                    try:
                        child.wait(timeout=0.25)
                        break
                    except subprocess.TimeoutExpired:
                        continue
            code = child.wait()
    if code and check:
        raise RuntimeError(f"Command exited {code}. See {log}")
    host_after = host_memory_info() if sample else None
    meta = {
        "exitCode": code,
        "elapsedSeconds": time.monotonic() - clock,
        "sampledProcessTreePeakRssBytes": peak_rss,
        "sampledProcessTreePeakSwapBytes": peak_swap,
        "sampleIntervalSeconds": 0.25 if peak_rss is not None else None,
    }
    if host_before is not None:
        meta["hostMemTotalBytes"] = host_before["memTotalBytes"]
        meta["hostMemAvailableBytesBefore"] = host_before["memAvailableBytes"]
        meta["hostSwapUsedBytesBefore"] = host_before["swapUsedBytes"]
    if host_after is not None:
        meta["hostMemAvailableBytesAfter"] = host_after["memAvailableBytes"]
        meta["hostSwapUsedBytesAfter"] = host_after["swapUsedBytes"]
        if host_before is not None:
            meta["hostSwapDeltaBytes"] = host_after["swapUsedBytes"] - host_before["swapUsedBytes"]
    return meta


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


def read_arm_report(path):
    """Read an arm's raw report, or None if its process stopped before writing all of it."""
    try:
        return read_json(path)
    except (OSError, ValueError):
        return None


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
    parser.add_argument("--force-restore", action="store_true", help="run dotnet restore even when project.assets.json is up to date")
    sharing = parser.add_mutually_exclusive_group()
    sharing.add_argument("--fresh-process-per-arm", action="store_true", help="run each scripted arm in its own process; --model arms already do unless --reuse-loaded-model is set")
    sharing.add_argument("--reuse-loaded-model", action="store_true", help="keep each --model loaded across its modes and depths; later arms start with a warm engine and prompt cache, so do not compare their timings")
    parser.add_argument("--preflight", action="store_true", help="validate inputs, check RAM feasibility, and print planned arms without building or running")
    parser.add_argument("--hash-models", action="store_true", help="compute SHA-256 digests of requested model and draft GGUF files")
    parser.add_argument("--min-available-ram-gib", type=float, help="override the minimum host MemAvailable (GiB) required before running live model arms")
    parser.add_argument("--allow-low-memory", action="store_true", help="run live model arms even when host MemAvailable is below the preflight threshold")
    parser.add_argument("--fixtures-only", action="store_true", help="write pinned transcript and gold JSON for RecallOnly")
    parser.add_argument("--verify", action="store_true", help="assert selected candidate scripted regressions")
    args = parser.parse_args()
    if args.min_available_ram_gib is not None and (
        not math.isfinite(args.min_available_ram_gib * GIB) or args.min_available_ram_gib <= 0
    ):
        parser.error("--min-available-ram-gib must be a finite positive number")
    if args.reuse_loaded_model and not args.model:
        parser.error("--reuse-loaded-model requires --model")
    server = None
    if args.model:
        if not args.server_root or not all(p.is_file() and p.suffix.lower() == ".gguf" for p in args.model):
            parser.error("--model requires existing GGUF file(s) and --server-root")
        server = args.server_root / args.backend.lower() / ("llama-server.exe" if os.name == "nt" else "llama-server")
        if not server.is_file():
            parser.error(f"Installed llama-server executable was not found at {server}")
    unique_modes = list(dict.fromkeys(args.mode)) if args.mode else None
    if args.verify and (args.model or unique_modes and unique_modes != ["Automatic"]):
        parser.error("--verify requires scripted responses and Automatic routing")

    try:
        _, selected_cases = select_conversations(args.case)
        planned_arms, omitted = plan_arms(args.model, args.mode, args.depth)
        repo = args.repo.resolve()
        # llama-server keeps its prompt cache while it runs, and arms repeat most of each other's
        # prompts. Live arms share a process only on request, so no arm is timed on a warm server.
        want_batch = args.reuse_loaded_model if args.model else not args.fresh_process_per_arm
        can_batch = want_batch and supports_batched_arms(repo)
        if args.reuse_loaded_model and not can_batch:
            raise ValueError(f"The lab test in {repo / PROJECT} cannot run several arms in one process. "
                             "Copy the current AskProductEvaluationTests.cs there, or drop --reuse-loaded-model.")
        batches = group_arm_batches(planned_arms, batch_per_model=can_batch)
        preflight = evaluate_memory_preflight(
            args.model, backend=args.backend, draft=args.draft, min_available_ram_gib=args.min_available_ram_gib,
        )

        if args.preflight:
            if not (repo / PROJECT / "AskProductEvaluationTests.cs").is_file():
                raise ValueError(f"Copy AskProductEvaluationTests.cs into {repo / PROJECT} before running")
            if server is not None:
                preflight["server"] = {
                    "executable": str(server.resolve()),
                    "bytes": server.stat().st_size,
                    "sha256": sha256_file(server),
                }
            if args.hash_models:
                for entry in preflight["models"]:
                    entry["modelSha256"] = sha256_file(Path(entry["model"]))
                    if entry["draftModel"]:
                        entry["draftModelSha256"] = sha256_file(Path(entry["draftModel"]))
            preflight["cases"] = [case["id"] for case in selected_cases]
            preflight["arms"] = [
                {"arm": arm_label(arm), "model": str(arm["model"].resolve()) if arm["model"] else None,
                 "mode": arm["mode"], "depth": arm["depth"]}
                for arm in planned_arms
            ]
            preflight["deduplicated"] = omitted
            preflight["processBatches"] = len(batches)
            preflight["batchedPerModel"] = can_batch
            print(json.dumps(preflight, indent=2))
            if not preflight["feasible"] and not args.allow_low_memory:
                parser.exit(1, "Memory preflight failed:\n" + "\n".join(preflight["blockers"]) + "\n")
            return

        if args.fixtures_only:
            output = args.output.resolve() if args.output else Path(tempfile.mkdtemp(prefix="uindosill-ask-eval-"))
            output.mkdir(parents=True, exist_ok=True)
            write_fixtures(output, args.case)
            print(output / "fixtures")
            return

        if not (repo / PROJECT / "AskProductEvaluationTests.cs").is_file():
            raise ValueError(f"Copy AskProductEvaluationTests.cs into {repo / PROJECT} before running")

        if not preflight["feasible"] and not args.allow_low_memory:
            raise RuntimeError("Memory preflight failed before build/launch:\n" + "\n".join(preflight["blockers"]))
        for warning in preflight["warnings"]:
            print(f"warning: {warning}", file=sys.stderr)
        for skipped in omitted:
            print(f"note: skipped {skipped['mode']} depth {skipped['depth']}, covered by {skipped['coveredBy']}: "
                  f"{skipped['reason']}", file=sys.stderr)
        if args.reuse_loaded_model and len(batches) < len(planned_arms):
            print("warning: arms after the first for each model reuse its loaded engine and prompt cache. "
                  "Do not compare their load, elapsed or first-content times.", file=sys.stderr)
        if want_batch and not can_batch and len(planned_arms) > 1:
            print(f"note: the lab test in {repo} runs one arm per process. For matching timings, "
                  "pass --fresh-process-per-arm to the run you compare it with.", file=sys.stderr)

        if args.output:
            resolved_output = args.output.resolve()
            for arm in planned_arms:
                existing = resolved_output / arm_label(arm) / "results.json"
                if existing.exists():
                    raise ValueError(f"Result already exists at {existing}. Choose a new --output path.")
            output = resolved_output
        else:
            output = Path(tempfile.mkdtemp(prefix="uindosill-ask-eval-"))
        output.mkdir(parents=True, exist_ok=True)
        conversations = write_fixtures(output, args.case)

        env = dict(os.environ)
        exe = shutil.which("dotnet")
        if not exe:
            raise ValueError("The .NET SDK is required")
        if not args.no_build:
            if args.force_restore or needs_restore(repo):
                cache = env.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))
                run_logged([exe, "restore", PROJECT, "--source", cache, "-p:NuGetAudit=false"], repo, env, output / "restore.log")
            run_logged([exe, "build", PROJECT, "-c", "Release", "--no-restore"], repo, env, output / "build.log")

        test_command, runner_name = resolve_test_command(repo, exe)
        server_sha = sha256_file(server) if server is not None else None
        model_info_by_path = {entry["model"]: entry for entry in preflight["models"]}
        model_hashes = {}
        draft_hashes = {}
        if args.hash_models:
            for entry in preflight["models"]:
                model_hashes[entry["model"]] = sha256_file(Path(entry["model"]))
                if entry["draftModel"]:
                    draft_hashes[entry["draftModel"]] = sha256_file(Path(entry["draftModel"]))

        index = []
        failed = []
        stopped = None
        for batch_index, batch in enumerate(batches, 1):
            model = batch[0]["model"]
            model_resolved = str(model.resolve()) if model else None
            arm_specs = []
            for arm_item in batch:
                arm_dir = output / arm_label(arm_item)
                arm_dir.mkdir(exist_ok=True)
                results = arm_dir / "results.json"
                if results.exists():
                    raise ValueError(f"Result already exists at {results}. Choose a new --output path.")
                arm_specs.append((arm_item, arm_dir, results))

            shared_process = len(arm_specs) > 1
            manifest_payload = {
                "modelPath": model_resolved,
                "resultsPath": str(arm_specs[0][2]),
                "backend": args.backend,
                "serverRoot": str(args.server_root.resolve()) if args.server_root else None,
                "think": args.think,
                "draft": args.draft,
                "expertPlacement": args.expert_placement,
                "depth": arm_specs[0][0]["depth"],
                "mode": arm_specs[0][0]["mode"],
                "conversations": conversations,
            }
            if shared_process:
                manifest_payload["arms"] = [
                    {"resultsPath": str(results), "mode": item["mode"], "depth": item["depth"]}
                    for item, _, results in arm_specs
                ]
                manifest_path = output / f"batch-{batch_index:02}-manifest.json"
                log_path = output / f"batch-{batch_index:02}.log"
            else:
                manifest_path = arm_specs[0][1] / "manifest.json"
                log_path = arm_specs[0][1] / "test.log"

            write_json(manifest_path, manifest_payload)
            env["UINDOSILL_ASK_EVAL_MANIFEST"] = str(manifest_path)
            batch_process = run_logged(test_command, repo, env, log_path, sample=True, check=False)
            if batch_process["exitCode"]:
                stopped = f"Command exited {batch_process['exitCode']}. See {log_path}"
            if shared_process:
                batch_log_text = log_path.read_text(encoding="utf-8", errors="replace")
                for _, arm_dir, _ in arm_specs:
                    (arm_dir / "test.log").write_text(batch_log_text, encoding="utf-8")

            for position, (arm_item, arm_dir, results) in enumerate(arm_specs, 1):
                raw_report = read_arm_report(results)
                if raw_report is None:
                    stopped = stopped or (
                        f"Lab produced no result for {arm_label(arm_item)}. See {arm_dir / 'test.log'}"
                        + (". If the Release build predates this lab test, run without --no-build" if args.no_build else ""))
                    continue
                arm_elapsed = raw_report.get("armElapsedSeconds")
                process = dict(batch_process)
                process["runner"] = runner_name
                process["sharedProcess"] = shared_process
                process["batchArmCount"] = len(arm_specs)
                process["batchArmPosition"] = position
                process["batchWideFields"] = [name for name in PROCESS_WIDE_FIELDS if shared_process and name in process]
                if arm_elapsed is not None:
                    process["armElapsedSeconds"] = arm_elapsed
                    if shared_process:
                        process["batchElapsedSeconds"] = batch_process["elapsedSeconds"]
                        process["elapsedSeconds"] = arm_elapsed
                if preflight["warnings"]:
                    process["memoryPreflightWarnings"] = preflight["warnings"]
                if model:
                    info = model_info_by_path[model_resolved]
                    process["modelBytes"] = info["modelBytes"]
                    process["serverExecutable"] = str(server.resolve())
                    process["serverSha256"] = server_sha
                    process["thinkingEnabled"] = args.think
                    process["draftRequested"] = args.draft
                    process["draftModelPath"] = info["draftModel"]
                    process["draftModelBytes"] = info["draftModelBytes"]
                    process["expertPlacement"] = args.expert_placement
                    if model_resolved in model_hashes:
                        process["modelSha256"] = model_hashes[model_resolved]
                    if info["draftModel"] in draft_hashes:
                        process["draftModelSha256"] = draft_hashes[info["draftModel"]]
                report = process_report(results, process)
                if model and report["engineLoads"] and all(load["error"] for load in report["engineLoads"]):
                    failed.append(f"{results} all model loads failed")
                if args.verify:
                    failed.extend(f"{results} {key}" for key in verify_candidate(report))
                index.append({"results": str(results), "model": report["model"], "mode": arm_item["mode"],
                              "depth": arm_item["depth"], "metrics": report["metrics"],
                              "sharedProcess": shared_process, "batchArmPosition": position,
                              "omittedDuplicates": [{"depth": skipped["depth"], "reason": skipped["reason"]}
                                                    for skipped in omitted if skipped["coveredBy"] == arm_label(arm_item)]})
            if stopped:
                break
        if stopped:
            # index.json always means a complete run.
            done = {row["results"] for row in index}
            unfinished = [arm for arm in planned_arms if str(output / arm_label(arm) / "results.json") not in done]
            partial = output / "index.partial.json"
            write_json(partial, {"error": stopped, "completed": index, "unfinished": [
                {"arm": arm_label(arm), "model": str(arm["model"].resolve()) if arm["model"] else None,
                 "mode": arm["mode"], "depth": arm["depth"]} for arm in unfinished]})
            raise RuntimeError("\n".join([
                stopped, f"{len(index)} of {len(planned_arms)} arms finished. See {partial}", *failed]))
        write_json(output / "index.json", index)
        (output / "index.partial.json").unlink(missing_ok=True)
        print(output / "index.json")
        if failed:
            parser.exit(1, "Product evaluation failures\n" + "\n".join(failed) + "\n")
    except (OSError, RuntimeError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
