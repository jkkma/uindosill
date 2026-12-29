import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from uindosill_engines import placement
from uindosill_engines.diariser import onnx_export
from uindosill_engines.protocol import RequestError
from uindosill_engines.serve import Session
from uindosill_engines.translator import parity


class DiagnosticsTests(unittest.TestCase):
    def test_reference_regeneration_uses_only_the_loaded_checkpoint(self):
        with TemporaryDirectory() as temp:
            fixtures = parity.fixtures()
            for fixture in fixtures:
                fixture["referencePath"] = str(Path(temp) / Path(fixture["referencePath"]).name)
                Path(fixture["referencePath"]).write_text("{", encoding="utf-8")
            engine = SimpleNamespace(translate=lambda text: "translated " + text)
            session = Session()
            session.translator = SimpleNamespace(
                loaded=True, _engine=engine, capabilities=lambda: {"backend": "cpu"})
            request = {"engine": "translator"}
            with patch.object(parity, "fixtures", return_value=fixtures):
                for fixture in fixtures:
                    engine.vocab_size = fixture["vocabSize"]
                    report = session.write_parity_reference(request, None)
                    self.assertEqual(fixture["referencePath"], report["path"])
                    self.assertEqual(len(fixture["sources"]), report["translations"])
                    reference = json.loads(Path(report["path"]).read_text(encoding="utf-8"))
                    for key in ("family", "model", "revision", "vocabSize"):
                        self.assertEqual(fixture[key], reference[key])
                    self.assertTrue(parity.check(engine)["passed"])
                    reference["_"] = "recorded run"
                    path = Path(report["path"])
                    path.write_text(json.dumps(reference), encoding="utf-8")
                    session.write_parity_reference(request, None)
                    self.assertEqual("recorded run", json.loads(path.read_text(encoding="utf-8"))["_"])
                engine.vocab_size = 1
                with self.assertRaisesRegex(RequestError, "no parity fixture"):
                    session.write_parity_reference(request, None)
                session.translator.capabilities = lambda: {"backend": "webgpu"}
                with self.assertRaisesRegex(RequestError, "cpu"):
                    session.write_parity_reference(request, None)

    def test_malformed_fixtures_cannot_pass_parity(self):
        with TemporaryDirectory() as temp:
            path = Path(temp) / "reference.json"
            engine = SimpleNamespace(translate=lambda text: text)
            for source, target in (([], []), (["a"], []), ("a", ["a"]), ([1], [1]), (["a"], [None])):
                fixture = {"sources": source, "referencePath": str(path)}
                path.write_text(json.dumps({"translations": target}), encoding="utf-8")
                with patch.object(parity, "fixture_for", return_value=fixture), self.assertRaises(ValueError):
                    parity.check(engine)

    def test_corrupt_profile_is_distinct_from_absence_and_other_sessions_are_closed(self):
        with TemporaryDirectory() as temp:
            path = Path(temp) / "profile"
            missing = SimpleNamespace(end_profiling=lambda: str(path))
            self.assertEqual({}, placement.end(missing))
            for malformed in ({}, [None], [{"cat": "Node", "args": []}]):
                path.write_text(json.dumps(malformed), encoding="utf-8")
                with self.assertRaises(ValueError):
                    placement.end(missing)
                self.assertFalse(path.exists())
            path.write_text("{", encoding="utf-8")
            other = Path(temp) / "other"
            other.write_text("[]", encoding="utf-8")
            sessions = {"encoder": missing, "decoder": SimpleNamespace(end_profiling=lambda: str(other))}
            engine = SimpleNamespace(sessions_by_part=lambda: sessions)
            session = Session()
            session.translator = SimpleNamespace(
                loaded=True, _engine=engine, capabilities=lambda: {"backend": "cpu"})
            with patch.object(parity, "check", return_value={"available": True}):
                with self.assertRaisesRegex(RequestError, "could not read.*encoder"):
                    session.placement({"engine": "translator"}, None)
            self.assertFalse(path.exists())
            self.assertFalse(other.exists())

    def test_placement_reports_no_sessions_separately_from_no_profile(self):
        session = Session()
        session.translator = SimpleNamespace(
            loaded=True, _engine=SimpleNamespace(sessions_by_part=lambda: {}),
            capabilities=lambda: {"backend": "cpu"})
        with patch.object(parity, "check", return_value={"available": True}):
            with self.assertRaisesRegex(RequestError, "no ONNX Runtime session to measure") as refusal:
                session.placement({"engine": "translator"}, None)
        self.assertEqual("request", refusal.exception.kind)

    def test_placement_reads_an_older_single_session(self):
        with TemporaryDirectory() as temp:
            path = Path(temp) / "profile.json"
            path.write_text(json.dumps([
                {"cat": "Node", "args": {"provider": "CPUExecutionProvider"}},
            ]), encoding="utf-8")
            session = Session()
            session.translator = SimpleNamespace(
                loaded=True, _engine=SimpleNamespace(sess=SimpleNamespace(end_profiling=lambda: str(path))),
                capabilities=lambda: {"backend": "cpu"})
            with patch.object(parity, "check", return_value={"available": True}):
                report = session.placement({"engine": "translator"}, None)

            self.assertEqual(["model"], list(report["parts"]))
            self.assertEqual(1, report["parts"]["model"]["onCpu"])
            self.assertFalse(path.exists())

    def test_graph_sweep_rejects_an_embedding_only_fallback(self):
        cpu = "CPUExecutionProvider"
        gpu = "WebGpuExecutionProvider"

        def session(path, providers):
            return SimpleNamespace(get_providers=lambda: [cpu] if path == "embed" else providers)

        ort = SimpleNamespace(get_available_providers=lambda: [cpu, gpu], InferenceSession=session)
        modules = {"onnxruntime": ort, "numpy": SimpleNamespace(), "torch": SimpleNamespace(manual_seed=lambda _: None)}
        with patch.dict("sys.modules", modules), patch.multiple(
            onnx_export, PARITY_SEGMENTATION_BATCHES=(), PARITY_EMBEDDING_SHAPES=()
        ):
            result = onnx_export._sweep("seg", "embed", None, None, None, 0, lambda: None)
        self.assertIn("embedding", result["webgpu"]["error"])
        self.assertNotIn("provider_used", result["webgpu"])
        self.assertEqual(cpu, result["cpu"]["provider_used"])
