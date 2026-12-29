"""Process-tree sampling for the Ask product evaluation."""

from concurrent.futures import ThreadPoolExecutor
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest
from unittest import mock


SCRIPT = Path(__file__).resolve().parents[1] / "measure-ask-product.py"
REPO_ROOT = SCRIPT.parents[1]
spec = importlib.util.spec_from_file_location("measure_ask_product", SCRIPT)
lab = importlib.util.module_from_spec(spec)
spec.loader.exec_module(lab)


def _self_rss_bytes():
    for line in Path("/proc/self/status").read_bytes().splitlines():
        if line.startswith(b"VmRSS:"):
            return int(line.split()[1]) * 1024
    raise AssertionError("Missing VmRSS in /proc/self/status")


def _child_script(megabytes=24):
    return textwrap.dedent(
        f"""
        import sys
        buf = bytearray({megabytes} * 1024 * 1024)
        for offset in range(0, len(buf), 4096):
            buf[offset] = 1
        print("ready", flush=True)
        sys.stdin.read()
        """
    )


class ProcessTreeTests(unittest.TestCase):
    @unittest.skipUnless(Path("/proc/thread-self/children").is_file(), "requires Linux procfs task children")
    def test_includes_child_created_by_worker_thread(self):
        # Keep the spawning thread alive so Linux doesn't reparent its child to the leader.
        command = [sys.executable, "-c", _child_script(24)]
        with ThreadPoolExecutor(max_workers=1) as worker:
            with worker.submit(
                subprocess.Popen, command, stdin=subprocess.PIPE, stdout=subprocess.PIPE
            ).result() as child:
                self.assertEqual(child.stdout.readline(), b"ready\n")
                # Confirm the child is actually owned by a worker thread, not the main thread.
                leader_children = (Path("/proc/self/task") / str(os.getpid()) / "children").read_text().split()
                self.assertNotIn(str(child.pid), leader_children)

                child_rss, _ = lab.linux_memory_bytes(child.pid)
                self.assertGreaterEqual(child_rss, 20 * 1024 * 1024)
                parent_rss = _self_rss_bytes()
                tree_rss, _ = lab.linux_memory_bytes(os.getpid())
                # Allow small changes to resident sets between reads, while verifying inclusion and no double counting.
                self.assertGreaterEqual(tree_rss, parent_rss + child_rss - 2 * 1024 * 1024)
                self.assertLess(tree_rss, parent_rss + 2 * child_rss - 8 * 1024 * 1024)

    @unittest.skipUnless(Path("/proc/thread-self/children").is_file(), "requires Linux procfs task children")
    def test_includes_child_after_spawning_worker_thread_exits(self):
        command = [sys.executable, "-c", _child_script(24)]
        with ThreadPoolExecutor(max_workers=1) as worker:
            proc = worker.submit(
                subprocess.Popen, command, stdin=subprocess.PIPE, stdout=subprocess.PIPE
            ).result()
        with proc as child:
            self.assertEqual(child.stdout.readline(), b"ready\n")
            child_rss, _ = lab.linux_memory_bytes(child.pid)
            parent_rss = _self_rss_bytes()
            tree_rss, _ = lab.linux_memory_bytes(os.getpid())
            self.assertGreaterEqual(tree_rss, parent_rss + child_rss - 2 * 1024 * 1024)
            self.assertLess(tree_rss, parent_rss + 2 * child_rss - 8 * 1024 * 1024)

    def test_counts_each_process_once_even_if_a_thread_disappears_or_a_child_moves(self):
        with tempfile.TemporaryDirectory() as directory:
            proc = Path(directory)
            for pid, tasks in [(1, {1: "2", 11: None, 12: "2 3"}), (2, {2: "", 21: "4"}), (3, {}), (4, {})]:
                root = proc / str(pid)
                (root / "task").mkdir(parents=True)
                (root / "status").write_text(f"VmRSS:\t{pid} kB\n", encoding="utf-8")
                for tid, children in tasks.items():
                    task = root / "task" / str(tid)
                    task.mkdir()
                    if children is not None:
                        (task / "children").write_text(children, encoding="utf-8")

            self.assertEqual(lab.linux_memory_bytes(1, proc), ((1 + 2 + 3 + 4) * 1024, 0))

    def test_handles_cycles_vanished_children_and_missing_root_or_proc(self):
        with tempfile.TemporaryDirectory() as directory:
            proc = Path(directory)
            self.assertIsNone(lab.linux_memory_bytes(999, proc))
            self.assertIsNone(lab.linux_memory_bytes(1, proc / "missing"))

            # PID 1 lists a cycle back to 1, a live child 2, and a vanished child 99.
            # PID 2 lists 1 (cycle) and has a vanished task directory.
            for pid, rss_kb, children in [(1, 10, "1 2 99"), (2, 20, None)]:
                root = proc / str(pid)
                root.mkdir()
                (root / "status").write_text(f"VmRSS:\t{rss_kb} kB\n", encoding="utf-8")
                if children is not None:
                    task = root / "task" / str(pid)
                    task.mkdir(parents=True)
                    (task / "children").write_text(children, encoding="utf-8")

            self.assertEqual(lab.linux_memory_bytes(1, proc), ((10 + 20) * 1024, 0))

    def test_handles_thread_churn_reparenting_mid_walk(self):
        class ChurningTaskPath:
            """Simulate thread 20 disappearing and reparenting child 2 to already-visited thread 10."""

            def __init__(self, tid, state):
                self.tid = tid
                self.state = state

            def is_dir(self):
                return self.tid != 20 or not self.state["vanished"]

            def __truediv__(self, name):
                if name != "children":
                    raise AssertionError(f"Unexpected path segment {name}")
                return self

            def read_bytes(self):
                if self.tid == 10:
                    return b"2\n" if self.state["vanished"] else b""
                self.state["vanished"] = True
                raise FileNotFoundError("worker thread exited")

        class ChurningRoot:
            def __init__(self, state):
                self.state = state

            def is_dir(self):
                return True

            def __truediv__(self, name):
                if name == "task":
                    return self
                raise AssertionError(f"Unexpected path segment {name}")

            def iterdir(self):
                if self.state["vanished"]:
                    return [ChurningTaskPath(10, self.state)]
                return [ChurningTaskPath(10, self.state), ChurningTaskPath(20, self.state)]

        state = {"vanished": False}
        children, used_task_children = lab._task_children(ChurningRoot(state))
        self.assertTrue(used_task_children)
        self.assertEqual(children, [2])

    def test_falls_back_to_ppid_when_task_children_unavailable(self):
        with tempfile.TemporaryDirectory() as directory:
            proc = Path(directory)
            for pid, ppid, rss_kb in [(10, 1, 100), (20, 10, 200), (30, 20, 300), (40, 1, 400)]:
                root = proc / str(pid)
                (root / "task" / str(pid)).mkdir(parents=True)
                (root / "status").write_text(f"PPid:\t{ppid}\nVmRSS:\t{rss_kb} kB\n", encoding="utf-8")

            self.assertEqual(lab.linux_memory_bytes(10, proc), ((100 + 200 + 300) * 1024, 0))

    @unittest.skipUnless(Path("/proc/thread-self/children").is_file(), "requires Linux procfs task children")
    def test_run_logged_samples_worker_thread_child_peak_rss(self):
        parent_script = textwrap.dedent(
            """
            from concurrent.futures import ThreadPoolExecutor
            import subprocess, sys, time
            child_code = (
                "import time;"
                "buf = bytearray(24 * 1024 * 1024);"
                "buf[::4096] = bytes([1]) * (len(buf) // 4096);"
                "time.sleep(0.6)"
            )
            with ThreadPoolExecutor(max_workers=1) as pool:
                child = pool.submit(subprocess.Popen, [sys.executable, "-c", child_code]).result()
                child.wait()
            """
        )
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "sample.log"
            meta = lab.run_logged([sys.executable, "-c", parent_script], Path(directory), dict(os.environ), log, sample=True)
            self.assertIsNotNone(meta["sampledProcessTreePeakRssBytes"])
            self.assertEqual(meta["sampleIntervalSeconds"], 0.25)
            self.assertGreaterEqual(meta["sampledProcessTreePeakRssBytes"], 24 * 1024 * 1024)
            self.assertIsNotNone(meta["sampledProcessTreePeakSwapBytes"])
            self.assertGreaterEqual(meta["sampledProcessTreePeakSwapBytes"], 0)

    def test_linux_memory_bytes_tracks_rss_and_swap_across_tree(self):
        with tempfile.TemporaryDirectory() as directory:
            proc = Path(directory)
            for pid, rss_kb, swap_kb, children in [
                (10, 100, 25, "20"),
                (20, 200, 75, ""),
            ]:
                root = proc / str(pid)
                (root / "task" / str(pid)).mkdir(parents=True)
                (root / "task" / str(pid) / "children").write_text(children, encoding="utf-8")
                (root / "status").write_text(
                    f"Name:\tproc{pid}\nVmRSS:\t{rss_kb} kB\nVmSwap:\t{swap_kb} kB\n",
                    encoding="utf-8",
                )

            self.assertEqual(lab.linux_memory_bytes(10, proc), (300 * 1024, 100 * 1024))


class ComputeWorkflowTests(unittest.TestCase):
    def test_host_memory_info_parses_proc_meminfo(self):
        with tempfile.TemporaryDirectory() as directory:
            meminfo = Path(directory) / "meminfo"
            meminfo.write_text(
                "MemTotal:       23068672 kB\n"
                "MemFree:         2097152 kB\n"
                "MemAvailable:   14680064 kB\n"
                "SwapTotal:      15728640 kB\n"
                "SwapFree:       14680064 kB\n",
                encoding="utf-8",
            )
            info = lab.host_memory_info(meminfo)
            self.assertEqual(info["memTotalBytes"], 23068672 * 1024)
            self.assertEqual(info["memAvailableBytes"], 14680064 * 1024)
            self.assertEqual(info["swapTotalBytes"], 15728640 * 1024)
            self.assertEqual(info["swapUsedBytes"], (15728640 - 14680064) * 1024)

    def test_find_draft_beside_matches_longest_prefix_and_ignores_self(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "gemma-4-12B-it-qat-UD-Q4_K_XL.gguf"
            short_draft = root / "mtp-gemma-4.gguf"
            specific_draft = root / "mtp-gemma-4-12B-it.gguf"
            other_draft = root / "mtp-gemma-4-26B-A4B-it.gguf"
            for path in (model, short_draft, specific_draft, other_draft):
                path.write_bytes(b"gguf")

            self.assertEqual(lab.find_draft_beside(model), specific_draft.resolve())
            self.assertIsNone(lab.find_draft_beside(specific_draft))

    def test_plan_arms_deduplicates_whole_transcript_and_selectors(self):
        arms, omitted = lab.plan_arms(None, ["WholeTranscript"], None)
        self.assertEqual([(a["mode"], a["depth"]) for a in arms], [("WholeTranscript", 8)])
        self.assertEqual([(o["depth"], o["coveredBy"], o["reason"]) for o in omitted], [
            (4, "arm-01", "WholeTranscript ignores evidence depth"),
            (6, "arm-01", "WholeTranscript ignores evidence depth"),
        ])

        # Every requested combination either runs or is listed with the arm that covers it.
        arms, omitted = lab.plan_arms(
            [Path("a.gguf"), Path("a.gguf")],
            ["Automatic", "WholeTranscript"],
            [8, 4, 8],
        )
        self.assertEqual(
            [(a["number"], a["mode"], a["depth"]) for a in arms],
            [(1, "Automatic", 8), (2, "Automatic", 4), (3, "WholeTranscript", 8)],
        )
        self.assertEqual(len(arms) + len(omitted), 2 * 2 * 3)
        self.assertEqual({(o["mode"], o["depth"], o["coveredBy"], o["reason"]) for o in omitted}, {
            ("Automatic", 8, "arm-01", "repeated selector"),
            ("Automatic", 4, "arm-02", "repeated selector"),
            ("WholeTranscript", 8, "arm-03", "repeated selector"),
            ("WholeTranscript", 4, "arm-03", "WholeTranscript ignores evidence depth"),
        })

    def test_group_arm_batches_groups_per_model_or_isolates_per_arm(self):
        arms, _ = lab.plan_arms([Path("a.gguf"), Path("b.gguf")], ["Automatic", "WholeTranscript"], [4, 8])
        batched = lab.group_arm_batches(arms, batch_per_model=True)
        self.assertEqual([len(group) for group in batched], [3, 3])
        isolated = lab.group_arm_batches(arms, batch_per_model=False)
        self.assertEqual(len(isolated), 6)

    def test_evaluate_memory_preflight_blocks_infeasible_cpu_and_warns_tight_headroom(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "gemma-4-12B-it-Q4.gguf"
            draft = root / "mtp-gemma-4-12B-it.gguf"
            model.write_bytes(b"x" * 1024)
            draft.write_bytes(b"y" * 512)

            gib = 1024**3
            # Patch file sizes through real sparse truncation so stat() reports realistic multi-GiB weights.
            os.truncate(model, 15 * gib)
            blocked = lab.evaluate_memory_preflight(
                [model], backend="Cpu", draft=False,
                host_memory={"memTotalBytes": 22 * gib, "memAvailableBytes": 14 * gib, "swapTotalBytes": 0, "swapUsedBytes": 0},
            )
            self.assertFalse(blocked["feasible"])
            self.assertEqual(len(blocked["blockers"]), 1)
            self.assertIn("--allow-low-memory", blocked["blockers"][0])

            os.truncate(model, 7 * gib)
            os.truncate(draft, 1 * gib)
            tight = lab.evaluate_memory_preflight(
                [model], backend="Cpu", draft=True,
                host_memory={"memTotalBytes": 22 * gib, "memAvailableBytes": 14 * gib, "swapTotalBytes": 0, "swapUsedBytes": 0},
            )
            self.assertTrue(tight["feasible"])
            self.assertEqual(tight["models"][0]["weightsBytes"], 8 * gib)
            self.assertEqual(len(tight["warnings"]), 1)
            self.assertIn("swap", tight["warnings"][0])

            gpu = lab.evaluate_memory_preflight(
                [model], backend="Vulkan", draft=True,
                host_memory={"memTotalBytes": 22 * gib, "memAvailableBytes": 14 * gib, "swapTotalBytes": 0, "swapUsedBytes": 0},
            )
            self.assertTrue(gpu["feasible"])
            self.assertEqual(gpu["warnings"], [])

    def test_needs_restore_detects_missing_stale_and_failed_restores(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            packages = repo / "Directory.Packages.props"
            packages.write_text("<Project />", encoding="utf-8")
            os.utime(packages, (1000, 1000))
            project = repo / lab.PROJECT
            reference = repo / "src/Parakeet.App"

            def restored(folder, success=True, libraries=None):
                (folder / "obj").mkdir(parents=True, exist_ok=True)
                assets = folder / "obj/project.assets.json"
                assets.write_text(json.dumps({"libraries": libraries or {}}), encoding="utf-8")
                os.utime(assets, (2000, 2000))
                (folder / "obj/project.nuget.cache").write_text(json.dumps({"success": success}), encoding="utf-8")

            def restore_tests(success=True):
                restored(project, success, {
                    "Uindosill/1.0.0": {"type": "project", "path": "../../src/Parakeet.App/Parakeet.App.csproj"},
                    "xunit.v3/3.2.2": {"type": "package", "path": "xunit.v3/3.2.2"},
                })

            self.assertTrue(lab.needs_restore(repo))
            restore_tests()
            self.assertTrue(lab.needs_restore(repo), "a referenced project has no assets")
            restored(reference)
            self.assertFalse(lab.needs_restore(repo))

            os.utime(packages, (3000, 3000))
            self.assertTrue(lab.needs_restore(repo), "an input is newer than the assets")
            os.utime(packages, (1000, 1000))

            # NuGet writes fresh assets even when a package could not be found.
            restore_tests(success=False)
            self.assertTrue(lab.needs_restore(repo), "the last restore failed")
            restore_tests()
            restored(reference, success=False)
            self.assertTrue(lab.needs_restore(repo), "a referenced project's last restore failed")
            restored(reference)
            self.assertFalse(lab.needs_restore(repo))
            (project / "obj/project.nuget.cache").write_text("{", encoding="utf-8")
            self.assertTrue(lab.needs_restore(repo), "the restore outcome is unreadable")

    def test_resolve_test_command_runs_the_assembly_through_dotnet(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            out_dir = repo / lab.PROJECT / "bin" / "Release" / "net10.0"
            out_dir.mkdir(parents=True)

            cmd, runner = lab.resolve_test_command(repo, "dotnet")
            self.assertEqual(runner, "dotnet-test")
            self.assertEqual(cmd[:2], ["dotnet", "test"])

            # An apphost needs DOTNET_ROOT or a registered install, so it is never launched directly.
            for name in ("Parakeet.App.Tests", "Parakeet.App.Tests.exe"):
                (out_dir / name).write_bytes(b"bin")
                (out_dir / name).chmod(0o755)
            dll = out_dir / "Parakeet.App.Tests.dll"
            dll.write_bytes(b"dll")
            cmd, runner = lab.resolve_test_command(repo, "dotnet")
            self.assertEqual(runner, "dotnet-exec")
            self.assertEqual(cmd[:3], ["dotnet", "exec", str(dll)])

    def test_preflight_cli_reports_hashes_plan_and_fails_fast_without_side_effects(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            model = root / "gemma-4-12B-it-Q4.gguf"
            draft = root / "mtp-gemma-4-12B-it.gguf"
            model.write_bytes(b"synthetic-model")
            draft.write_bytes(b"synthetic-draft")
            server_dir = root / "llm" / "cpu"
            server_dir.mkdir(parents=True)
            server = server_dir / ("llama-server.exe" if os.name == "nt" else "llama-server")
            server.write_bytes(b"synthetic-server")
            unused_out = root / "never-created"

            base = [
                sys.executable, str(SCRIPT), "--preflight", "--hash-models", "--draft",
                "--backend", "Cpu", "--mode", "Automatic", "--mode", "WholeTranscript",
                "--case", "atlas-multifact", "--server-root", str(root / "llm"),
                "--model", str(model), "--output", str(unused_out),
            ]
            blocked = subprocess.run(
                [*base, "--min-available-ram-gib", "999999"],
                cwd=REPO_ROOT, capture_output=True, text=True, check=False,
            )
            self.assertEqual(blocked.returncode, 1)
            self.assertFalse(unused_out.exists())
            payload = json.loads(blocked.stdout)
            self.assertFalse(payload["feasible"])
            self.assertEqual(len(payload["arms"]), 4)
            self.assertEqual(len(payload["deduplicated"]), 2)
            self.assertEqual(payload["processBatches"], 4)
            self.assertFalse(payload["batchedPerModel"])
            self.assertEqual(payload["models"][0]["modelSha256"], hashlib.sha256(b"synthetic-model").hexdigest())
            self.assertEqual(payload["models"][0]["draftModelSha256"], hashlib.sha256(b"synthetic-draft").hexdigest())
            self.assertEqual(payload["server"]["sha256"], hashlib.sha256(b"synthetic-server").hexdigest())

            allowed = subprocess.run(
                [*base, "--min-available-ram-gib", "999999", "--allow-low-memory"],
                cwd=REPO_ROOT, capture_output=True, text=True, check=False,
            )
            self.assertEqual(allowed.returncode, 0, allowed.stderr)
            self.assertFalse(unused_out.exists())

            reused = subprocess.run(
                [*base, "--allow-low-memory", "--reuse-loaded-model"],
                cwd=REPO_ROOT, capture_output=True, text=True, check=False,
            )
            self.assertEqual(reused.returncode, 0, reused.stderr)
            self.assertEqual(json.loads(reused.stdout)["processBatches"], 1)

    def test_batched_scripted_arms_match_fresh_process_arms(self):
        if not (REPO_ROOT / lab.PROJECT / "bin/Release/net10.0/Parakeet.App.Tests.dll").is_file():
            self.skipTest("Requires a Release build of Parakeet.App.Tests")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            batched_out = root / "batched"
            fresh_out = root / "fresh"
            common = [
                sys.executable, str(SCRIPT), "--no-build", "--verify",
                "--case", "atlas-multifact", "--case", "history",
            ]
            subprocess.run([*common, "--output", str(batched_out)], cwd=REPO_ROOT, check=True, capture_output=True)
            subprocess.run([*common, "--fresh-process-per-arm", "--output", str(fresh_out)], cwd=REPO_ROOT, check=True, capture_output=True)

            batched_index = json.loads((batched_out / "index.json").read_text(encoding="utf-8"))
            fresh_index = json.loads((fresh_out / "index.json").read_text(encoding="utf-8"))
            self.assertEqual(len(batched_index), 3)
            self.assertEqual(len(fresh_index), 3)
            for b_row, f_row in zip(batched_index, fresh_index):
                self.assertEqual((b_row["mode"], b_row["depth"], b_row["metrics"]),
                                 (f_row["mode"], f_row["depth"], f_row["metrics"]))
                b_rep = json.loads(Path(b_row["results"]).read_text(encoding="utf-8"))
                f_rep = json.loads(Path(f_row["results"]).read_text(encoding="utf-8"))
                self.assertTrue(b_rep["process"]["sharedProcess"])
                self.assertFalse(f_rep["process"]["sharedProcess"])
                self.assertEqual(b_rep["process"]["runner"], "dotnet-exec")
                self.assertTrue((Path(b_row["results"]).parent / "test.log").is_file())
                b_convs, f_convs = b_rep["conversations"], f_rep["conversations"]
                self.assertEqual([conv["id"] for conv in b_convs], [conv["id"] for conv in f_convs])
                for b_conv, f_conv in zip(b_convs, f_convs):
                    self.assertEqual([turn["id"] for turn in b_conv["turns"]], [turn["id"] for turn in f_conv["turns"]])
                    for b_turn, f_turn in zip(b_conv["turns"], f_conv["turns"]):
                        self.assertEqual(b_turn["disposition"], f_turn["disposition"])
                        self.assertEqual(b_turn["playableCitationFactCoverage"], f_turn["playableCitationFactCoverage"])
                        self.assertEqual(b_turn["historyMatches"], f_turn["historyMatches"])


FAKE_RUNNER = """
import json, os, sys
manifest = json.load(open(os.environ["UINDOSILL_ASK_EVAL_MANIFEST"], encoding="utf-8"))
for arm in manifest.get("arms") or [manifest]:
    with open(arm["resultsPath"], "w", encoding="utf-8") as results:
        if str(arm["depth"]) == os.environ.get("FAKE_STOP_AT"):
            results.write('{"model"')
            sys.exit(3)
        json.dump({"model": {"file": manifest["modelPath"], "backend": "Cpu"}, "depth": arm["depth"],
                   "mode": arm["mode"], "armElapsedSeconds": 0.01, "conversations": [], "engineLoads": []}, results)
"""


class ArmProcessTests(unittest.TestCase):
    """Drive the whole script with a stand-in for the .NET runner, so no model is ever loaded."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        self.output = self.root / "out"
        self.runner = self.root / "runner.py"
        self.runner.write_text(FAKE_RUNNER, encoding="utf-8")
        self.harness = self.root / lab.PROJECT / "AskProductEvaluationTests.cs"
        self.harness.parent.mkdir(parents=True)
        self.harness.write_text("ArmConfig config.Arms", encoding="utf-8")
        model = self.root / "model.gguf"
        model.write_bytes(b"model")
        server = self.root / "llm/cpu" / ("llama-server.exe" if os.name == "nt" else "llama-server")
        server.parent.mkdir(parents=True)
        server.write_bytes(b"server")
        self.live = ("--model", str(model), "--server-root", str(self.root / "llm"), "--allow-low-memory")

    def run_lab(self, *args, stop_at=""):
        """Run the script and return its exit code, stderr and the number of processes it started."""
        starts = []
        run_logged = lab.run_logged

        def counted(*call, **options):
            starts.append(call)
            return run_logged(*call, **options)

        argv = [str(SCRIPT), "--no-build", "--repo", str(self.root), "--output", str(self.output), *args]
        errors = io.StringIO()
        code = 0
        with mock.patch.object(sys, "argv", argv), \
                mock.patch.dict(os.environ, {"FAKE_STOP_AT": stop_at}), \
                mock.patch.object(lab, "run_logged", counted), \
                mock.patch.object(lab.shutil, "which", return_value="dotnet"), \
                mock.patch.object(lab, "resolve_test_command",
                                  return_value=([sys.executable, str(self.runner)], "fake")), \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(errors):
            try:
                lab.main()
            except SystemExit as stop:
                code = stop.code
        return code, errors.getvalue(), len(starts)

    def read(self, name):
        return json.loads((self.output / name).read_text(encoding="utf-8"))

    def test_live_arms_get_their_own_process_by_default(self):
        code, errors, starts = self.run_lab(*self.live)
        self.assertEqual((code, errors, starts), (0, "", 3))
        self.assertEqual([row["sharedProcess"] for row in self.read("index.json")], [False] * 3)
        process = self.read("arm-02/results.json")["process"]
        self.assertEqual((process["batchArmPosition"], process["batchWideFields"]), (1, []))

    def test_reusing_a_loaded_model_is_explicit_and_labelled(self):
        code, errors, starts = self.run_lab(*self.live, "--reuse-loaded-model")
        self.assertEqual((code, starts), (0, 1))
        self.assertIn("Do not compare", errors)
        self.assertEqual([(row["sharedProcess"], row["batchArmPosition"]) for row in self.read("index.json")],
                         [(True, 1), (True, 2), (True, 3)])
        process = self.read("arm-02/results.json")["process"]
        self.assertEqual(process["batchWideFields"], [name for name in lab.PROCESS_WIDE_FIELDS if name in process])

    def test_reuse_needs_a_model_and_a_harness_that_supports_it(self):
        self.assertEqual(self.run_lab("--reuse-loaded-model")[0], 2)
        self.assertEqual(self.run_lab(*self.live, "--reuse-loaded-model", "--fresh-process-per-arm")[0], 2)
        self.harness.write_text("an older lab test", encoding="utf-8")
        code, errors, starts = self.run_lab(*self.live, "--reuse-loaded-model")
        self.assertEqual((code, starts), (1, 0))
        self.assertIn("cannot run several arms in one process", errors)
        self.assertFalse(self.output.exists())

    def test_older_harness_gets_the_same_live_isolation_and_a_scripted_note(self):
        self.harness.write_text("an older lab test", encoding="utf-8")
        self.assertEqual(self.run_lab(*self.live), (0, "", 3))
        self.output = self.root / "scripted"
        code, errors, starts = self.run_lab()
        self.assertEqual((code, starts), (0, 3))
        self.assertIn("runs one arm per process", errors)

    def test_skipped_arms_are_reported_in_a_normal_run(self):
        code, errors, starts = self.run_lab(*self.live, "--mode", "Automatic", "--mode", "WholeTranscript", "--depth", "4", "--depth", "8")
        self.assertEqual((code, starts), (0, 3))
        self.assertIn("skipped WholeTranscript depth 4, covered by arm-03", errors)
        self.assertEqual([row["omittedDuplicates"] for row in self.read("index.json")],
                         [[], [], [{"depth": 4, "reason": "WholeTranscript ignores evidence depth"}]])

    def test_a_batch_that_stops_early_keeps_and_reports_finished_arms(self):
        code, errors, starts = self.run_lab(stop_at="6")
        self.assertEqual((code, starts), (1, 1))
        self.assertIn("Command exited 3", errors)
        self.assertIn("1 of 3 arms finished", errors)
        self.assertFalse((self.output / "index.json").exists())
        partial = self.read("index.partial.json")
        self.assertEqual([Path(row["results"]).parent.name for row in partial["completed"]], ["arm-01"])
        self.assertEqual([row["arm"] for row in partial["unfinished"]], ["arm-02", "arm-03"])
        report = self.read("arm-01/results.json")
        self.assertIn("metrics", report)
        self.assertEqual(report["process"]["exitCode"], 3)

    def test_separate_processes_stop_at_the_first_failure(self):
        code, _, starts = self.run_lab(*self.live, stop_at="6")
        self.assertEqual((code, starts), (1, 2))
        self.assertEqual([row["arm"] for row in self.read("index.partial.json")["unfinished"]], ["arm-02", "arm-03"])

    def test_a_missing_result_points_at_a_stale_build(self):
        # A build from before batching reads only the first arm and exits successfully.
        self.runner.write_text(FAKE_RUNNER.replace('manifest.get("arms") or [manifest]', "[manifest]"), encoding="utf-8")
        code, errors, _ = self.run_lab()
        self.assertEqual(code, 1)
        self.assertIn("Lab produced no result for arm-02", errors)
        self.assertIn("run without --no-build", errors)

    def test_non_finite_min_available_ram_gib_is_rejected_cleanly(self):
        model_path = Path(self.live[1])
        for bad in ("inf", "-inf", "nan", "1e300"):
            with self.subTest(value=bad):
                code, errors, starts = self.run_lab(*self.live, f"--min-available-ram-gib={bad}")
                self.assertEqual((code, starts), (2, 0))
                self.assertIn("finite positive number", errors)
                with self.assertRaises(ValueError):
                    lab.evaluate_memory_preflight(
                        [model_path], backend="Cpu", draft=False, min_available_ram_gib=float(bad)
                    )
