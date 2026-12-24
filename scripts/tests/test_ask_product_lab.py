"""Process-tree sampling for the Ask product evaluation."""

from concurrent.futures import ThreadPoolExecutor
import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "measure-ask-product.py"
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
