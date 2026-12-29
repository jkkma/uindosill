"""Process-tree sampling for the Ask product evaluation."""

from concurrent.futures import ThreadPoolExecutor
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest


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

                child_rss = lab.linux_rss_bytes(child.pid)
                self.assertIsNotNone(child_rss)
                self.assertGreaterEqual(child_rss, 20 * 1024 * 1024)
                parent_rss = _self_rss_bytes()
                tree_rss = lab.linux_rss_bytes(os.getpid())
                self.assertIsNotNone(tree_rss)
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
            child_rss = lab.linux_rss_bytes(child.pid)
            self.assertIsNotNone(child_rss)
            parent_rss = _self_rss_bytes()
            tree_rss = lab.linux_rss_bytes(os.getpid())
            self.assertIsNotNone(tree_rss)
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

            self.assertEqual(lab.linux_rss_bytes(1, proc), (1 + 2 + 3 + 4) * 1024)

    def test_handles_cycles_vanished_children_and_missing_root_or_proc(self):
        with tempfile.TemporaryDirectory() as directory:
            proc = Path(directory)
            self.assertIsNone(lab.linux_rss_bytes(999, proc))
            self.assertIsNone(lab.linux_rss_bytes(1, proc / "missing"))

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

            self.assertEqual(lab.linux_rss_bytes(1, proc), (10 + 20) * 1024)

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

            self.assertEqual(lab.linux_rss_bytes(10, proc), (100 + 200 + 300) * 1024)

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
            self.assertEqual(lab.linux_rss_bytes(10, proc), 300 * 1024)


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
        arms, dedup = lab.plan_arms(None, ["WholeTranscript", "WholeTranscript"], None)
        self.assertEqual([(a["mode"], a["depth"]) for a in arms], [("WholeTranscript", 8)])
        self.assertEqual(len(dedup), 2)

        mixed_arms, mixed_dedup = lab.plan_arms(
            [Path("a.gguf"), Path("a.gguf")],
            ["Automatic", "WholeTranscript"],
            [4, 6, 8, 8],
        )
        self.assertEqual(
            [(a["number"], a["mode"], a["depth"]) for a in mixed_arms],
            [(1, "Automatic", 4), (2, "Automatic", 6), (3, "Automatic", 8), (4, "WholeTranscript", 8)],
        )
        self.assertEqual(len(mixed_dedup), 2)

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

    def test_needs_restore_detects_missing_fresh_and_stale_assets(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            (repo / "Directory.Packages.props").write_text("<Project />", encoding="utf-8")
            project = repo / lab.PROJECT
            (project / "obj").mkdir(parents=True)
            csproj = project / "Parakeet.App.Tests.csproj"
            csproj.write_text("<Project />", encoding="utf-8")

            self.assertTrue(lab.needs_restore(repo))
            assets = project / "obj" / "project.assets.json"
            assets.write_text("{}", encoding="utf-8")
            os.utime(repo / "Directory.Packages.props", (1000, 1000))
            os.utime(csproj, (1000, 1000))
            os.utime(assets, (2000, 2000))
            self.assertFalse(lab.needs_restore(repo))

            os.utime(repo / "Directory.Packages.props", (3000, 3000))
            self.assertTrue(lab.needs_restore(repo))

    def test_resolve_test_command_prefers_direct_apphost_then_dll_then_dotnet_test(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            out_dir = repo / lab.PROJECT / "bin" / "Release" / "net10.0"
            out_dir.mkdir(parents=True)

            cmd, runner = lab.resolve_test_command(repo, "dotnet")
            self.assertEqual(runner, "dotnet-test")
            self.assertEqual(cmd[:2], ["dotnet", "test"])

            dll = out_dir / "Parakeet.App.Tests.dll"
            dll.write_bytes(b"dll")
            cmd, runner = lab.resolve_test_command(repo, "dotnet")
            self.assertEqual(runner, "dotnet-exec")
            self.assertEqual(cmd[:3], ["dotnet", "exec", str(dll)])

            apphost = out_dir / ("Parakeet.App.Tests.exe" if os.name == "nt" else "Parakeet.App.Tests")
            apphost.write_bytes(b"bin")
            if os.name != "nt":
                apphost.chmod(0o755)
            cmd, runner = lab.resolve_test_command(repo, "dotnet")
            self.assertEqual(runner, "xunit-direct")
            self.assertEqual(cmd[0], str(apphost))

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
            self.assertEqual(payload["processBatches"], 1)
            self.assertEqual(payload["models"][0]["modelSha256"], hashlib.sha256(b"synthetic-model").hexdigest())
            self.assertEqual(payload["models"][0]["draftModelSha256"], hashlib.sha256(b"synthetic-draft").hexdigest())
            self.assertEqual(payload["server"]["sha256"], hashlib.sha256(b"synthetic-server").hexdigest())

            allowed = subprocess.run(
                [*base, "--min-available-ram-gib", "999999", "--allow-low-memory"],
                cwd=REPO_ROOT, capture_output=True, text=True, check=False,
            )
            self.assertEqual(allowed.returncode, 0, allowed.stderr)
            self.assertFalse(unused_out.exists())

    def test_batched_scripted_arms_match_fresh_process_arms(self):
        apphost = REPO_ROOT / lab.PROJECT / "bin" / "Release" / "net10.0" / (
            "Parakeet.App.Tests.exe" if os.name == "nt" else "Parakeet.App.Tests"
        )
        if not apphost.is_file():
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
                self.assertEqual(b_rep["process"]["runner"], "xunit-direct")
                self.assertTrue((Path(b_row["results"]).parent / "test.log").is_file())
                for b_conv, f_conv in zip(b_rep["conversations"], f_rep["conversations"]):
                    for b_turn, f_turn in zip(b_conv["turns"], f_conv["turns"]):
                        self.assertEqual(b_turn["disposition"], f_turn["disposition"])
                        self.assertEqual(b_turn["playableCitationFactCoverage"], f_turn["playableCitationFactCoverage"])
                        self.assertEqual(b_turn["historyMatches"], f_turn["historyMatches"])
