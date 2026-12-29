"""Focused local regression tests for Python and PowerShell lab/evaluation scripts."""

from __future__ import annotations

import email
import importlib.util
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPTS = REPO_ROOT / "scripts"
PWSH = shutil.which("pwsh")


def load_script(name: str, module_name: str):
    path = SCRIPTS / name
    spec = importlib.util.spec_from_file_location(module_name, path)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


def write_wav_with_extra_chunk(path: Path, pcm: bytes, extra_bytes: bytes = b"LISTMETA1234") -> None:
    fmt = struct.pack("<HHIIHH", 1, 1, 16000, 32000, 2, 16)
    junk = b"JUNK" + struct.pack("<I", len(extra_bytes)) + extra_bytes + (b"\x00" if len(extra_bytes) % 2 else b"")
    data = b"data" + struct.pack("<I", len(pcm)) + pcm + (b"\x00" if len(pcm) % 2 else b"")
    body = b"WAVE" + b"fmt " + struct.pack("<I", len(fmt)) + fmt + junk + data
    path.write_bytes(b"RIFF" + struct.pack("<I", len(body)) + body)


class NoticeCollectorRegressionTests(unittest.TestCase):
    def test_missing_bundle_hits_documented_diagnostic_instead_of_cwd(self):
        env = {k: v for k, v in os.environ.items() if k != "UINDOSILL_PYTHON_BUNDLE"}
        env["UINDOSILL_PYTHON_BUNDLE"] = ""
        res = subprocess.run(
            [sys.executable, str(SCRIPTS / "collect-python-notices.py"), "--check"],
            cwd=REPO_ROOT, env=env, capture_output=True, text=True,
        )
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("no bundle given", res.stderr)

    def test_folded_whitespace_license_header_falls_through_to_classifiers(self):
        mod = load_script("collect-python-notices.py", "collect_python_notices")
        msg = email.message_from_string(
            "Metadata-Version: 2.1\n"
            "Name: demo\n"
            "License:\n"
            "    \n"
            "Classifier: License :: OSI Approved :: MIT License\n"
        )
        self.assertEqual(mod.licence_label(msg), "MIT License")


class ValidateDerRegressionTests(unittest.TestCase):
    def test_empty_fixture_directory_fails_loudly(self):
        mod = load_script("validate-der.py", "validate_der")
        with tempfile.TemporaryDirectory(prefix="val-der-empty-") as td:
            with mock.patch.object(mod, "FIXTURES", Path(td)):
                with self.assertRaises(SystemExit) as ctx:
                    mod.compute_expected()
                self.assertIn("no *.ref.rttm", str(ctx.exception))


class TalReferencesRegressionTests(unittest.TestCase):
    def test_colliding_sanitised_speaker_labels_stay_distinct(self):
        mod = load_script("make-tal-references.py", "make_tal_references")
        with tempfile.TemporaryDirectory(prefix="tal-collide-") as td:
            root = Path(td)
            data_path = root / "test-transcripts-aligned.json"
            out_dir = root / "out"
            data_path.write_text(
                json.dumps(
                    {
                        "ep-1": [
                            {"speaker": "ira glass", "role": "host", "act": 1, "act_title": "Intro", "utterance_start": 0.0, "utterance_end": 70.0},
                            {"speaker": "ira_glass", "role": "guest", "act": 1, "act_title": "Intro", "utterance_start": 70.0, "utterance_end": 140.0},
                            {"speaker": "", "role": "other", "act": 1, "act_title": "Intro", "utterance_start": 140.0, "utterance_end": 210.0},
                            {"speaker": "UNKNOWN", "role": "other", "act": 1, "act_title": "Intro", "utterance_start": 210.0, "utterance_end": 280.0},
                        ]
                    }
                ),
                encoding="utf-8",
            )
            rc = mod.main(["--data", str(data_path), "--out", str(out_dir), "--min-seconds", "10"])
            self.assertEqual(rc, 0)
            manifest = json.loads((out_dir / "stretches.json").read_text(encoding="utf-8"))
            stretch = manifest["stretches"][0]
            self.assertEqual(stretch["nominalVoices"], 4)
            self.assertEqual(len(set(stretch["speakers"])), 4)
            self.assertEqual(len(stretch["shares"]), 4)
            rttm_lines = (out_dir / stretch["reference"]).read_text(encoding="utf-8").splitlines()
            rttm_speakers = {line.split()[7] for line in rttm_lines}
            self.assertEqual(len(rttm_speakers), 4)
            self.assertEqual(rttm_speakers, set(stretch["speakers"]))


class MeasureTranslationRegressionTests(unittest.TestCase):
    def test_reused_out_clears_stale_degenerate_and_floor_only_skips_stale_adequacy(self):
        mod = load_script("measure-translation.py", "measure_translation")
        with tempfile.TemporaryDirectory(prefix="measure-tr-") as td:
            root = Path(td)
            out = root / "out"
            (out / "hypotheses").mkdir(parents=True)
            (out / "degenerate.jsonl").write_text('{"stale": true}\n', encoding="utf-8")
            (out / "hypotheses" / "es.jsonl").write_text(
                json.dumps({"id": "1", "source": "hola", "hypothesis": "stale", "reference": "hello"}) + "\n",
                encoding="utf-8",
            )

            en_tsv = root / "en.tsv"
            es_tsv = root / "es.tsv"
            en_rows = [f"{i}\tf{i}.wav\thello number {i}\n" for i in range(1, 220)]
            es_rows = [f"{i}\tf{i}.wav\thola numero {i}\n" for i in range(1, 220)]
            en_tsv.write_text("".join(en_rows), encoding="utf-8")
            es_tsv.write_text("".join(es_rows), encoding="utf-8")

            def fake_fetch(config, split):
                return (en_tsv, "aa") if config == "en_us" else (es_tsv, "bb")

            with (
                mock.patch.object(mod, "fetch_split", side_effect=fake_fetch),
                mock.patch.object(mod, "score", return_value=(25.0, "nrefs:1|case:mixed")),
                mock.patch.object(mod, "toolchain", return_value={"python": "3.12"}),
                mock.patch("sys.argv", [
                    "measure-translation.py", "--floor-only", "--languages", "es",
                    "--sentences", "5", "--adequacy-sheet", "--out", str(out), "--variant", str(root / "fake"),
                ]),
            ):
                rc = mod.main()
            self.assertEqual(rc, 0)
            self.assertFalse((out / "adequacy-es-en.md").exists())
            result = json.loads((out / "translation-quality.json").read_text(encoding="utf-8"))
            self.assertFalse(any("maintainer's to ratify" in note for note in result["notMeasured"]))

            # Score twice into the same directory, first with a repeated unit and then without.
            transformers = mock.Mock()
            transformers.AutoTokenizer.from_pretrained.return_value.return_value = {"input_ids": [1]}
            runtime = mock.Mock()
            with (
                mock.patch.dict(sys.modules, {"transformers": transformers, "optimum.onnxruntime": runtime}),
                mock.patch.object(mod, "fetch_split", side_effect=fake_fetch),
                mock.patch.object(mod, "score", return_value=(25.0, "test")),
                mock.patch.object(mod, "toolchain", return_value={}),
                mock.patch.object(mod, "translate", return_value=(["example"], 1.0)),
                mock.patch.object(mod, "load_degenerate_repetition", return_value=mock.Mock(side_effect=["ab", None])),
                mock.patch("sys.argv", ["measure-translation.py", "--languages", "es", "--sentences", "1",
                                        "--out", str(out), "--variant", str(root / "fake")]),
            ):
                self.assertEqual(mod.main(), 0)
                self.assertEqual(json.loads((out / "degenerate.jsonl").read_text())["language"], "es")
                self.assertEqual(mod.main(), 0)
                self.assertFalse((out / "degenerate.jsonl").exists())


class MeasureCascadeRegressionTests(unittest.TestCase):
    def test_reused_out_refreshes_requested_ids_and_preserves_other_files(self):
        mod = load_script("measure-cascade.py", "measure_cascade")
        with tempfile.TemporaryDirectory(prefix="cascade-reuse-") as td:
            root = Path(td)
            # Refresh the selected clip even when an old recording has exactly the same size.
            tar_path = root / "audio.tar.gz"
            clip_src = root / "a.wav"
            clip_src.write_bytes(b"RIFF0000WAVE")
            with tarfile.open(tar_path, "w:gz") as tf:
                tf.add(clip_src, arcname="clips/a.wav")
            audio_dir = root / "audio"
            audio_dir.mkdir()
            stale_wav = audio_dir / "999.wav"
            stale_wav.write_bytes(b"stale")
            (audio_dir / "1.wav").write_bytes(b"x" * clip_src.stat().st_size)
            clips = mod.extract(tar_path, {"1": "a.wav"}, audio_dir)
            self.assertEqual(stale_wav.read_bytes(), b"stale")
            self.assertEqual(clips["1"].read_bytes(), clip_src.read_bytes())
            self.assertEqual(list(clips.keys()), ["1"])

            # An old same-id transcript must never stand in for a missing or failed result.
            text_dir = root / "asr"
            text_dir.mkdir()
            (text_dir / "stale.txt").write_text("old", encoding="utf-8")
            (text_dir / "1 (2).txt").write_text("dup", encoding="utf-8")
            (text_dir / "1.txt").write_text("old", encoding="utf-8")
            for code in (0, 1):
                result = subprocess.CompletedProcess([], code, "", "")
                with mock.patch.object(mod, "uindosill", return_value=result), self.assertRaises(SystemExit):
                    mod.transcribe(clips, text_dir, threads=2)
                self.assertEqual((text_dir / "1.txt").read_text(), "old")
            seen_calls = []

            def fake_uindosill(*args, cwd=None):
                seen_calls.append(args)
                if args[0] == "transcribe":
                    out_idx = args.index("-o") + 1
                    (Path(args[out_idx]) / "1.txt").write_text("[00:00:00] hello world\n", encoding="utf-8")
                    return subprocess.CompletedProcess(args, 0, "", "")
                if args[0] == "wer":
                    return subprocess.CompletedProcess(
                        args, 0, json.dumps({"normaliser": "test", "hypotheses": [{}], "summed": {"wer": 0.0}}), ""
                    )
                raise AssertionError(f"Unexpected call {args}")

            with mock.patch.object(mod, "uindosill", side_effect=fake_uindosill):
                recognised, _ = mod.transcribe(clips, text_dir, threads=2)
                self.assertEqual((text_dir / "stale.txt").read_text(), "old")
                self.assertEqual((text_dir / "1 (2).txt").read_text(), "dup")
                self.assertIn("hello world", (text_dir / "1.txt").read_text())
                self.assertEqual(recognised, {"1": "hello world"})

                # word_error_rate scores only requested sentence IDs, ignoring stray files
                (text_dir / "extra.txt").write_text("stray", encoding="utf-8")
                wer_out = root / "de"
                (wer_out / "wer-reference").mkdir(parents=True)
                (wer_out / "wer-reference" / "old.txt").write_text("old ref", encoding="utf-8")
                wer = mod.word_error_rate(text_dir, {"1": "hello world"}, wer_out)
                self.assertEqual(wer["scored"], 1)
                self.assertEqual((wer_out / "wer-reference" / "old.txt").read_text(), "old ref")
                wer_call = seen_calls[1]
                self.assertIn("1.txt", wer_call)
                self.assertNotIn("extra.txt", wer_call)

    def test_compare_normaliser_verifies_weights_and_passes_model_path(self):
        mod = load_script("measure-cascade.py", "measure_cascade")
        with tempfile.TemporaryDirectory(prefix="cascade-norm-") as td:
            root = Path(td)
            variant = root / "fp32-merged"
            variant.mkdir()
            for name in mod.SHIPPING_FILES:
                (variant / name).write_bytes(name.encode())
            files = {name: mod.sha256_of(variant / name) for name in mod.SHIPPING_FILES}
            model_record = {"model": "Helsinki/m", "variant": str(variant),
                            "languages": {"de": {"scoredSentences": 1}}, "variantManifest": {"files": files}}

            run = root / "run"
            (run / "de").mkdir(parents=True)
            (run / "de" / "sentences.jsonl").write_text(
                json.dumps({"id": "1", "recognised": "eintausend", "cascade": "one thousand", "reference": "1000"}) + "\n",
                encoding="utf-8",
            )

            # Missing cascade.json must fail loudly.
            with self.assertRaises(SystemExit):
                mod.verify_cascade_weights(run)

            # Reject a subset even if its hashes match, and a complete set with a wrong digest.
            for bad_files in ({"encoder_model.onnx": files["encoder_model.onnx"]},
                              {**files, "decoder_model_merged.onnx": "0" * 64}):
                bad = {**model_record, "variantManifest": {"files": bad_files}}
                (run / "cascade.json").write_text(json.dumps(bad), encoding="utf-8")
                with self.assertRaisesRegex(SystemExit, "weight verification failed"):
                    mod.verify_cascade_weights(run)

            (run / "cascade.json").write_text(json.dumps(model_record), encoding="utf-8")
            extra = variant / "tokenizer.json"
            extra.write_text("{}", encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "weight verification failed"):
                mod.verify_cascade_weights(run)
            extra.unlink()
            with self.assertRaisesRegex(SystemExit, "did not score"):
                mod.compare_normaliser(run, "es")
            # An old result file cannot turn a no-output invocation into a successful comparison.
            (run / "normaliser").mkdir()
            old_translation = run / "normaliser" / "de-asr.en.txt"
            old_translation.write_text("stale", encoding="utf-8")
            with mock.patch.object(mod, "uindosill", return_value=subprocess.CompletedProcess([], 0, "", "")):
                with self.assertRaisesRegex(SystemExit, "produced no"):
                    mod.compare_normaliser(run, "de")
            self.assertEqual(old_translation.read_text(), "stale")
            calls = []

            def fake_uindosill(*args, cwd=None):
                calls.append(args)
                out_idx = args.index("-o") + 1
                (Path(args[out_idx]) / "de-asr.en.txt").write_text("1000\n", encoding="utf-8")
                return subprocess.CompletedProcess(args, 0, "", "")

            fake_harness = mock.Mock()
            fake_harness.score.side_effect = [(50.0, "sig"), (80.0, "sig")]
            with (
                mock.patch.object(mod, "uindosill", side_effect=fake_uindosill),
                mock.patch.object(mod, "load_translation_harness", return_value=fake_harness),
            ):
                rc = mod.compare_normaliser(run, "de")
            self.assertEqual(rc, 0)
            self.assertIn("--model-path", calls[0])
            self.assertIn(str(variant.resolve()), calls[0])
            report = json.loads((run / "normaliser" / "de-normaliser.json").read_text(encoding="utf-8"))
            self.assertEqual(report["verifiedWeightFiles"], len(files))


@unittest.skipUnless(PWSH, "pwsh is required for PowerShell script regression tests")
class PowerShellLabRegressionTests(unittest.TestCase):
    def _run_pwsh(self, script_text: str, env_extra: dict[str, str] | None = None) -> subprocess.CompletedProcess:
        env = dict(os.environ)
        if env_extra:
            env.update(env_extra)
        return subprocess.run(
            [PWSH, "-NoProfile", "-Command", script_text],
            cwd=REPO_ROOT, env=env, capture_output=True, text=True,
        )

    def test_compare_transcripts_verdict_and_end_timestamp_reporting(self):
        with tempfile.TemporaryDirectory(prefix="cmp-tr-") as td:
            root = Path(td)
            # The joined text differs even when both word lists are empty.
            a = root / "a.json"
            b = root / "b.json"
            a.write_text(json.dumps({
                "backend": "cpu", "model": "m", "audioDurationSec": 5.0, "processingSec": 1.0,
                "text": "hello world", "segments": [{"start": 0.0, "end": 5.0, "text": "hello world"}],
            }), encoding="utf-8")
            b.write_text(json.dumps({
                "backend": "vulkan", "model": "m", "audioDurationSec": 5.0, "processingSec": 1.0,
                "text": "goodbye world", "segments": [{"start": 0.0, "end": 5.0, "text": "goodbye world"}],
            }), encoding="utf-8")
            res1 = subprocess.run(
                [PWSH, "-NoProfile", "-File", str(SCRIPTS / "compare-transcripts.ps1"), "-Reference", str(a), "-Candidate", str(b)],
                cwd=REPO_ROOT, capture_output=True, text=True,
            )
            self.assertEqual(res1.returncode, 0, res1.stderr + res1.stdout)
            self.assertNotIn("The two transcripts are identical.", res1.stdout)
            self.assertIn("Joined text differs", res1.stdout)

            # An end-only timestamp shift reports the two end times.
            c = root / "c.json"
            d = root / "d.json"
            c.write_text(json.dumps({
                "backend": "cpu", "model": "m", "audioDurationSec": 5.0, "processingSec": 1.0,
                "text": "hello", "segments": [{"start": 0.0, "end": 1.2, "text": "hello", "words": [{"w": "hello", "start": 0.1, "end": 0.5, "conf": 0.9}]}],
            }), encoding="utf-8")
            d.write_text(json.dumps({
                "backend": "vulkan", "model": "m", "audioDurationSec": 5.0, "processingSec": 1.0,
                "text": "hello", "segments": [{"start": 0.0, "end": 1.2, "text": "hello", "words": [{"w": "hello", "start": 0.1, "end": 0.9, "conf": 0.9}]}],
            }), encoding="utf-8")
            res2 = subprocess.run(
                [PWSH, "-NoProfile", "-File", str(SCRIPTS / "compare-transcripts.ps1"), "-Reference", str(c), "-Candidate", str(d), "-ShowTimestamps"],
                cwd=REPO_ROOT, capture_output=True, text=True,
            )
            self.assertEqual(res2.returncode, 0, res2.stderr + res2.stdout)
            self.assertIn("end", res2.stdout)
            self.assertIn("0.500 ->    0.900", res2.stdout)

    def test_word_distance_handles_punctuation_only_reference(self):
        with tempfile.TemporaryDirectory(prefix="word-dist-") as td:
            root = Path(td)
            ref = root / "ref.txt"
            cand = root / "cand.txt"
            ref.write_text("... --- !!!\n", encoding="utf-8")
            cand.write_text("... ???\n", encoding="utf-8")
            res = subprocess.run(
                [PWSH, "-NoProfile", "-File", str(SCRIPTS / "word-distance.ps1"), "-Reference", str(ref), "-Candidates", str(cand)],
                cwd=REPO_ROOT, capture_output=True, text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
            self.assertIn("n/a", res.stdout)

    @unittest.skipIf(os.name == "nt", "uses a POSIX ffmpeg stand-in")
    def test_tal_manifest_cuts_cleanly_and_reports_exact_pcm_bytes(self):
        tal_mod = load_script("make-tal-references.py", "make_tal_references_cut")
        with tempfile.TemporaryDirectory(prefix="tal-cut-") as td:
            root = Path(td)
            data_path = root / "tal.json"
            tal_out = root / "tal-out"
            episodes_dir = root / "episodes"
            dest_dir = root / "cuts"
            fake_bin = root / "bin"
            episodes_dir.mkdir()
            fake_bin.mkdir()

            data_path.write_text(
                json.dumps({"ep-1": [{"speaker": "Host", "role": "host", "act": 1, "act_title": "A", "utterance_start": 0.0, "utterance_end": 150.0}]}),
                encoding="utf-8",
            )
            self.assertEqual(tal_mod.main(["--data", str(data_path), "--out", str(tal_out), "--min-seconds", "10"]), 0)
            (episodes_dir / "ep-1.mp3").write_bytes(b"fake-mp3")

            # Fake ffmpeg emits a WAV with an extra JUNK chunk so fileLength - 44 != pcmBytes.
            pcm_payload = b"\x01\x02" * 50  # 100 PCM bytes
            sample_wav = root / "sample.wav"
            write_wav_with_extra_chunk(sample_wav, pcm_payload, extra_bytes=b"X" * 80)
            fake_ffmpeg = fake_bin / "ffmpeg"
            fake_ffmpeg.write_text(
                f"#!/bin/sh\n"
                f"if [ \"$1\" = \"-version\" ]; then echo 'ffmpeg version 7.1-fake'; exit 0; fi\n"
                f"for last; do :; done\n"
                f"cp '{sample_wav}' \"$last\"\n",
                encoding="utf-8",
            )
            fake_ffmpeg.chmod(0o755)

            env = dict(os.environ)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                [
                    PWSH, "-NoProfile", "-File", str(SCRIPTS / "measure-der.ps1"),
                    "-Cut", "-ManifestPath", str(tal_out / "stretches.json"),
                    "-EpisodeDirectory", str(episodes_dir), "-Destination", str(dest_dir),
                ],
                cwd=REPO_ROOT, env=env, capture_output=True, text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
            self.assertIn('"pcmBytes": 100', res.stdout)
            self.assertNotIn(f'"pcmBytes": {sample_wav.stat().st_size - 44}', res.stdout)

    def test_measure_answers_gold_validation_and_required_facts_support(self):
        script = f"""
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Get-Prop {{
    param($Object, [string] $Name, $Default = $null)
    $property = $Object.PSObject.Properties[$Name]
    if ($null -ne $property -and $null -ne $property.Value) {{ return $property.Value }}
    return $Default
}}
. '{SCRIPTS / "measure-answer-recall.ps1"}'
$segments = 1..5

# A span starting at 0 must fail before it can index $segments[-1].
$threw = $false
try {{
    $bad = '{{"id":"bad","kind":"pointed","gold":{{"segments":[[0,2]]}}}}' | ConvertFrom-Json
    $null = Read-QuestionGold $bad
}} catch {{
    $threw = $_.Exception.Message -like '*Invalid gold span*'
}}
if (-not $threw) {{ throw 'Expected invalid gold span [0,2] to throw.' }}

$rfOnly = '{{"id":"rf","kind":"pointed","gold":{{"requiredFacts":[{{"id":"f1","alternatives":[[2,3]]}}]}}}}' | ConvertFrom-Json
$parsed = Read-QuestionGold $rfOnly
if ($parsed.Ranges.Count -ne 1 -or $parsed.Ranges[0].From -ne 2 -or $parsed.Ranges[0].To -ne 3) {{
    throw "Unexpected requiredFacts-only ranges: $($parsed.Ranges | ConvertTo-Json -Compress)"
}}
Write-Output 'OK'
"""
        res = self._run_pwsh(script)
        self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
        self.assertIn("OK", res.stdout)

    @unittest.skipIf(os.name == "nt", "uses a POSIX CLI stand-in")
    def test_measure_transcribe_spaces_missing_words_and_short_memory_csv(self):
        with tempfile.TemporaryDirectory(prefix="m-trans-") as td:
            fake_repo = Path(td)
            (fake_repo / "scripts").mkdir()
            for script in ("measure-transcribe.ps1", "measure-common.ps1"):
                shutil.copy2(SCRIPTS / script, fake_repo / "scripts" / script)
            cli_dir = fake_repo / "src" / "Parakeet.Cli" / "bin" / "Release" / "net10.0"
            cli_dir.mkdir(parents=True)
            args_log = fake_repo / "args.txt"
            fake_cli = cli_dir / "uindosill"
            fake_cli.write_text(
                f"#!/bin/sh\n"
                f"out=''\n"
                f"prev=''\n"
                f"rm -f '{args_log}'\n"
                f"for a in \"$@\"; do\n"
                f"  printf '%s\\n' \"$a\" >> '{args_log}'\n"
                f"  if [ \"$prev\" = '-o' ]; then out=\"$a\"; fi\n"
                f"  prev=\"$a\"\n"
                f"done\n"
                f"cat <<'EOF' > \"$out/clip with spaces.json\"\n"
                f"{{\"backend\":\"cpu\",\"model\":\"m\",\"quantisation\":\"q8\",\"audioDurationSec\":1.0,\"processingSec\":0.1,\"realTimeFactor\":0.1,\"decodeSec\":0.05,\"decodeRealTimeFactor\":0.05,\"text\":\"hi\",\"segments\":[{{\"start\":0.0,\"end\":1.0,\"text\":\"hi\"}}]}}\n"
                f"EOF\n",
                encoding="utf-8",
            )
            fake_cli.chmod(0o755)

            audio_dir = fake_repo / "dir with spaces"
            audio_dir.mkdir()
            audio = audio_dir / "clip with spaces.wav"
            audio.write_bytes(b"RIFF0000WAVE")
            out_dir = fake_repo / "out with spaces"
            mem_csv = fake_repo / "mem.csv"

            res = subprocess.run(
                [
                    PWSH, "-NoProfile", "-File", str(fake_repo / "scripts" / "measure-transcribe.ps1"),
                    "-Path", str(audio), "-OutputDirectory", str(out_dir),
                    "-Formats", "json", "-MemoryCsv", str(mem_csv), "-SkipBuild",
                ],
                cwd=fake_repo, capture_output=True, text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
            recorded_args = args_log.read_text(encoding="utf-8").splitlines()
            self.assertIn(str(audio), recorded_args)
            self.assertIn(str(out_dir), recorded_args)
            self.assertTrue(mem_csv.is_file())
            self.assertIn("elapsedSeconds", mem_csv.read_text(encoding="utf-8"))

    def test_measure_second_machine_cpu_fallback_does_not_spend_cold_vulkan_marker(self):
        with tempfile.TemporaryDirectory(prefix="m-second-") as td:
            fake_repo = Path(td)
            (fake_repo / "scripts").mkdir()
            shutil.copy2(SCRIPTS / "measure-second-machine.ps1", fake_repo / "scripts" / "measure-second-machine.ps1")
            (fake_repo / "scripts" / "measure-transcribe.ps1").write_text(
                "param([string]$Path,[string]$Model,[string]$Backend,[string[]]$Formats,[string]$OutputDirectory,[switch]$SkipBuild)\n"
                "New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null\n"
                "$stem = [IO.Path]::GetFileNameWithoutExtension($Path)\n"
                "'{\"backend\":\"cpu\",\"realTimeFactor\":0.5,\"processingSec\":2.0}' | Set-Content -LiteralPath (Join-Path $OutputDirectory \"$stem.json\")\n",
                encoding="utf-8",
            )
            audio = fake_repo / "sample.wav"
            audio.write_bytes(b"x")
            out_dir = fake_repo / "out"
            res = subprocess.run(
                [
                    PWSH, "-NoProfile", "-File", str(fake_repo / "scripts" / "measure-second-machine.ps1"),
                    "-Path", str(audio), "-Backends", "vulkan", "-OutputDirectory", str(out_dir), "-SkipBuild",
                ],
                cwd=fake_repo, capture_output=True, text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
            self.assertFalse((fake_repo / "runs" / ".cold-vulkan-spent").exists())
            self.assertIn("FELL BACK to cpu", res.stdout)
            block = (out_dir / "unproven-block.md").read_text(encoding="utf-8")
            self.assertNotIn("(cold, first ever run)", block)

    @unittest.skipIf(os.name == "nt", "uses POSIX dotnet and CLI stand-ins")
    def test_measure_translation_agreement_fails_when_zero_sentences_checked(self):
        with tempfile.TemporaryDirectory(prefix="m-agree-") as td:
            fake_repo = Path(td)
            (fake_repo / "scripts").mkdir()
            shutil.copy2(SCRIPTS / "measure-translation-agreement.ps1", fake_repo / "scripts" / "measure-translation-agreement.ps1")
            run_dir = fake_repo / "run"
            (run_dir / "hypotheses").mkdir(parents=True)
            variant = fake_repo / "variant"
            variant.mkdir()
            # Provide a minimal fake dotnet on PATH so dotnet build succeeds without touching real src.
            fake_bin = fake_repo / "bin"
            fake_bin.mkdir()
            fake_dotnet = fake_bin / "dotnet"
            fake_dotnet.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
            fake_dotnet.chmod(0o755)
            cli_dir = fake_repo / "src" / "Parakeet.Cli" / "bin" / "Release" / "net10.0"
            cli_dir.mkdir(parents=True)
            (cli_dir / "uindosill").write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
            (cli_dir / "uindosill").chmod(0o755)

            env = dict(os.environ)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                [
                    PWSH, "-NoProfile", "-File", str(fake_repo / "scripts" / "measure-translation-agreement.ps1"),
                    "-Run", str(run_dir), "-Variant", str(variant), "-Languages", "xx",
                ],
                cwd=fake_repo, env=env, capture_output=True, text=True,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("No hypotheses were checked", res.stderr + res.stdout)

            # The latest report is floor-only. Its old hypothesis file cannot be scored as current.
            (run_dir / "hypotheses" / "xx.jsonl").write_text('{"source": "old"}\n', encoding="utf-8")
            (run_dir / "translation-quality.json").write_text(
                '{"languages":{"xx":{"sourceCopyFloor":12.0}}}', encoding="utf-8")
            stale = subprocess.run(res.args, cwd=fake_repo, env=env, capture_output=True, text=True)
            self.assertNotEqual(stale.returncode, 0)
            self.assertIn("No hypotheses were checked", stale.stderr + stale.stdout)

    @unittest.skipIf(os.name == "nt", "uses a POSIX CLI stand-in")
    def test_measure_wer_fails_when_all_models_fail_and_labels_selected_style(self):
        with tempfile.TemporaryDirectory(prefix="m-wer-") as td:
            fake_repo = Path(td)
            (fake_repo / "scripts").mkdir()
            for script in ("measure-wer.ps1", "measure-common.ps1"):
                shutil.copy2(SCRIPTS / script, fake_repo / "scripts" / script)
            corpus = fake_repo / "corpus"
            (corpus / "media").mkdir(parents=True)
            (corpus / "nonverbatim").mkdir(parents=True)
            (corpus / "media" / "1.mp3").write_bytes(b"mp3")
            (corpus / "nonverbatim" / "1.nlp").write_text("token|speaker|ts\nhi|1|0\n", encoding="utf-8")
            (fake_repo / "scripts" / "wer-corpus.json").write_text(
                json.dumps({
                    "name": "tiny",
                    "source": {"repository": "local", "commit": "0123456789abcdef", "media": "", "nonverbatim": ""},
                    "files": [{"id": "1", "country": "US", "durationSeconds": 1.0, "media": {"bytes": 3, "sha256": ""}, "nonverbatim": {"bytes": 1, "sha256": ""}}],
                }),
                encoding="utf-8",
            )
            cli_dir = fake_repo / "src" / "Parakeet.Cli" / "bin" / "Release" / "net10.0"
            cli_dir.mkdir(parents=True)
            fake_cli = cli_dir / "uindosill"
            fake_cli.write_text("#!/bin/sh\nexit 1\n", encoding="utf-8")
            fake_cli.chmod(0o755)
            out_dir = fake_repo / "out"

            res = subprocess.run(
                [
                    PWSH, "-NoProfile", "-File", str(fake_repo / "scripts" / "measure-wer.ps1"),
                    "-CorpusRoot", str(corpus), "-Models", "m1", "-Styles", "nonverbatim",
                    "-OutputDirectory", str(out_dir), "-SkipBuild", "-SkipVerify",
                ],
                cwd=fake_repo, capture_output=True, text=True,
            )
            self.assertNotEqual(res.returncode, 0)
            summary_md = (out_dir / "summary.md").read_text(encoding="utf-8")
            self.assertIn("S / D / I (nonverbatim)", summary_md)
            self.assertNotIn("S / D / I (verbatim)", summary_md)

    def test_measure_der_harness_reports_skip_when_release_cli_is_absent(self):
        with tempfile.TemporaryDirectory(prefix="der-skip-") as td:
            fake_repo = Path(td)
            (fake_repo / "scripts").mkdir()
            for script in ("measure-der.ps1", "measure-common.ps1"):
                shutil.copy2(SCRIPTS / script, fake_repo / "scripts" / script)
            shutil.copy2(SCRIPTS / "test-measure-der.ps1", fake_repo / "scripts" / "test-measure-der.ps1")
            res = subprocess.run(
                [PWSH, "-NoProfile", "-File", str(fake_repo / "scripts" / "test-measure-der.ps1")],
                cwd=fake_repo, capture_output=True, text=True,
            )
            self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
            self.assertIn("CLI integration checks skipped", res.stdout)
            self.assertNotIn("DER harness checks passed.", res.stdout)


if __name__ == "__main__":
    unittest.main()
