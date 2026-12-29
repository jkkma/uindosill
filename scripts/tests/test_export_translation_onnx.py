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


class ExportManifestSafetyTests(unittest.TestCase):
    def setUp(self):
        self.mod = load_module()

    def test_derived_only_reruns_verify_source_and_keep_skip_export_working(self):
        def write_graphs(directory, merged):
            self.assertTrue(merged)
            directory.mkdir(parents=True, exist_ok=True)
            for name in ("encoder_model.onnx", "decoder_model_merged.onnx"):
                (directory / name).write_bytes(name.encode())
            return 1.0

        transformers = mock.Mock()
        transformers.AutoConfig.from_pretrained.return_value = mock.Mock(
            _commit_hash="rev-1", vocab_size=100, d_model=16, encoder_layers=1, decoder_layers=1,
            max_position_embeddings=64, share_encoder_decoder_embeddings=True,
        )
        with (
            tempfile.TemporaryDirectory(prefix="export-reuse-") as td,
            mock.patch.dict("sys.modules", {"transformers": transformers}),
            mock.patch.object(self.mod, "partial_is_a_descriptor", return_value=False),
            mock.patch.object(self.mod, "toolchain", return_value={}),
            mock.patch.object(self.mod, "initialiser_report", return_value={
                "byElementType": {}, "vocabSizedInitialisers": [],
            }),
            mock.patch.object(self.mod, "export_fp32", side_effect=write_graphs) as export,
            mock.patch.object(self.mod, "quantise",
                              side_effect=lambda src, dest, ops: write_graphs(dest, True)) as quantise,
        ):
            root = Path(td)
            manifest = root / "manifest.json"
            def run(*args):
                with mock.patch("sys.argv", ["export.py", "--out", td, "--variants", *args]):
                    return self.mod.main()

            self.assertEqual(run("int8-merged"), 0)
            self.assertEqual(run("int8-merged"), 0)
            export.assert_called_once()
            self.assertEqual(quantise.call_count, 2)
            previous = json.loads(manifest.read_text())
            self.assertEqual(previous["variants"]["fp32-merged"]["revision"], "rev-1")
            # Legacy manifests store identity at the top level only.
            for entry in previous["variants"].values():
                del entry["model"], entry["revision"]
            manifest.write_text(json.dumps(previous))
            self.assertEqual(run("fp32-merged", "--skip-export"), 0)
            transformers.AutoConfig.from_pretrained.assert_called_with(self.mod.MODEL, revision="rev-1")
            saved = manifest.read_bytes()
            (root / "fp32-merged" / "encoder_model.onnx").write_bytes(b"changed")
            for args in (("fp32-merged", "--skip-export"), ("int8-merged",)):
                with self.assertRaisesRegex(SystemExit, "recorded digests"):
                    run(*args)
                self.assertEqual(manifest.read_bytes(), saved)
            self.assertEqual(quantise.call_count, 2)

            # A standalone inventory remains possible, but it cannot establish a checkpoint.
            td = str(root / "inventory")
            write_graphs(Path(td) / "fp32-merged", True)
            self.assertEqual(run("fp32-merged", "--skip-export"), 0)
            inventory = json.loads((Path(td) / "manifest.json").read_text())
            self.assertIsNone(inventory["variants"]["fp32-merged"]["model"])
            self.assertIsNone(inventory["variants"]["fp32-merged"]["revision"])
            with self.assertRaisesRegex(SystemExit, "no matching checkpoint"):
                run("int8-merged")

        with tempfile.TemporaryDirectory(prefix="export-layout-") as td:
            directory = Path(td) / "fp32-merged"
            directory.mkdir()
            (directory / "encoder_model.onnx").write_bytes(b"only encoder")
            with self.assertRaisesRegex(SystemExit, "graph layout"):
                self.mod.checked_variant(directory)

    def test_describe_directory_rejects_missing_variant_dir(self):
        with tempfile.TemporaryDirectory(prefix="export-missing-") as td:
            with self.assertRaises(FileNotFoundError):
                self.mod.describe_directory(Path(td) / "fp32-merged")

    def test_damaged_manifest_fails_loudly_without_erasing_file(self):
        with tempfile.TemporaryDirectory(prefix="export-damaged-") as td:
            manifest_path = Path(td) / "manifest.json"
            manifest_path.write_text('{"model": "x", "variants": {', encoding="utf-8")
            with self.assertRaises(SystemExit) as ctx:
                self.mod.load_existing_manifest(manifest_path)
            self.assertIn("damaged", str(ctx.exception))
            self.assertEqual(manifest_path.read_text(encoding="utf-8"), '{"model": "x", "variants": {')

    def test_merge_manifest_refuses_different_checkpoint_or_revision(self):
        with tempfile.TemporaryDirectory(prefix="export-mismatch-") as td:
            manifest_path = Path(td) / "manifest.json"
            existing = {
                "model": "Helsinki-NLP/model-a",
                "revision": "rev-1",
                "variants": {
                    "fp32-merged": {"model": "Helsinki-NLP/model-a", "revision": "rev-1", "totalBytes": 10},
                },
            }
            manifest_path.write_text(json.dumps(existing), encoding="utf-8")

            with self.assertRaises(SystemExit) as model_err:
                self.mod.merge_and_write_manifest(
                    manifest_path,
                    {"model": "staka/fugumt-ja-en", "revision": "rev-1", "variants": {"fp16-merged": {}}},
                )
            self.assertIn("different checkpoint", str(model_err.exception))

            with self.assertRaises(SystemExit) as rev_err:
                self.mod.merge_and_write_manifest(
                    manifest_path,
                    {"model": "Helsinki-NLP/model-a", "revision": "rev-2", "variants": {"fp16-merged": {}}},
                )
            self.assertIn("different revision", str(rev_err.exception))

    def test_merge_manifest_carries_compatible_variants_atomically(self):
        with tempfile.TemporaryDirectory(prefix="export-merge-") as td:
            root = Path(td)
            manifest_path = root / "manifest.json"
            existing = {
                "model": "Helsinki-NLP/model-a",
                "revision": "rev-1",
                "variants": {
                    "fp32-merged": {"model": "Helsinki-NLP/model-a", "revision": "rev-1", "totalBytes": 10},
                },
            }
            manifest_path.write_text(json.dumps(existing), encoding="utf-8")
            merged = self.mod.merge_and_write_manifest(
                manifest_path,
                {
                    "model": "Helsinki-NLP/model-a",
                    "revision": "rev-1",
                    "variants": {
                        "fp16-merged": {"model": "Helsinki-NLP/model-a", "revision": "rev-1", "totalBytes": 5},
                    },
                },
            )
            self.assertEqual(set(merged["variants"].keys()), {"fp32-merged", "fp16-merged"})
            self.assertIn("carriedForward", merged["variants"]["fp32-merged"])
            self.assertEqual(list(root.glob("*.tmp")), [])
            on_disk = json.loads(manifest_path.read_text(encoding="utf-8"))
            self.assertEqual(on_disk["variants"]["fp16-merged"]["totalBytes"], 5)

    def test_skip_export_rejects_missing_or_graphless_variant_directory(self):
        with tempfile.TemporaryDirectory(prefix="export-skip-") as td:
            out = Path(td)
            empty_variant = out / "fp32-merged"
            empty_variant.mkdir()
            (empty_variant / "config.json").write_text("{}", encoding="utf-8")

            fake_config = mock.Mock(
                vocab_size=100, d_model=16, encoder_layers=1, decoder_layers=1,
                max_position_embeddings=64, share_encoder_decoder_embeddings=True,
            )
            fake_transformers = mock.MagicMock()
            fake_transformers.AutoConfig.from_pretrained.return_value = fake_config

            with (
                mock.patch.dict("sys.modules", {"transformers": fake_transformers}),
                mock.patch.object(self.mod, "checkpoint_revision", return_value="rev-1"),
                mock.patch.object(self.mod, "partial_is_a_descriptor", return_value=False),
                mock.patch.object(self.mod, "toolchain", return_value={"python": "3.12"}),
            ):
                with mock.patch("sys.argv", ["export-translation-onnx.py", "--out", str(out), "--variants", "fp32-merged", "--skip-export"]):
                    with self.assertRaises(SystemExit) as no_onnx:
                        self.mod.main()
                    self.assertIn("no .onnx graphs", str(no_onnx.exception))

                with mock.patch("sys.argv", ["export-translation-onnx.py", "--out", str(out), "--variants", "fp32", "--skip-export"]):
                    with self.assertRaises(SystemExit) as missing_dir:
                        self.mod.main()
                    self.assertIn("does not exist", str(missing_dir.exception))


if __name__ == "__main__":
    unittest.main()
