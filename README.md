<p align="center">
  <img src="brand/uindosill-mark.png" alt="Uindosill logo" width="112">
</p>

<h1 align="center">Uindosill</h1>

<p align="center">
  <strong>Turn recordings into transcripts you can search, translate and question.</strong><br>
  A Windows desktop app and CLI that run speech recognition and language models on your PC.
</p>

<p align="center">C# / .NET 10 &nbsp;·&nbsp; Avalonia &nbsp;·&nbsp; Native interop &nbsp;·&nbsp; Python sidecar</p>

<p align="center">
  <a href="https://github.com/jkkma/uindosill/releases/latest"><strong>Download</strong></a>
  &nbsp;·&nbsp; <a href="#build-and-try-the-pipeline">Try the pipeline</a>
  &nbsp;·&nbsp; <a href="docs/ARCHITECTURE.md">Architecture</a>
  &nbsp;·&nbsp; <a href="#documentation">Documentation</a>
</p>

<p align="center">
  <a href="https://github.com/jkkma/uindosill/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/jkkma/uindosill/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/jkkma/uindosill/releases/latest"><img alt="Latest stable release" src="https://img.shields.io/github/v/release/jkkma/uindosill?color=665C91"></a>
</p>

## From a recording to something useful

Drop in audio or video, or paste a link. Follow the transcript alongside playback, export subtitles,
or ask a question and jump back to the passage behind the answer.

| Capability | What you get |
|---|---|
| **Transcription** | [Cohere Transcribe 2](https://huggingface.co/CohereLabs/cohere-transcribe-2.0) runs locally through [transcribe.cpp](https://github.com/handy-computer/transcribe.cpp). One model supports 14 languages, automatic language detection and word timestamps. |
| **Playback and search** | Clickable transcript cues, the current line highlighted during playback, a find box, and video through libmpv. Links queue the audio for transcription and stream the picture on the Ask tab. |
| **Speaker labels and translation** | Optional Nemotron or pyannote speaker labels and Marian / FuguMT English translations, displayed beside the original transcript with its timing preserved. |
| **Questions with citations** | A local llama-server answers questions and summarises the recording. Citations resolve transcript segment IDs to times in application code; unresolved references stay visibly unresolved. |
| **A separate tidied copy** | Optional removal of fillers and false starts. A checked edit contract rejects unsupported rewrites and excessive deletions, while preserving the original transcript. |
| **Useful exports** | Plain text, Markdown, SRT, VTT, word-timed VTT, timestamped JSON and speaker-turn RTTM. Translations and incomplete alignments use segment timing. |

Generated answers can omit topics or misstate details. Citations make an answer easier to check;
they do not establish that it is correct. Model quality and its measured limits are recorded in
[UNPROVEN.md](docs/UNPROVEN.md).

### Find text in a transcript

Open a transcript in **Ask**. Press **Ctrl+F** to focus the search box and select its current query.
**F3** and **Shift+F3** go to the next and previous match. **Enter** and **Shift+Enter** do the same
in the search box and keep focus there. Use the clear button or press **Escape** while the search box
has focus to clear the query.

Each matching line counts once. Moving through matches scrolls to and highlights the current line
while the recording plays on or stays paused. Activate a match to jump to its timestamp.

Desktop and command-line search match literal text regardless of case. Extra whitespace at the
ends of the query is trimmed, runs of whitespace match a single space, and straight and curly
apostrophes match alike. Accents stay significant, with equivalent Unicode forms treated alike.

## Try Uindosill

**Upgrading from v1.0.3 or earlier?** Uindosill v1.1.0 replaces Parakeet with Cohere Transcribe 2.
Before transcribing, open **Models** and download **Cohere Transcribe 2 Q8_0** (2.19 GiB).
The download starts when you request it. The **Models** tab labels retired speech files and lets
you remove them individually after upgrading.

**Windows x64. Choose the standard installer unless you specifically want NVIDIA CUDA.**

| Download | Choose it for |
|---|---|
| [**Standard installer**](https://github.com/jkkma/uindosill/releases/latest/download/UindosillDesktop-win-Setup.exe) | Desktop app, CPU and Vulkan backends, and bundled Python. Vulkan supports AMD, Intel and NVIDIA GPUs. |
| [**CUDA installer**](https://github.com/jkkma/uindosill/releases/latest/download/UindosillDesktop-win-cuda-Setup.exe) | The same app with NVIDIA's CUDA runtime added. |
| [**Command-line ZIP**](https://github.com/jkkma/uindosill/releases/latest/download/uindosill-cli-win-x64.zip) | Batch transcription, subtitle exports, diagnostics and measurement commands. Unzip and add it to your PATH. |

1. Install the app. **The installers are unsigned.** Windows will show an unknown-publisher warning.
2. Open **Models** and download **Cohere Transcribe 2 Q8_0**. For speaker labels, download Nemotron
   3 Diarization Q8_0 or pyannote. Choose **Use this one for speakers** to change the active model,
   then enable **Label speakers** on **Transcribe**. Nemotron is a public download. Pyannote
   requires a Hugging Face account, an accepted user agreement and a token.
3. Add a recording, choose the outputs you need, and start transcription.

Uindosill asks before closing, clearing the queue, replacing a transcript with a new run, or
restarting for an update when you have unexported results or speaker name changes.
Choose **Go to Export** to keep the app open and select the first affected recording. Export each
recording with a format that includes transcript text, such as TXT, SRT or JSON. Choose a format
that works for each available version, including translations and tidied copies. RTTM contains
speaker turns only. If you change speaker names after exporting, export again to save the new names.

Speech detection is included. Recognition, translation, speaker-labelling and Gemma weights are
separate downloads. Local inference needs no cloud AI service; model downloads, pasted links and
updates use the network. The startup update check can be disabled in **Updates**.

Downloaded models live in `%LOCALAPPDATA%\Uindosill`, outside the application folder, and survive
updates and reinstalls. Interactive uninstall offers separate choices for verified downloads,
preferences and the saved Hugging Face token. Keep downloads if you also use the CLI. Silent
uninstall keeps user data. Stable installations retain their standard or CUDA update channel.

**Moving from v1.0.2 or earlier (Velopack).** Open the latest GitHub release to get the installer
for your existing standard or CUDA flavour. Close Uindosill, then uninstall the old copy from
Windows Settings. Choose **No** if asked to delete downloaded models. Run the new installer.
v1.0.3 already uses Inno Setup and can update in the app. Future updates use the full installer
for the same flavour.

The [release guide](https://github.com/jkkma/uindosill/releases/latest) covers optional CUDA for
pyannote and the CLI's Python setup for pyannote and translation.

## Engineering worth exploring

The application integrates upstream models; the engineering here is the pipeline around them,
the boundaries between runtimes, and the checks that keep plausible output from hiding a failure.

| Design decision | Where it shows up |
|---|---|
| **Keep the domain independent** | [`Parakeet.Core`](src/Parakeet.Core) owns contracts and pure logic. MSBuild rejects both NuGet and project dependencies in Core; CI deliberately injects a dependency to verify the guard. |
| **Make long recordings testable** | [`StreamingSegmenter`](src/Parakeet.Core/Segmentation/StreamingSegmenter.cs) cuts on pauses and bounds segment length. The fake engine uses the real pipeline, so parsing, segmentation, cancellation and formatting can be exercised without weights. |
| **Treat process boundaries as contracts** | [`Parakeet.Engine.Python`](src/Parakeet.Engine.Python) owns interpreter resolution, JSON-lines IPC and child lifetime. An independent [`FakeSidecar`](tools/FakeSidecar) exercises malformed replies, process death and cancellation. Translation policy stays in C#. |
| **Resolve evidence in code** | [`CitationValidator`](src/Parakeet.Core/Answers/CitationValidator.cs) resolves references against the transcript. [`TidyContract`](src/Parakeet.Core/Tidying/TidyContract.cs) checks edits against spoken words and bounds deletions. |
| **Verify what gets shipped** | The release process checks pinned downloads, installer payloads, generated third-party notices and release asset hashes. The [workflow](.github/workflows/release.yml) builds the packages and produces their verification report. |

### Architecture and stack

The runtime flow below uses engine adapters that implement Core's contracts. Core itself has no
dependency on any adapter.

```mermaid
flowchart LR
    Hosts["Avalonia desktop · CLI"] --> Pipeline["C# pipeline and contracts<br/>Parakeet.Core"]
    Pipeline --> ASR["Cohere Transcribe 2<br/>CPU · Vulkan · CUDA"]
    Pipeline --> Diarisation["Nemotron 3 Diarization<br/>transcribe.cpp · CPU · Vulkan"]
    Pipeline --> VAD["Silero VAD<br/>ONNX Runtime · CPU"]
    Pipeline --> Python["Python sidecar<br/>pyannote · Marian · FuguMT"]
    Pipeline --> LLM["llama-server<br/>answers · transcript tidy"]
```

**C# / .NET 10** · **Avalonia + CommunityToolkit.Mvvm** · **P/Invoke** · **Python / PyTorch / ONNX Runtime** · **Inno Setup**

Audio decoding uses a managed WAVE/RF64 reader and Windows Media Foundation. On Windows, builds
with the bundled FFmpeg also read Ogg recordings with Opus audio (`.ogg`, `.oga`, `.opus`). The
self-contained Windows app and CLI cross-build from Linux, and native speech recognition ships
for Windows x64.
The [architecture notes](docs/ARCHITECTURE.md) explain the contracts and tradeoffs, and
[engine selection](docs/ENGINE-CHOICE.md) describes how local recognition works.

## Validation and release evidence

> Every claim is either measured or explicitly marked unproven.

| Evidence | What it establishes |
|---|---|
| [**Linux CI**](https://github.com/jkkma/uindosill/actions/workflows/ci.yml) | Builds the current source in Release mode, checks that every test project reported results, and summarizes the TRX results for each run. |
| [**Linux CI for v1.0.0**](https://github.com/jkkma/uindosill/actions/runs/39290354876) | Core isolation, build/tests, Python launch/provider checks, and Windows cross-publishing at the released source commit. |
| [**Windows bundle checks for v1.0.0**](https://github.com/jkkma/uindosill/actions/runs/39290973886) | Actual CPU and CUDA-overlay package imports, pyannote Pipeline import, CPU tensor arithmetic, and libmpv DLL/API/create/init checks. These do not exercise GPU inference or video playback. |
| [**Release verification for v1.0.0**](https://github.com/jkkma/uindosill/releases/download/v1.0.0/release-verification.json) | Application asset sizes and hashes, updater feeds, and the exact source commit. Uploaded assets were checked against their local evidence before publication. |
| [**Linux CI for v1.1.1**](https://github.com/jkkma/uindosill/actions/runs/52878845249) | Build and automated checks passed for the released source commit. |
| [**Windows release for v1.1.1**](https://github.com/jkkma/uindosill/actions/runs/52880057198) | Current stable release. The [verification report](https://github.com/jkkma/uindosill/releases/download/v1.1.1/release-verification.json) records the asset hashes and source commit. On a hosted runner, both installers upgraded v1.0.3 to v1.1.1 with user data preserved, then uninstalled. This did not exercise an update from v1.1.0, GPU inference or video playback. |
| [**Linux CI for v1.0.3**](https://github.com/jkkma/uindosill/actions/runs/48663714791) | Build and automated checks passed for the released source commit. |
| [**Windows release for v1.0.3**](https://github.com/jkkma/uindosill/actions/runs/48663714786) | Historical release. The [verification report](https://github.com/jkkma/uindosill/releases/download/v1.0.3/release-verification.json) records the asset hashes and source commit. See the [release record](docs/PHASES.md) and [installer/update observations](docs/UNPROVEN.md). |
| [**Windows release checks for v1.0.2**](https://github.com/jkkma/uindosill/actions/runs/40127380724) | Historical release. It ran package imports and [asset and feed verification](https://github.com/jkkma/uindosill/releases/download/v1.0.2/release-verification.json). Both installers were installed, checked against their packages, run through setup callbacks and uninstalled on a hosted runner, with user data preserved. This did not exercise GPU inference, playback or an update between versions. |

Automated pipeline tests do not measure transcription or translation accuracy. The separate
[measurement record](docs/UNPROVEN.md) names the hardware, backend, corpus and caveats for each
speed or quality result. Speaker labelling has been scored on one meeting; translation still has
an unmet language criterion and no human adequacy rating. [PHASES.md](docs/PHASES.md) records
these open gates and the deferred dictation work.

## Build and try the pipeline

Use a compatible **.NET 10 SDK**; [`global.json`](global.json) allows roll-forward within .NET 10.
Building and running the automated suite works on Linux without weights or a display.

```bash
dotnet build Uindosill.slnx -c Release
dotnet test Uindosill.slnx -c Release

# Use your own PCM WAVE file. Parsing, segmentation and subtitle output are real;
# --fake supplies canned recognition results without loading a model.
dotnet run --project src/Parakeet.Cli -c Release -- transcribe --fake -f srt,json recording.wav
dotnet run --project src/Parakeet.Cli -c Release -- find recording.json --query "quick brown fox"
```

To run the real recogniser on Windows, stage the [native libraries](docs/NATIVE-BINARIES.md)
before building, then install the [Cohere weights](docs/MODELS.md).

```powershell
pwsh scripts/vendor-natives.ps1
dotnet build Uindosill.slnx -c Release
dotnet run --project src/Parakeet.Cli -c Release -- models download cohere-transcribe-2.0-q8_0
dotnet run --project src/Parakeet.Cli -c Release -- transcribe --backend cpu recording.wav
```

A Linux x64 build can transcribe WAV files with a matching native directory.
Only the model download requires a network connection. No API key is needed for ASR.

For a container with no toolchain, [`scripts/cloud-setup.sh`](scripts/cloud-setup.sh) provisions
SDK 10.0.400 and PowerShell 7.6.4. See the [CI workflow](.github/workflows/ci.yml) for automated
checks. Run `pwsh scripts/lab.ps1` to list the available vendoring and measurement tasks.

To build the Windows installers, use PowerShell 7 on Windows x64 with Python 3.12 on PATH.
Stage the pinned compiler once, then run the same packaging script used by the release workflow.

```powershell
$compiler = ./scripts/stage-inno-setup.ps1
./scripts/package-windows.ps1 -Version 1.2.3 -InnoSetupCompiler $compiler
```

The installers are written to `packaging/releases/`. To build just the standard flavour, pass
`-Channels win`.

<details>
<summary><strong>CLI recipes and runtime setup</strong></summary>

The following commands assume the CLI built from this source is on your PATH. `doctor` probes the native
speech-recognition backends in child processes, lists installed models and reports supported
audio extensions. It does not probe the Python engines; those report availability at load.

```powershell
uindosill doctor
uindosill models download cohere-transcribe-2.0-q8_0
uindosill transcribe -f srt,txt *.mp4
uindosill bench recording.wav

# Search an existing Uindosill JSON export offline.
uindosill find meeting.json --query 'budget review'
uindosill find meeting.json --query 'budget review' --json

# Nemotron speaker labels from a separate GGUF download.
uindosill models download nemotron-3-diarization-q8_0
uindosill diarise --model nemotron-3-diarization-q8_0 --backend vulkan meeting.wav
uindosill transcribe --speakers --speaker-model nemotron-3-diarization-q8_0 --speaker-backend cpu -f srt,rttm meeting.wav

# pyannote speaker labels require an authorised Hugging Face token.
uindosill models download pyannote-speaker-diarization-community-1
uindosill transcribe --speakers --speaker-model pyannote-speaker-diarization-community-1 -f srt,rttm meeting.wav

# Translation models are separate downloads; see the model catalogue.
uindosill transcribe --language de --translate --translate-backend webgpu call.mp4
uindosill translate --backend cpu segments.txt
```

`find` prints each matching segment once in transcript order, with its start timestamp, speaker
label when available, and original text. `--json` returns a `matches` array with each segment's
zero-based source index and start and end times in seconds. An absent speaker is `null` in JSON.
A search with no matches succeeds and returns an empty array in JSON mode. A missing file,
malformed transcript or missing or blank query produces a nonzero exit code.

The installers include Python. CLI users who need pyannote speaker labels or translation should also
download [`uindosill-python-win-x64.zip`](https://github.com/jkkma/uindosill/releases/latest/download/uindosill-python-win-x64.zip)
and unpack it into `%LOCALAPPDATA%\Uindosill`, with `python/` directly inside that directory.
A source build includes no interpreter by default.

The translator accepts `auto`, `cpu`, `cuda` or `webgpu`. The sidecar resolves availability.
For transcription with speaker labels, `--speaker-backend` chooses the labeller's compute device.
Nemotron runs on CPU or Vulkan and distinguishes up to eight speakers per pass. On long recordings
where a few voices dominate and all eight slots fill, Uindosill can reread the file and recheck
the remaining voices with the same model. These extra passes can separate more speakers, but
voices can still be split or merged. Review the warning in JSON or Markdown. Set the speaker
count to eight or fewer to disable these extra passes (`--speaker-count 8` on the CLI).
For an uncapped clustering model, choose pyannote Community-1. Use CPU for Nemotron when
transcribing on CUDA. Standalone `diarise` and `translate` use `--backend` for their single engine.
Run `uindosill --help` for the command list or append `--help` to a command for its options.

Speech detection defaults to Silero wherever its model is installed. `--vad energy` selects the
loudness gate. Try `--no-vad` if short phrases disappear around pauses. It uses fixed windows
with quiet-frame cuts. Japanese subtitle layout
follows kinsoku rules with a configurable line length. Choose **Spoken language** or pass
`--language` to guide recognition on short clips. Automatic detection returns no language label,
so select a supported source language for translation. If aligned words cannot reproduce the
transcript, subtitles preserve the full text with segment timing.

</details>

## Documentation

| Start here | Go deeper |
|---|---|
| [Architecture](docs/ARCHITECTURE.md) — boundaries, contracts and pipeline | [Engine choice](docs/ENGINE-CHOICE.md) · [Native binaries](docs/NATIVE-BINARIES.md) |
| [Measurements and open questions](docs/UNPROVEN.md) — evidence with its limits | [Failure catalogue](docs/GOTCHAS.md) · [Phase history](docs/PHASES.md) |
| [Models](docs/MODELS.md) — coverage, downloads, pins and verification | [Ask the transcript](docs/V2-ASK-THE-TRANSCRIPT.md) · [Future dictation](docs/V3-DICTATION.md) |
| [Licensing](docs/LICENSING.md) — distribution and model obligations | [Third-party notices](NOTICE.md) |

## Licence

The repository's source and Uindosill CLI executable are **MIT**. Both desktop installers include
GPL libmpv and are distributed as **GPLv2-or-later** combinations. The Windows CLI ZIP includes the
**LGPL-3.0-or-later** FFmpeg command-line tool. Model weights have their own licences. See
[LICENSE](LICENSE), [NOTICE.md](NOTICE.md) and the [licensing notes](docs/LICENSING.md).
The release's source-provenance packet is explicitly partial: complete exact dependency-source
reconstruction remains [unproven](docs/UNPROVEN.md#the-corresponding-source-inventory-is-still-incomplete).
