"""Unit tests for translation ONNX export smoke-run session reuse and memory release."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock
import weakref

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "scripts" / "export-translation-onnx.py"


def load_module():
    spec = importlib.util.spec_from_file_location("export_translation_onnx", SCRIPT_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class _FakeModel:
    def __init__(self, variant: str):
        self.variant = variant


class SmokeReuseTests(unittest.TestCase):
    def setUp(self):
        self.mod = load_module()

    def test_iter_smoke_variants_computes_pytorch_once_and_reuses_each_onnx_session(self):
        pytorch_calls = []
        onnx_loads = []
        generate_calls = []
        weak_models = []

        def fake_pytorch(sentences, num_beams):
            pytorch_calls.append((list(sentences), num_beams))
            return [f"en:{s}" for s in sentences], 1.25

        def fake_load_onnx(directory: Path):
            # Previous variant must already be released before the next session opens.
            if weak_models:
                self.assertIsNone(weak_models[-1]())
            onnx_loads.append(directory.name)
            model = _FakeModel(directory.name)
            weak_models.append(weakref.ref(model))
            return model, f"tok:{directory.name}"

        def fake_generate(model, tokenizer, sentences, num_beams):
            generate_calls.append((model.variant, tokenizer, list(sentences), num_beams))
            if model.variant == "int8-merged" and sentences and sentences[0].startswith("Hallo"):
                return ["Genocococococ" for _ in sentences], 0.4
            return [f"en:{s}" for s in sentences], 0.3

        recorded_payload = {
            "files": {
                "de": {"pairs": [{"source": "Hallo Welt.", "beam6": "en:Hallo Welt."}]},
                "nl": {"pairs": [{"source": "Goedemorgen.", "beam6": "en:Goedemorgen."}]},
                "empty": {"pairs": []},
            }
        }

        with tempfile.TemporaryDirectory(prefix="export-smoke-") as td:
            root = Path(td)
            ref_path = root / "decode-comparison.json"
            ref_path.write_text(json.dumps(recorded_payload), encoding="utf-8")

            variants = ["fp32-split", "fp32-merged", "int8-merged"]
            with (
                mock.patch.object(self.mod, "translate_with_pytorch", new=fake_pytorch),
                mock.patch.object(self.mod, "load_onnx_translator", new=fake_load_onnx),
                mock.patch.object(self.mod, "_generate", new=fake_generate),
            ):
                results = dict(self.mod.iter_smoke_variants(root, variants, 6, ref_path))

        self.assertEqual(len(pytorch_calls), 1)
        self.assertEqual(onnx_loads, variants)
        # Each variant runs once on SMOKE_SENTENCES plus once per non-empty recorded language (de, nl).
        self.assertEqual(len(generate_calls), len(variants) * 3)
        # Sessions are released before moving on, so no variant lingers in memory.
        self.assertTrue(all(ref() is None for ref in weak_models))

        self.assertEqual(set(results.keys()), set(variants))
        self.assertEqual(results["fp32-merged"]["identical"], len(self.mod.SMOKE_SENTENCES))
        self.assertEqual(results["fp32-merged"]["pytorchSeconds"], 1.25)
        self.assertEqual(results["fp32-merged"]["againstRecordedRun"]["de"]["identical"], 1)
        self.assertEqual(results["fp32-merged"]["againstRecordedRun"]["nl"]["identical"], 1)
        self.assertNotIn("empty", results["fp32-merged"]["againstRecordedRun"])
        self.assertEqual(results["int8-merged"]["againstRecordedRun"]["de"]["degenerate"], 1)
        self.assertEqual(results["int8-merged"]["againstRecordedRun"]["de"]["identical"], 0)

    def test_direct_smoke_and_diff_against_recorded_match_batched_output_and_load_once(self):
        onnx_loads = []

        def fake_pytorch(sentences, num_beams):
            return [f"en:{s}" for s in sentences], 0.5

        def fake_load_onnx(directory: Path):
            onnx_loads.append(directory.name)
            return _FakeModel(directory.name), "tok"

        def fake_generate(model, tokenizer, sentences, num_beams):
            return [f"en:{s}" for s in sentences], 0.2

        recorded_payload = {
            "files": {
                "de": {"pairs": [{"source": "eins", "beam6": "en:eins"}]},
                "fr": {"pairs": [{"source": "un", "beam6": "en:un"}]},
                "es": {"pairs": [{"source": "uno", "beam6": "en:uno"}]},
            }
        }

        with tempfile.TemporaryDirectory(prefix="export-smoke-direct-") as td:
            root = Path(td)
            ref_path = root / "ref.json"
            ref_path.write_text(json.dumps(recorded_payload), encoding="utf-8")

            with (
                mock.patch.object(self.mod, "translate_with_pytorch", side_effect=fake_pytorch),
                mock.patch.object(self.mod, "load_onnx_translator", side_effect=fake_load_onnx),
                mock.patch.object(self.mod, "_generate", side_effect=fake_generate),
            ):
                direct = self.mod.smoke(root / "fp32-merged", 6, ref_path)
                batched = dict(self.mod.iter_smoke_variants(root, ["fp32-merged"], 6, ref_path))["fp32-merged"]
                recorded_only = self.mod.diff_against_recorded(root / "fp32-merged", recorded_payload, 6)

        self.assertEqual(direct, batched)
        self.assertEqual(recorded_only, direct["againstRecordedRun"])
        # One load for direct smoke, one for batched smoke, one for direct diff_against_recorded (3 languages).
        self.assertEqual(onnx_loads, ["fp32-merged", "fp32-merged", "fp32-merged"])

    def test_empty_smoke_variants_skips_pytorch_and_empty_recorded_skips_onnx_load(self):
        with (
            mock.patch.object(self.mod, "translate_with_pytorch") as mock_pt,
            mock.patch.object(self.mod, "load_onnx_translator") as mock_onnx,
        ):
            self.assertEqual(list(self.mod.iter_smoke_variants(Path("."), [], 6, None)), [])
            self.assertEqual(self.mod.diff_against_recorded(Path("."), {"files": {"de": {"pairs": []}}}, 6), {})
            mock_pt.assert_not_called()
            mock_onnx.assert_not_called()

    def test_degenerate_repetition_flags_loops_and_allows_normal_prose(self):
        self.assertEqual(self.mod.degenerate_repetition("Genocococococ"), "oc")
        self.assertIsNone(self.mod.degenerate_repetition("We know that that works cleanly."))
        self.assertIsNone(self.mod.degenerate_repetition("Wait...... ok"))


if __name__ == "__main__":
    unittest.main()
