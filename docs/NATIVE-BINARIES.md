# Native binaries

## Cohere Transcribe 2 and Nemotron 3 Diarization

The app and CLI load [transcribe.cpp v0.6.0](https://github.com/handy-computer/transcribe.cpp/releases/tag/v0.6.0)
through its C interface. The ASR and diarisation models are separate [downloads](MODELS.md).
Nemotron uses the release's standalone DIARIZE interface on CPU or Vulkan, with the same
runtime and modules as Cohere. The process registers CPU and at most one of the packaged GPU
backends. CPU for one stage can share a process with Vulkan for the other. To combine CUDA ASR
with Nemotron, use CPU for speaker labelling.
The Windows binaries import the x64 Microsoft Visual C++ runtime (including `MSVCP140.dll`
and `VCRUNTIME140_1.dll`). Install the [x64 redistributable](https://aka.ms/vs/17/release/vc_redist.x64.exe)
if it is missing. Run these commands in PowerShell 7.4 or later from the repository root.

```powershell
./scripts/vendor-natives.ps1                             # CPU and Vulkan
./scripts/vendor-natives.ps1 -Backends cpu,vulkan,cuda   # include NVIDIA support
dotnet build Uindosill.slnx -c Release
dotnet run --project src/Parakeet.Cli -c Release -- doctor
```

The script downloads to `native/archives` or reuses archives already there. It checks
the size and SHA-256 before unpacking, then checks the native version and header hash
(`bbf5386cbd965136`). The CUDA build uses [NVIDIA's CUDA 12 redistributables](https://developer.download.nvidia.com/compute/cuda/redist/).
The archives and extracted binaries stay out of git.

| Archive | Bytes | SHA-256 |
| --- | ---: | --- |
| `transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz` | 18044508 | `d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f` |
| `transcribe-native-0.6.0-windows-x86_64-cuda.tar.gz` | 260549781 | `6478edc9fba3c0be3b7c8b53a657624175b61a10acbc3680ec4507f70f855246` |
| `cuda_cudart-windows-x86_64-12.9.79-archive.zip` | 3521238 | `179e9c43b0735ffe67207b3da556eb5a0c50f3047961882b7657d3b822d34ef8` |
| `libcublas-windows-x86_64-12.9.1.4-archive.zip` | 549755186 | `d534d98b0b453a98914dbf3adf47d7e84b55037abf02f87466439e1dcef581ed` |

- `native/win-x64/asr/` contains `transcribe.dll`, ggml, CPU variants and the Vulkan plugin.
- `native/win-x64/asr-cuda/` contains the CUDA build with its own CPU module, CUDA plugin,
  cuBLAS and CUDA runtime. The NVIDIA driver must be installed separately.
- Each folder includes the upstream licence and the notices for its dependencies. Keep
  them with the DLLs. See [NOTICE.md](../NOTICE.md) for redistribution terms.
- When upgrading a checkout, rebuild after vendoring. Retired ASR folders named `cpu`,
  `vulkan` and `cuda` directly under `native/win-x64` are no longer used.

The loader registers the requested GPU and CPU in the same process and records the backend
actually used by the model. Run `doctor` to probe devices independently. For a local build
on another platform, point `UINDOSILL_TRANSCRIBE_NATIVE_DIR` or `--native-dir` at the flat
directory containing the matching v0.6.0 shared library and ggml modules. Linux x86-64
CPU inference was tested with `transcribe-native-0.6.0-linux-x86_64-cpu-vulkan.tar.gz`
(SHA-256 `6c5825c73f98f7413c66450fabb31e9c3213434f9491356aa78e09ea8964da6d`).
Windows and GPU inference still require device testing.

## libmpv — the video player, and the licence that comes with it

The Ask tab plays video through **libmpv**, the client library of the mpv media player, vendored the
same way transcribe.cpp is: pinned to a release, verified by digest, unpacked by a script. What is
different is that this one changes the licence of everything that ships with it, so read the second
half of this section before adding it to a build.

```
native/
  win-x64/
    mpv/   libmpv-2.dll  vulkan-1.dll  GPL-2.0.txt  mpv-Copyright.txt  mpv-WRITTEN-OFFER.txt
           VulkanRT-License.txt  Apache-License-2.0.txt
```

```bash
pwsh scripts/vendor-mpv.ps1
pwsh -NoProfile -File scripts/check-mpv.ps1  # Windows: actual DLL load/API/create/init
```

**The pin, as of 2026-10-19.** shinchiro/mpv-winbuild-cmake publishes dated releases and names the
mpv commit in the asset:

| | |
|---|---|
| Release | `20261019` |
| Asset | `mpv-dev-x86_64-20261019-git-6a262d11f6.7z` |
| Bytes | 31,618,325 |
| SHA-256 | `ca8604754170db6f1b23139d8449782b1ae294a883211131954d30085985f77b` |
| `libmpv-2.dll` bytes | 121,097,728 |
| `libmpv-2.dll` SHA-256 | `b57cd73984a458e6f1b2e5021d57825487b9e69ea78c9a4111dc7a90279d9764` |
| mpv client API in the shipped header | 2.6 |

`vendor-mpv.ps1` fails if either digest above stops appearing in this file, the same guard
`vendor-natives.ps1` carries and for the same reason.

**The Vulkan loader is a required companion.** The PE import table names `vulkan-1.dll`, which
is not a Windows component. An SDK or graphics driver can hide its absence on a developer's
machine, so the vendor script also extracts the x64 loader and notice from LunarG's official
[components archive](https://vulkan.lunarg.com/sdk/home/), without installing it. The release
probe uses the product's absolute-path `NativeLibrary.TryLoad`, requires the loaded Vulkan
module to come from this shipped directory, checks every product import, and creates and
initializes a player with the base product options. It exercises no recording, rendering or GPU.

| Vulkan runtime input | Measured pin |
|---|---|
| Version / archive | `1.4.363.0` / `VulkanRT-X64-1.4.363.0-Components.zip` |
| Archive bytes | 18,211,191 |
| Archive SHA-256 | `a25a927aa8b9f0371048f1861cf88ac3b9bc9b1fb332c42d897c8ab32695769a` |
| x64 `vulkan-1.dll` bytes | 1,729,464 |
| x64 `vulkan-1.dll` SHA-256 | `e1fcfc9489beefa6a6d9d11d6c7517f6a2b7f16e0d3fb8f4103bee0210f314a3` |
| `VulkanRT-License.txt` bytes / SHA-256 | 4,008 / `404deb98dabf3e54bf9070d59676b31d69a3da2f9f6e56bdf09ad315c04c718c` |

The runtime's MIT/Apache notices and full Apache-2.0 text travel beside the DLLs. The package
read-back requires both DLLs and all notices in both channels.

**Why this build and not another.** It is the same upstream and plain x86-64 architecture as
before; the deleted `20260814` daily release returned 404 during the stable-release build. The
`-v3` variant in the same release targets the x86-64-v3 microarchitecture (AVX2 and friends); **this project takes the plain
one**, for the reason the instruction-set section below gives: a v3 baseline can execute AVX2 from a
static initialiser and kill the process at load on an older CPU, uncatchably, presenting as "the app
won't launch".

**The `.7z` needs 7z on PATH**, which the parakeet `.zip` archives did not. That is upstream's
choice of container, not a preference here.

**Only `libmpv-2.dll` is unpacked from the mpv archive.** The archive also carries `include/mpv/*.h` and an import
library; the headers were read to write `Services/Mpv/MpvNative.cs` and the build has no use for
either. The interop is hand-written against them rather than taken from a binding package, for the
reason `Parakeet.Engine.ParakeetCpp` gives: a package's idea of the ABI has to be reconciled with
the binary actually pinned.

**How it is found.** `Services/Mpv/MpvNativeLibrary` searches `UINDOSILL_MPV_NATIVE_DIR` if set,
then `<app>/native/win-x64/mpv`, then `<app>/native/mpv`, then `<app>`; the file names tried are
`libmpv-2.dll` and `mpv-2.dll`. Both are ABI major 2, so accepting either costs nothing. Paths are
rooted before use, for the reason the parakeet loader roots its own.

**Video is a property of the build, not a setting.** `MediaPlayers.ForThisBuild()` asks whether the
library is on disk: present, and the Ask tab plays picture and sound through mpv; absent, and it
plays sound through Media Foundation and WASAPI and says on the tab that a video's picture is not
being drawn. There is no switch, nothing downloads it, and a missing library is never an exception
out of a `DllImport`.

### It makes the whole distribution GPLv2+

**This is the part that is not like the other natives.** transcribe.cpp is MIT; ONNX Runtime is MIT;
libmpv is **GPL version 2 or later**, and this build links FFmpeg-GPL and other GPL libraries.
Distributing it inside an application makes the combined work a GPL distribution.

**The decision to accept that was taken on 2026-08-23 and it changed the project's licence.**
Uindosill's own source stays MIT — that is its own file's terms and nothing here revokes them — but
**a build that vendors libmpv is distributed under GPLv2+**, and the repository's `LICENSE`,
`NOTICE.md` and `docs/LICENSING.md` say so. `docs/PHASES.md` § *Decided 2026-08-23* records why that
was preferred to the alternatives.

**What the script enforces, because a licence breach fails silently.** The GPL notices and full
Apache text are copied from `licences/`, and the Vulkan notice from its pinned archive, into
`native/win-x64/mpv/` beside the DLLs. The run fails if any is missing:

- `GPL-2.0.txt` — the licence text itself. GPLv2 §1 requires it to travel with the binary.
- `mpv-Copyright.txt` — mpv's own licensing summary, at the pinned commit.
- `mpv-WRITTEN-OFFER.txt` — the known source revisions and build recipe, plus the three-year
  written offer GPLv2 §3(b) describes.
- `VulkanRT-License.txt` and `Apache-License-2.0.txt` — the loader's own notices and full Apache text.

The mpv archive contains **no licence text at all**, which is why its GPL notices come from this
repository. The runtime components ZIP supplies its own notice. `build/NativeAssets.targets` was widened to copy
`native/**/*.txt` so they reach the build output the way the parakeet `LICENSE` does.

**An LGPL libmpv would avoid all of this and does not exist as a prebuilt.** mpv can be built with
`-Dgpl=false` against an LGPL FFmpeg, which produces an LGPL libmpv that could be shipped beside MIT
code. No such Windows binary is published — checked 2026-08-23 across shinchiro's releases and the
SourceForge mpv-player-windows builds, neither of which offers one — so taking that route means
building and maintaining a toolchain rather than pinning a file. That was weighed and declined; see
the PHASES entry. If one ever appears, this is the section to change.

## yt-dlp, Deno and ffmpeg — taking a link, and putting a transcript back in a file

Paste a link and the application downloads its audio track, transcribes it like any other file, and
— on the Ask tab — streams the picture back from the same link rather than keeping a copy of it.
Hand it a finished transcript and it can put that back inside the recording as a subtitle track.
Three binaries do those two jobs, vendored the same way the others are.

```
native/
  win-x64/
    tools/   yt-dlp.exe  deno.exe  yt-dlp-LICENSE.txt  deno-LICENSE.txt
    ffmpeg/  ffmpeg.exe  ffmpeg-LICENSE.txt
```

**ffmpeg is in a directory of its own, and that is load-bearing rather than tidy.** yt-dlp looks for
ffmpeg beside its own executable before it looks at `PATH`. Measured 2026-08-23: the same yt-dlp
binary reports `exe versions: none` alone in a directory and `exe versions: ffmpeg n9.0.1` with
ffmpeg next to it, on an identical `PATH`. So dropping the muxer into `tools/` silently changes what
a download produces — and retires the check below that says both of this application's readers open
what yt-dlp writes today. Nothing here needs yt-dlp to have a muxer: the one thing that does is
`FfmpegSubtitleMuxer`, which runs it by absolute path. `BundledTools` therefore searches two
different directory lists, `UINDOSILL_FFMPEG_DIR` overrides the muxer's independently of
`UINDOSILL_TOOLS_DIR`, and `BundledToolsTests.TheMuxerIsNotVendoredBesideYtDlp` fails if the two
ever end up together.

**yt-dlp is given the muxer anyway — by name, on the command line.** Keeping the binaries apart is
not about withholding it; it is about the difference between a wiring decision and an accident of
file placement. `MediaUrlFetcher` passes `--ffmpeg-location <absolute path>`, so a download that has
a muxer says so, and one that does not is a build that vendored no ffmpeg rather than a build whose
files moved. mpv spawns its own yt-dlp for streaming and is not given one, which costs nothing: no
file is written on that path.

```bash
pwsh scripts/vendor-tools.ps1     # about 207 MB down, about 230 MB on disk
```

**The three are independent.** A drop with ffmpeg and no yt-dlp adds transcripts to files and cannot
open links; the reverse does the opposite. `BundledTools` asks about each separately rather than
through one "the tools are present" flag, so a half-drop disables the half it affects and says so.

**The pins, as of 2026-08-23; ffmpeg re-pinned 2026-09-06.**

| | yt-dlp | Deno | ffmpeg |
|---|---|---|---|
| Release | `2026.08.19` | `v2.9.5` | `autobuild-2026-08-31-13-27` |
| Asset | `yt-dlp.exe` | `deno-x86_64-pc-windows-msvc.zip` | `ffmpeg-n9.0.1-11-ge47273f4d9-win64-lgpl-9.0.zip` |
| Download bytes | 17,840,399 | 42,691,248 | 147,007,942 |
| Download SHA-256 | `66674953fe251b89f4d08c5f0e35e0728679bd67ab3d7d05c0562af101dd3e7a` | `171efab55ac6b9881fd53ee4c20f8bf3bb1340ffc618483746909014db12216a` | `2484854ad6988d34560f4e6ea7a6ecb9dde0af7c229d2591815d056b04ec4f56` |
| Installed bytes | 17,840,399 | 97,408,288 | 114,400,768 |
| Installed SHA-256 | (the same file) | `98f8c2a2d470e4ccb04c935c86ff8050817d877762aec5eaeeb9e409ccb3b9fd` | `63a0b3c76a245bc0d986853612d9ec43a2a2d1f1c7a3fa40ee459c248075b3a6` |
| Licence | Unlicense (public domain) | MIT | **LGPL-3.0** |

**The ffmpeg pin is a month-end tag because a daily one expires.** BtbN keeps about a fortnight of
daily autobuilds and retains only the last of each month; `autobuild-2025-12-31` onwards are all
still published. The first pin here was the daily `autobuild-2026-08-22-12-58`, which was gone by
2026-09-06 — `v1.0.0-rc.11` packed against it on 2026-08-31 and `v1.0.0-rc.12` failed on a 404 in
the middle of vendoring, six days later. The installed binary that daily carried was
`8a5ce69fbb74b4c9e0e24c214e3def0e1847a05051a8e1c6d10b1d4a35bd6a65`, which is what every release up
to and including rc.11 shipped; the month-end build above is the same `n9.0.1` release branch five
commits further on, and **exactly the same size** — 114,400,768 bytes either way, so a check that
compared lengths would have reported no change at all.

**ffmpeg is the LGPL build and not the GPL one beside it, and that is a licence decision rather than
a preference.** Putting a transcript inside a recording copies every stream and encodes nothing, so
none of it needs a GPL-only encoder: the three subtitle codecs involved — `mov_text`, `subrip` and
`webvtt` — and the two muxers — `mp4` and `matroska` — are all core FFmpeg. BtbN's GPL build ships
**GPLv3**, which this project has no reason to take on; the LGPL build is **LGPLv3**, 30 MB smaller,
and was driven over all eight input-and-format routes before it was kept. It is a separate program
this application spawns, not a library it links, so it travels as an aggregate under its own licence.

**The version is the one the rules were measured against.** Every container decision in
`Parakeet.Core.Muxing.SubtitleMux` — and there are several that a specification would get wrong — was
measured against FFmpeg 9.0.1, and `n9.0.1-11` is that release branch rather than a master snapshot.
Bumping this pin means re-running those measurements, not just the digests.

**On 2026-09-06 the pin moved to `n9.0.1-11`** — five commits along the same release branch, taken
because the daily that carried `-6` had been deleted upstream and no release could be packed until
the pin moved. Same branch is not the same binary, and this document's own rule above is that the
digests are the cheap half, so **the routes were re-driven against the new binary the same day and
every one of them behaves as the rules claim**: nine input-and-format combinations planned by
`SubtitleMux` itself, all exiting 0, word timing preserved on exactly the three routes that promise
it — 23,283 inline timestamps of 23,283 — and cue counts intact through both `mov_text` and `copy`.
`docs/UNPROVEN.md` § *The muxer's routes have not been re-driven on the ffmpeg the pin now names*
has the table, and the two readback mistakes worth avoiding if it is ever done again.

**Its zip is nested where Deno's is flat**: `ffmpeg-<version>/bin/ffmpeg.exe` rather than a file at
the root, which is why the pin carries `Nested` and the extraction recurses. Without that, `7z e`
matches nothing, reports success, and the run fails at the read-back with the file simply absent.

Both digests were compared against upstream's own published sums when the pins were taken:
yt-dlp's `SHA2-256SUMS` and Deno's `.sha256sum` beside each asset. The script checks against the
pins here rather than against those files, because a digest fetched from the same place as the
binary proves only that the two agree.

**Deno is not an optional extra.** yt-dlp needs a JavaScript runtime to answer YouTube's signature
challenge, and its documentation enables exactly one by default: *"Supported runtimes are (in order
of priority, from highest to lowest): deno, node, quickjs, bun. Only `deno` is enabled by default."*
Without it, YouTube extraction degrades or fails. A drop with yt-dlp and no Deno is a half-drop and
`BundledTools.DescribeUnavailable()` names which half is missing rather than saying "unavailable".

**How they are found, and how they find each other.** `Services/Tools/BundledTools` searches
`UINDOSILL_TOOLS_DIR` if set, then `<app>/native/win-x64/tools`, then `<app>/native/tools`. This
application spawns yt-dlp itself and passes `--js-runtimes deno:<absolute path>`, so that path is
exact. **mpv** also spawns yt-dlp — that is how a link streams — and cannot be told about our
layout, so `BundledTools.PrependToPath()` puts the tools directory at the front of *this process's*
`PATH` (process-local; nothing is written to the machine or the user environment) and mpv is handed
`ytdl_hook-ytdl_path` pointing at the pinned binary. Prepending rather than appending is deliberate:
a different yt-dlp already installed on the machine must not silently take over from the pinned one.

**Audio is downloaded as m4a on purpose, and it is a measured choice.** YouTube's "best audio" is
usually Opus in WebM, which `AudioSources.SupportedExtensions` does not list and which Media
Foundation cannot decode on a stock Windows install — so a best-audio download would produce a file
this application then refuses. The selector is
`bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]/bestaudio`, which gets AAC where the site has it.

**No ffmpeg is vendored, and that was checked rather than assumed.** Without ffmpeg on `PATH`,
yt-dlp writes what it calls a DASH m4a and warns that *"Only some players support this container"*.
Both of this application's readers were tested against one on 2026-08-23 — Media Foundation through
`SystemAudioPlayer` and libmpv through `MpvMediaPlayer` — and **both open it and report the correct
9:56 duration**. So the warning does not apply here, and roughly 100 MB of ffmpeg stays out of the
installer. If a future container needs remuxing this is the decision to revisit.

**That decision was revisited later on 2026-08-23 and half-reversed.** ffmpeg is vendored now — not
for yt-dlp, whose DASH m4a still needs nothing, but because putting a transcript back inside a
recording is a remux and there is no other way to do one. The paragraph above stands as the record
of why it was not there: the reasoning was right and the requirement changed.

**What a download produces did change, and it was measured on the same video the same day.** Big
Buck Bunny (Blender Foundation, CC-BY) — the 9:56 the paragraph above is about — downloaded twice
with this application's own arguments:

| | without ffmpeg | with ffmpeg |
|---|---|---|
| Container | `ftyp iso6`, `major_brand: dash`, `mvex`/`trex` present — fragmented | `ftyp isom mp41`, no `mvex` — plain MP4 |
| Bytes | 9,655,276 | 9,648,639 (−6,637, the fragment index) |
| yt-dlp says | *"writing DASH m4a. Only some players support this container"* | `[FixupM4a] Correcting container` |
| Audio samples | 105,226,240 bytes decoded | **bit-identical** |
| `AudioSources.Open` | 44,100 Hz, 00:09:56.5206292, 26,306,560 samples | **identical** |

So the fixup buys *this application* nothing, exactly as the paragraph above found — and it buys the
person who opens the downloaded file in something else a container that is not the one yt-dlp warns
about. That is why it is on. The cost is one remux pass over the downloaded audio, which is seconds
on a podcast-sized file and has not been measured on a long one.

**The first drop got this wrong by accident**, which is worth recording because nothing announced it:
putting ffmpeg.exe into `tools/` gave yt-dlp a muxer with no code change at all, because it searches
its own directory before `PATH`. The separation above plus `--ffmpeg-location` is what turns that
into a decision.

**mkvmerge was measured against ffmpeg for this job on 2026-08-23 and rejected**, which is worth
recording because the result is backwards. MKVToolNix writes WebVTT under `S_TEXT/WEBVTT`, the
identifier Matroska actually specifies; FFmpeg writes `D_WEBVTT/SUBTITLES`, the older WebM one.
FFmpeg's demuxer reads its own and not the specified one — it reports the track's codec as `none`
and refuses to decode it, while carrying a perfectly good WebVTT decoder. This application plays
through libmpv, which *is* FFmpeg, so a file muxed by the more correct tool is a file whose subtitles
our own Ask tab cannot show. mkvmerge also cannot write MP4 at all. SubRip is unaffected — both
write `S_TEXT/UTF8` — so the split is specific to WebVTT, which is exactly the format the word-level
timing rides on.

**None of the three makes the application copyleft.** Unlicense and MIT are permissive; ffmpeg is
LGPLv3 and is spawned as a separate program rather than linked, so unlike libmpv it does not reach
the application's own terms. Their notices still travel: `vendor-tools.ps1` writes them
beside the binaries and refuses to finish without them, and `build/NativeAssets.targets` carries
`native/**/*.txt` and `native/**/*.exe` into the output.

**What this adds to an installer.** About 230 MB, on top of libmpv's 114 MB — ffmpeg alone is
114 MB of it, which is the single largest thing this product vendors after the models. For measured sizes of specific releases, see `docs/UNPROVEN.md`.

**A note on what users do with it.** yt-dlp downloads what its user asks it to. Whether a particular
download is permitted by a particular site's terms, or by copyright where the user lives, is the
user's responsibility and not something this application checks or could. The feature exists because
transcribing a recording you are entitled to is an ordinary thing to want.

## Check the instruction-set baseline of everything you vendor

This is not optional diligence. A native compiled with an `/arch:AVX2` baseline can execute BMI2 or
AVX instructions from a **static initialiser** and kill the process at load on a pre-Haswell CPU:
uncatchable, no stack trace, presents to the user as "the app won't launch". `cjpais/Handy` hit this
through a prebuilt ONNX Runtime and dropped a feature over it.

For ggml builds, `GGML_NATIVE=OFF` targets a portable baseline and `GGML_CPU_ALL_VARIANTS` gives
runtime ISA dispatch. If you build the library yourself, use them.

`uindosill doctor` probes each backend in a **child process** precisely so that this failure shows up
as a diagnosis instead of taking the tool with it.

## The second native stack: llama.cpp, for the v2 language-model tier

v2's `llama-server` child process (`docs/V2-ASK-THE-TRANSCRIPT.md`, decision 1) brings a second
vendored stack, under the same rules and its own script — `scripts/vendor-llm-natives.ps1`, which
fails any run whose trusted digest is not in this table, exactly as `vendor-natives.ps1` does with
the table above. The drop lands under `native/win-x64/llm/<backend>/` and is pruned to the server
set — `llama-server.exe` and the DLLs — because a llama.cpp zip carries a dozen lab tools and
`build/NativeAssets.targets` globs every `native/**/*.exe` into every build output.

**What ships (decided 2026-08-24, in two steps): the vulkan drop in the default channel, the
CUDA drop in win-cuda.** Three decisions, recorded in `scripts/package-windows.ps1`'s channel
table where they are enforced. No separate `llm/cpu` drop ships, because these zips are built
with `GGML_BACKEND_DL` and every GPU drop carries every per-ISA CPU variant beside its own
backend DLL — whether the server actually falls back to them on a machine with a broken GPU
driver is recorded as unmeasured in `docs/UNPROVEN.md`. `llm/cuda` ships in win-cuda — the
maintainer's decision, taken later the same day the gap was priced on the 5080 (CUDA buys 2.40×
on the whole-transcript prefill and ~9 % on decode over the vulkan drop; `docs/UNPROVEN.md` has
the table), accepting the CUDA pair's ~537 MB of archives against vulkan's 34 MB and a second
CUDA runtime major (cudart-13.3) beside the ASR tier's cudart-12.9. And win-cuda carries the
CUDA drop **alone**: `LlamaServerLocator` takes the best backend *present*, cuda before vulkan,
with no driver probe, and no product surface picks the ask tier's backend, so a vulkan drop
beside the cuda one would be bytes nothing could run. No release has carried `llm/cuda` yet;
the next tag is its first observation.

The pin is a release **tag**, never "latest": upstream marks its build releases as prereleases,
so the GitHub `releases/latest` endpoint answers with something that is not a build at all
(observed 2026-08-23). No llama.cpp release zip ships a LICENSE (measured at b10448 and b10603
alike), so the MIT text travels from the source tree at the pinned tag — 1,078 bytes,
`94f29bbed6a22c35b992c5c6ebf0e7c92f13b836b90f36f461c9cf2f0f1d010d` — and the script writes it
beside the binaries in each backend directory.

| Release tag | Archive | SHA-256 | Vendored on |
|---|---|---|---|
| b10603 | `llama-b10603-bin-win-cpu-x64.zip` | `878efa5bc0cdeb9c3fcb96335521556e06ca9252f83de3a1d924981918607702` | 2026-08-23 |
| b10603 | `llama-b10603-bin-win-vulkan-x64.zip` | `8e2fa4ef100af6e4a08f7d9cf9686ee40b1349e6c11933efd63f4e68f9261d2e` | 2026-08-23 |
| b10603 | `llama-b10603-bin-win-cuda-13.3-x64.zip` | `687a4e750e89790491802fa369f4541763f7e8d43cb27f0d3cf2e4fc4063258d` | 2026-08-24, desktop |
| b10603 | `cudart-llama-bin-win-cuda-13.3-x64.zip` | `1462a050eb4c684921ba51dcc4cc488a036674c3e73e9945ee705b854808d03e` | 2026-08-24, desktop |

The digests are the `digest` field the GitHub releases API serves per asset (read 2026-08-23),
and every download is re-hashed against them locally — 18,063,576 bytes for cpu, 34,400,125 for
vulkan, 146,422,151 and 390,970,417 for the CUDA pair; the desktop's 2026-08-24 vendoring
reproduced both CUDA digests exactly. The cudart archive's bytes are identical to the ones read
beside b10448 on 2026-08-16, so the runtime does not churn with the builds. The b10603
`ggml-cuda.dll` (141,895,168 bytes) was scanned on the desktop on 2026-08-24 with
`scripts/vendor-cuda.ps1 -InspectOnly`: **`sm_86`, `sm_89`, `sm_120`, `sm_121` cubins and PTX
`compute_75`, `compute_80`, `compute_90`** — 142 containers parsed, 0 rejected, the same list the
b10448 scan read, so the reading survives the re-pin. The same caveat as every row above: all
payloads are compressed, so nothing was read back against its own ELF header, and the walker does
not tell `120a` from `120`. The cudart beside it identifies as CUDA 13.3 (`cudart64_13.dll`,
file version 13030), above the 12.8 floor that first emits `sm_120`. Execution is a separate
claim from the scan and is recorded in `docs/UNPROVEN.md` § *The engine on the product path*.
