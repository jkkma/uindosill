# Models

Weights live under `%LOCALAPPDATA%\Uindosill\models` on Windows, and the platform equivalent
elsewhere — resolved through `Environment.SpecialFolder.LocalApplicationData`, never hardcoded, so
folder redirection and roaming profiles keep working. `UINDOSILL_MODELS_DIR` overrides it.

## Speech recognition

Download **Cohere Transcribe 2 Q8_0** once (2.19 GiB) in **Models**. It runs locally with the
[transcribe.cpp native library](NATIVE-BINARIES.md). Version 1.0.3 and earlier use Parakeet.
Upgrading from those versions or a Cohere F16 source build requires the new download, which
starts when you request it. **Models** labels retired speech files and lets you remove them
individually. Keep them if you also run an older build.

The [model card](https://huggingface.co/CohereLabs/cohere-transcribe-2.0) lists Arabic
(`ar`), Dutch (`nl`), English (`en`), French (`fr`), German (`de`), Greek (`el`), Italian
(`it`), Japanese (`ja`), Korean (`ko`), Mandarin Chinese (`zh`), Polish (`pl`), Portuguese
(`pt`), Spanish (`es`) and Vietnamese (`vi`). The default is automatic. Select the spoken
language for short clips or when translating into English. The translator must cover that
language. Automatic mode does not return a language code.

Allow extra memory for decoder buffers and any optional models.

## Installation

**Speech detection ships inside the installer**, and it is a different thing from a download:
its model (2.2 MiB, MIT) sits in `models/` beside the executable, so that opt-in is live on a
fresh install rather than dead until somebody visits a tab. It is replaced with the application on
every update and removed with it on uninstall, which is right — it belongs to the build, not to the
user.

**Speaker labelling was the second, from 2026-08-23 until 2026-08-26**, at 452.6 MiB under the NVIDIA
Open Model License. It left the installer that day because two entries then did the job and bundling
one would have chosen for the user; the entry itself was retired on 2026-08-27. What replaced it
could not be bundled in any case: `pyannote/speaker-diarization-community-1` is a gated repository,
which needs a free Hugging Face account and an accepted user agreement. Nemotron 3 Diarization
is a public alternative. The Models tab downloads either diarisation model on request.
Speech recognition and translation models are also separate downloads.

A copy you downloaded always wins over the copy the installer carried. That is what keeps the Models
tab meaningful — the entry it installs, updates and removes is the one the application then loads —
and `scripts/package-windows.ps1` verifies each bundled file against the same SHA-256 in
`models.json` that a download is checked against, so the two copies are the same bytes either way.

**Uninstall keeps user data by default.** An interactive uninstall offers separate choices for
known downloads, app preferences and the Hugging Face token saved by Uindosill. The downloads
choice covers complete files at catalogue or pinned NVIDIA download paths that match the published
size and checksum, including the two previously shipped Parakeet weights. The CLI shares this
folder. Keep the downloads if you also use the CLI or plan to reinstall.

Sideloaded files outside those paths, unpacked runtimes, incomplete downloads and other unknown
files remain in `%LOCALAPPDATA%\Uindosill`. Silent uninstall keeps all of this data. Redirected
paths and linked files or folders remain in place. If a selected file is locked, changed or
inaccessible, cleanup reports that some data remains. A Hugging Face token stored in the
environment or by another application stays available. An unreadable settings file can only be
removed when you choose both preferences and token removal. The **Models** tab also lets you
review and remove model files individually.

A hook that removed the folder **without asking** shipped for one night in `v1.0.0-rc.3` and was
withdrawn; the one that asks arrived on 2026-08-29. `docs/GOTCHAS.md` gotcha 8 says why the
difference is the whole point, and `docs/PHASES.md` has the full account.

```bash
uindosill models list
uindosill models path
uindosill models download cohere-transcribe-2.0-q8_0
uindosill models verify   cohere-transcribe-2.0-q8_0
uindosill models remove   cohere-transcribe-2.0-q8_0
```

## Choosing the Ask model

The Models tab includes downloadable answering entries with pinned sizes and SHA-256 digests.
The catalogue recommends Gemma 4 12B QAT at UD-Q4_K_XL. Its recommendation and measured limits
are recorded in `docs/UNPROVEN.md`; it does not establish equal answer quality on every recording.

An available model selected in Settings wins. Otherwise the Ask panel chooses the installed
recommended entry, then falls back to the largest eligible `.gguf`. It searches this models folder
and its immediate subdirectories, so both catalogue downloads and files supplied by the user are
available. Drafting heads and weights assigned only to other jobs are excluded from the picker.
The answer's model line identifies the model that actually answered.

## The catalogue is data

`src/Parakeet.Core/Models/models.json` is an embedded resource, not code, so pinning a digest is a
reviewable data change rather than a code change.

The [Cohere Q8_0 GGUF](https://huggingface.co/handy-computer/cohere-transcribe-2.0-gguf/tree/c5ee570b152bafdede71a08da15a10526d889209)
is pinned to an immutable revision. The downloaded file matched the SHA-256 and byte count in
`models.json`. `ModelInstaller` checks both before moving any file into place.

**`pyannote-speaker-diarization-community-1` was the exception until 2026-08-27, and what ended it
is worth recording.** Its repository is gated, and an *unauthenticated* read serves the file listing
with real byte sizes but **masks every LFS `oid`** — so the entry shipped pinning sizes only, marked
`"verified": false`, and `ModelTests.EveryShippedEntryIsPinned` exempted it by exact id so that a
*second* unpinned entry would still fail.

Accepting the agreement turns out to lift more than the download. **With an accepted token the hub
serves the object ids like any other repository's**, so the digests did not have to rest on one
machine's download: four of the five files' SHA-256 are upstream's own `lfs.oid`, and they match the
bytes that arrived. The fifth, `config.yaml`, is 444 bytes and is stored as a plain git blob rather
than an LFS object, so it has no `oid` to compare — it was corroborated instead against the **git
blob id** the same listing publishes, `4022db43960736338378fdb6b5a85cfdae198910`, recomputed from
the installed bytes. The entry is therefore pinned on the same footing as every other one, is
marked `"verified": true`, needs no unverified opt-in, and the test's exemption is gone.

What is *not* claimed by that: the digests say these five files are the ones upstream published at
commit `3533c8cf`, not that the pipeline they describe scores anything in particular. That is a
separate question and `docs/UNPROVEN.md` holds it.

| Entry | Bytes | SHA-256 |
|---|---|---|
| `cohere-transcribe-2.0-q8_0` | 2,352,361,856 | `5541edf2…1507d9ca` |
| `opus-mt-tc-bible-big-mul-en-fp32` | nine files | per file; see `models.json` |
| `fugumt-ja-en-fp32` | nine files | per file; see `models.json` |
| `silero-vad-v5.1.2` | 2,327,524 | `2623a295…5bdd788f` |
| `pyannote-speaker-diarization-community-1` | five files, 32,821,421 | per file; see `models.json` — four from upstream LFS `oid`s, `config.yaml` from its git blob id (see above) |
| `nemotron-3-diarization-q8_0` | 108,664,384 | `8bb6dbb3…9770028` |
| `gemma-4-12b-it-qat-ud-q4-k-xl` | two files | per file; see `models.json` |
| `gemma-4-26b-a4b-it-ud-q4-k-xl` | two files | per file; see `models.json` |
| `gemma-4-e4b-it-qat-ud-q4-k-xl` | two files | per file; see `models.json` |

### Speaker labelling

**Nemotron 3 Diarization Q8_0** labels up to eight speakers with the transcribe.cpp native runtime.
Download it from Models. Choose **Use this one for speakers** to change the active model, then
enable **Label speakers** on the Transcribe tab. Use the diarisation settings to select CPU or
Vulkan. The weights are a single public GGUF
under OpenMDW 1.1, pinned at [the converter's model revision](https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf/tree/dfb4385f5adcd8a108821404b787dbf3835b4590).

```powershell
uindosill models download nemotron-3-diarization-q8_0
uindosill diarise --model nemotron-3-diarization-q8_0 --backend cpu -o cpu meeting.wav
uindosill diarise --model nemotron-3-diarization-q8_0 --backend vulkan -o vulkan meeting.wav
uindosill transcribe --speakers --speaker-model nemotron-3-diarization-q8_0 --speaker-backend vulkan -f srt,rttm meeting.wav
```

Select a GGUF directly with `diarise --model-path` or `transcribe --speaker-model-path`.
If both diarisation models are installed, name one in the CLI. Explicit CPU or Vulkan requests for
Nemotron must load on that backend. Automatic standalone Nemotron prefers Vulkan when available
and can fall back to CPU. Automatic diarisation with transcription shares its registered backend
when compatible and uses CPU on a CUDA-only lane.

#### pyannote Community-1

`pyannote-speaker-diarization-community-1` carries `"task": "diarisation"`, which is what keeps it
out of every ASR path — `transcribe` refuses it by name, it is never the recommended entry, and the
window's Load button does not offer it. That discriminator shipped in an earlier release **before**
any such entry existed, deliberately, so that no build could ever list one as a transcription model.

It is licensed under CC BY 4.0. The retired `sortformer-4spk-v2.1` and its NVIDIA Open Model License
are documented in [the licensing record](LICENSING.md).

**Its `quantisation` says `fp32` and nobody has opened its files to check.** The paragraph that stood
here belonged to the Sortformer export and went to `attic/sortformer/` with it: on that entry the
Hub's `base_model:quantized:…` tag was wrong, and this document said so on evidence — 473 of the
file's 474 MB were float32 parameters, 118.3 M of them, counted by opening the graph. **No equivalent
count exists for this entry.** It is 31.3 MiB of torch checkpoints and npz matrices, and its `fp32`
is upstream's word rather than a reading of its bytes.

**It is a gated repository and a multi-file entry**, which is the pair of properties that makes it
unlike every row above. Hugging Face masks the LFS object ids of gated repositories, so four of its
five files are pinned by size and upstream `oid` and `config.yaml` by its git blob id; a download
needs an accepted user agreement and a token. **Nothing about its accuracy has been measured here** —
see `docs/UNPROVEN.md`, which is also where the figure the retired entry carried is kept.

### The speech-detection entry is MIT, from GitHub, and pinned against the bytes it serves

`silero-vad-v5.1.2` is the fourth row above and the first that is neither from Hugging Face nor
under a licence with a notice package of its own design. It carries `"task": "voice-activity"`, the
fourth task word, which keeps it out of every ASR path the way the other two discriminators do —
and, like them, the word shipped in the same commit as the code that reads it, so no build can list
this entry as anything but what it is.

**It is 2,327,524 bytes, and it is downloaded, not embedded.** Two megabytes would fit in the
assembly; it is a catalogue entry anyway because every weight this product ships is — pinned by
digest, installed under the user's data root, removable from the Models tab, attributed through the
same `Attribution.ById` every other entry goes through. One mechanism, not one mechanism and a
special case.

**The URL pins a commit, not a tag and not `main`.**
`raw.githubusercontent.com/snakers4/silero-vad/`
`6478567951ae5c9979ad7b234185b5515f4be7a1/src/silero_vad/data/silero_vad.onnx` — the commit tag
v5.1.2 resolves to, read from the GitHub API on 2026-08-23. A tag can be moved and `main` will move;
a commit serves the same bytes or nothing.

**`"verified": true` here means something slightly different from the Hugging Face rows.** Those
were checked against an LFS listing, where the `oid` is the file's SHA-256. GitHub publishes no
digest for a file in a repository, so this pin was taken the only way it could be: the file was
fetched from that URL on 2026-08-23, hashed (`2623a295…5bdd788f`), and the entry was then installed
*through `ModelInstaller` itself* from that URL, which fetched the same bytes and accepted them
against the pin. That is a check against what the URL serves rather than against a listing — which
is what a pin is for — and it is one fetch on one day.

**`quantisation` says `fp32`, counted rather than assumed.** The graph's weights are 36 float32
tensors — 545,601 parameters — held as constants inside its subgraphs; the 309 int64 tensors beside
them are shapes. Counted by walking every subgraph with the `onnx` package on 2026-08-23.

**The licence is MIT**, `Copyright (c) 2020-present Silero Team`; the permission text ships as
`licences/silero-vad-LICENSE.txt` and `docs/LICENSING.md` has the reading. **What the model is for,
what it costs and what it has been measured on** are in `docs/PHASES.md` and `docs/UNPROVEN.md`
under 2026-08-23 and 2026-09-04; the short form is that it cuts a recording at pauses the energy
gate cannot hear under music, that it is not free — its own inference was 44% of a Vulkan pass and
9.5% of a CPU one on the ten-minute podcast, and on eleven hours of earnings calls the whole pass
took Vulkan RTF 0.0350 against 0.0201 without it — and that what it has been measured on is one
documentary, one podcast and that eleven-hour corpus, on which it scored 9.71% against `--no-vad`'s
8.53%. The material it exists for, speech under music, has never been scored against a reference. Installed, it is the default in the app and on the command line alike; `--vad energy`
asks for the gate, and a transcript's JSON names what cut it (`speechDetector`).

### Pins recorded for v3, deliberately unreachable

The old `mudler/parakeet-cpp-gguf` repository carries `tdt`, `rnnt` and `ctc` at 0.6b and 1.1b, a `tdt-0.6b-v2`, and two
families that matter for the push-to-talk dictation the founding brief deferred, now v3. Both are
pinned in the `deferred` array of `models.json`, all five quantisations each, with exact sizes and
digests read from the same listing:

| Family | What it is for | f16 size |
|---|---|---|
| `nemotron-3.5-asr-streaming-0.6b` | Streaming ASR — partial results while a key is held, which this build cannot produce because it decodes whole segments | 1,484,324,992 |
| `realtime_eou_120m-v1` | End-of-utterance detection, *not* transcription — deciding when a speaker has finished, which the energy-based segmenter here does not do | 266,517,952 |

**They are pins, not catalogue entries, and the reason is licensing rather than caution about
quality.** Every entry in `models` carries a licence and an attribution id that must resolve
against `Attributions.ById`, because the application shows that notice and CC BY is not satisfied by
attribution alone. Neither of these families is parakeet-tdt: Nemotron models commonly ship under
the NVIDIA Open Model License rather than CC BY 4.0, and `realtime_eou` has no stated provenance in
the file listing at all. Naming a licence for either would be inventing one and would put a false
notice in front of a user.

So `DeferredModelPin` records only what was read — name, exact size, SHA-256, and what a later
version would use it for. **The type has no licence or attribution property at all**, so a pin
cannot assert one by being filled in carelessly, and a test asserts that structurally rather than
by inspecting the data. `TryGet` and `Get` do not search them, an id appearing in both arrays is a
parse error, and `models list` and the Models tab never show them.

To promote one: establish the licence, register the attribution in `Attributions.ById`, move the
entry into `models`. Nothing about it is installable before that.

## An entry is one file, or several

The ASR model, the speech detector and Nemotron each use `fileName`, `url`, `sizeBytes` and
`sha256` on their catalogue entry. The model store installs each file under that name.

An entry may instead list several. Both ONNX translation entries have nine files each; the
pyannote entry has five files in three subdirectories; and each Gemma entry has two files.
The pyannote entry, added on 2026-08-27, is the reason `directory` exists beside `fileName`.
The shape shipped in
2026-08-20's earlier work with nothing using it, which is the same order the task discriminator and
the diarisation entry arrived in and for the same reason: the code that has to understand a shape
ships before the entry that has it, so no build can meet one it does not know. The real entry looks
like this, abbreviated:

```json
{
  "id": "opus-mt-tc-bible-big-mul-en-fp32", "task": "translation", "…": "…",
  "directory": "opus-mt-tc-bible-big-mul-en",
  "files": [
    { "fileName": "config.json", "url": "https://…", "sizeBytes": 1056, "sha256": "…" },
    { "fileName": "decoder_model_merged.onnx", "url": "https://…", "sizeBytes": 886620027, "sha256": "…" },
    { "fileName": "encoder_model.onnx", "url": "https://…", "sizeBytes": 545922847, "sha256": "…" },
    { "…": "and generation_config.json, source.spm, special_tokens_map.json, target.spm, tokenizer_config.json, vocab.json" }
  ]
}
```

**That entry is verified, and it is the only one attested twice.** Its nine digests were first taken
off the bytes the translation gate was scored against and re-hashed from disk — stronger evidence
than an LFS listing, which is what every other entry rests on. The files were then published on
2026-08-20, and every one of the nine LFS `oid`s Hugging Face publishes matched the scored digest,
so the pin is now confirmed by the repository as well as by the machine that built it. Those two
checks are independent, and agreeing is what `"verified": true` means here.

**Its URLs pin a commit sha rather than `main`**, the way the diariser's entry does and for the same
reason: a URL and a digest are pinned together, so a URL that can serve different bytes later would
break every already-installed copy with a digest mismatch as its only symptom.

**All nine files are on LFS, including the four under a kilobyte**, because that is what makes them
checkable. A file stored as an ordinary git blob carries a git SHA-1 and publishes no SHA-256, so
those four would have had nothing to pin against and only five of nine could have been verified — and
an entry is as verified as its least-checked member. The `.gitattributes` uploaded beside them is
what forces it.

**`directory` is required for a multi-file entry, and it is about names rather than tidiness.** The
translation route ships `config.json` and `vocab.json`; neither is a name one model can own in a
folder shared with every other entry. The parser refuses a `files` array without one, refuses a
`directory` that is not a bare name — `../..` would have `models remove` delete outside the store —
and refuses an entry that carries both shapes at once rather than guessing which the author meant.
Two entries that would occupy the same name in the store, directory or file, are also refused.

**Pins are per file, and an entry is verified only when every file is.** Eight pinned digests out of
nine is an unverified entry: a set is as checked as its least-checked member, and `models list` says
so with the count. `models verify` hashes every file and reports every one, including after the
first mismatch, because "which of the nine is wrong" is the question somebody is actually asking.

**A multi-file entry installs all or nothing.** The installer assembles it in a `<directory>.part`
staging folder beside the target and renames that into place only once every file has been fetched,
sized and hashed. Interrupt it anywhere and what is on disk is a staging folder, which `IsInstalled`
does not look at and `models list` does not report — so there is an incomplete *download*, which
resumes, and never an incomplete *model*, which an engine would try to load. Resume is per file: a
file already staged with the right digest is skipped rather than refetched, because throwing away
eight good files because the ninth was interrupted is over a gigabyte of somebody's bandwidth.

`models remove` takes the whole directory, including anything in it the manifest does not list — a
file a later revision of the entry added — because leaving it would make the next install look
partial and the reported disk usage a lie.

## Pinning an entry properly

1. Fetch the repository's file listing and read the LFS `oid` — for Hugging Face repositories that
   value *is* the SHA-256 of the file:

   ```bash
   curl -s "https://huggingface.co/api/models/handy-computer/cohere-transcribe-2.0-gguf?blobs=true" \
     | jq -r '.siblings[] | "\(.rfilename)  \(.size)  \(.lfs.oid // "no-lfs")"'
   ```

2. Copy the real file name, `size` and `oid` into the matching entry in `models.json`, and set
   `"verified": true`.

3. Confirm end to end:

   ```bash
   uindosill models download <id>     # now verified rather than trusted
   uindosill models verify   <id>     # recomputes and compares
   ```

If you cannot reach the API, the other direction works: download once with `--allow-unverified`. The
installer prints the SHA-256 of exactly what arrived, and that is what you pin. That is weaker — it
records what one machine received rather than what the repository publishes — so prefer the listing
and use this only to corroborate.

**If the two disagree, that is a finding.** A local copy whose digest differs from the published
`oid` means the file changed upstream or the download was interfered with. Do not quietly replace
one value with the other.

## Downloading

- **Resumable.** A dropped connection leaves a `.part` file and a `.part.json` recording the URL; the
  next attempt sends a `Range` header and continues. A `.part` left over from a *different* URL is
  discarded rather than spliced onto the new download.
- **Verified before it is installed.** The digest is computed over the finished `.part`, compared to
  the pinned value, and only then is the file moved into place. A half-written 670 MB blob is never
  mistaken for a model.
- **Idempotent.** An already-installed file is hashed and left alone. A file that does not match its
  pinned digest is replaced, because a corrupt or tampered model is not something to keep. For a
  multi-file entry the unit replaced is the whole directory rather than the file that failed:
  keeping the ones that happened to verify would leave a mixed set nobody has ever tested together.

## ASR precision

The catalogue uses the Q8_0 quantisation of the full 2B model. This reduces the download
from 4.04 GiB for F16 to 2.19 GiB. See [UNPROVEN.md](UNPROVEN.md) for the scope of testing.
