# Gotchas

Each of these is a *silent* failure: wrong output or a dead app, not an exception. Each entry says
where it is handled, so the handling is not deleted by somebody who does not know why it is there.

## 1. The AVX2 static-initialiser crash

A prebuilt native compiled with an `/arch:AVX2` baseline can execute BMI2/AVX instructions in a
**static initialiser** and crash at **process startup** on pre-Haswell CPUs (Sandy/Ivy Bridge, older
AMD). Uncatchable, no stack trace, presents as "the app won't launch". `cjpais/Handy` hit this via a
prebuilt ONNX Runtime and dropped a whole feature over it.

**Here:** `uindosill doctor` probes each backend **in a child process**, so a crash becomes an exit
code and a printed diagnosis instead of the tool vanishing. Nothing in-process can catch it — that
is the point of the child. Check the ISA baseline of every native you vendor; for ggml builds,
`GGML_NATIVE=OFF` targets a portable baseline and `GGML_CPU_ALL_VARIANTS` gives runtime dispatch.
See `src/Parakeet.Cli/DoctorCommand.cs`.

## 2. Warm up before you measure

The first decode pays arena allocation and graph construction. Without a warm-up every benchmark's
first number is inflated, which makes your own figures exactly as unreliable as the vendor marketing
you set out to replace.

**Here:** `SegmentingTranscriptionEngine.WarmUpAsync` runs one throwaway decode over ~0.5 s of
deterministic near-silent dither at load. Cold load is reported as its own metric, never folded in.
`uindosill bench --no-warmup` exists to demonstrate the difference, and prints a warning when used.

## 3. Beam search is lossy on Parakeet TDT — use greedy

Measured across 80 real production captures in `ChrisMcKee1/scribe`: 19 transcripts changed and
*every change was a loss* — a closing sentence vanished, "MAU" dropped from a list of three, and a
near-silent capture that greedy correctly returned empty came back as the invented word "Yeah."
Independently matches sherpa-onnx issue #3267.

**Here:** greedy is the only decode path the product can reach.
`ParakeetCppEngine.RunBeamSearchDiagnosticAsync` exists so the result can be reproduced and is not
wired to any option. `TranscriptionOptions.BeamSearch` is null by default and a test asserts it.

## 4. Synthetic test audio will not catch decoder regressions

From the same source: *"clean text-to-speech decodes identically either way; only real, disfluent
microphone audio diverges."* A WER regression corpus of TTS output passes while the decoder is
quietly broken.

**Here:** treated as a requirement. `uindosill bench` refuses to run without a file and says why
synthetic audio is not enough. The synthetic fixtures in `tests/` exercise *segmentation and
formatting*, which is what they are good for; they make no claim about decode quality and cannot.

## 5. Long audio degrades

Parakeet degrades past roughly 24 minutes single-pass; chunk-boundary text gluing is reported even at
2.5-minute chunks; Handy has an open issue about *silently dropping* ~5-minute recordings.

**Here:** everything is VAD-segmented with a hard 30-second cap, and this is treated as a correctness
requirement rather than a tuning default. `VoiceActivityOptions.Validate` and
`TranscriptionOptions.Validate` both **refuse** a cap beyond five minutes rather than warning about
it. The segmenter streams rather than buffering: three hours of 16 kHz mono float32 is 690 MB, and an
app that needs the whole recording resident dies on the recordings people actually have. Segments are
cut at the quietest frame within a four-second window before the cap, so a forced cut lands between
words rather than through one.

Two invariants have tests: audio classified as speech is never dropped
(`EveryDetectedSpeechFrameEndsUpInsideSomeSegment`), and forced cuts leave no hole
(`ForcedCutsAreContiguousSoNoAudioIsLost`).

## 6. No ASR library here reads audio files

sherpa-onnx exports 102 types and none of them decode audio. The decoding layer is yours to own.

**Here:** a pure-managed RIFF/WAVE reader (RIFF, RF64, BW64; 8/16/24/32-bit PCM; 32/64-bit float;
`WAVE_FORMAT_EXTENSIBLE`) that runs everywhere and is tested in CI, plus Media Foundation via NAudio
on Windows for inputs such as MP3, M4A, AAC and MP4. The Windows build with FFmpeg also decodes
Opus audio in Ogg containers. The app checks **magic bytes and extensions** to identify the media
and report mismatches when a file has been renamed.
A truncated data chunk recovers what is actually in the file instead of trusting the header or
refusing to open it, and `IAudioSource.Damage` says what is missing. Non-finite float samples are zeroed: one NaN turns a whole mel frame into NaN
and the decode returns nothing with no error anywhere.

**Media Foundation ends a damaged file the way it ends a sound one.** A download that stopped halfway
decodes to a clean end of stream while its header still states the full length, and a hole in the
middle is dropped without a word, which moves every later timestamp. So the reader does not take the
decoder's word for it. `Parakeet.Audio/Integrity` reads the container beside it: the index when the
file is opened, and the structure of every audio unit once it has been decoded. What it finds is
reported as `Damage`, the recovered transcript is kept, and the file does not count as a clean
success. It checks structure, not sound. Altered bytes inside a unit that still parses are not
detected in AAC, MP3 or WMA, which carry no checksum that is reliably there; FLAC has one per frame,
and it is checked.

## 7. Cap decode threads at about eight

Past that, returns flatten while UI responsiveness suffers.

**Here:** `DecodeThreadPlanner` implements the policy — and **it cannot currently be applied.** No
entry point in parakeet.cpp's ABI v6 takes a thread count. `EngineCapabilities.SupportsThreadCount`
is `false`, `--threads` prints a line saying the value does not reach the decoder, and the UI shows
no thread control rather than a slider connected to nothing. See `docs/UNPROVEN.md`.

## 8. Keep models out of the install directory

Models there are destroyed by every update and uninstall, turning each patch into a 670 MB
re-download. `OpenWhispr` broke folder redirection and roaming profiles by hardcoding
`%USERPROFILE%\.cache\...`.

**Here:** `LocalModelStore` resolves `Environment.SpecialFolder.LocalApplicationData` through the
platform API — never a hardcoded path — and appends `Uindosill/models`. `UINDOSILL_MODELS_DIR`
overrides it for portable installs and tests. A test asserts the directory is not under the install
directory.

The Inno Setup install root is `%LOCALAPPDATA%\Programs\UindosillDesktop`. Silent uninstall keeps
the separate data directory. The following notes describe the earlier Velopack installer.

**And the second half of it, which only appeared when there was an installer.** Velopack installs a
Windows application under `%LOCALAPPDATA%\<package id>` and its uninstall deletes that directory's
contents recursively — one `remove_dir_contents(&root_path)` in `src/bins/src/commands/uninstall.rs`,
with no keep list, no exclusion and no flag. A package id of `Uindosill` would therefore have made
uninstall delete every downloaded weight: on the machine this was checked on, 4.295 GiB. Keeping
models out of the install directory is not enough on its own — **the install directory must also not
be their parent**, and that is decided by a string in a csproj that nothing about the build would
otherwise check.

The id is `UindosillDesktop`, it lives once in `VelopackPackageId`
(`src/Parakeet.App/Parakeet.App.csproj`), and three things hold it: five tests in
`tests/Parakeet.App.Tests/PackagingTests.cs` — including one that rebuilds both directories and runs
the real recursive delete — a refusal in `scripts/package-windows.ps1` before it publishes anything,
and an install/update/uninstall on a real desktop with every weight hashed before and after
(`docs/UNPROVEN.md`). Setting the id to `Uindosill` fails four of the five tests; that was checked by
doing it, not assumed.

**Uninstall asks about the data, and that decision has two dates on it.** For one night —
2026-08-23 — the application registered Velopack's before-uninstall hook and deleted
`%LOCALAPPDATA%\Uindosill` wholesale, unattended. It was removed the same night. Three reasons, any
one sufficient:

- **People keep their own files in that folder.** The Models tab offers to remove "weights from an
  older version of Uindosill, or files put here by hand", so the product knows they are there, and
  a recursive delete over a directory like that can take something irreplaceable.
- **Uninstall-then-reinstall is the first repair anybody tries**, and the hook silently made it cost
  a 3.9 GB re-download.
- **It did not work, and nobody could find out why.** Invoked directly, the same build deleted the
  whole directory; invoked by the uninstaller, it returned in 98 ms having deleted nothing. Scale,
  exceptions, reparse points, missing assembly metadata, lost registration and Velopack not
  invoking the hook were each eliminated by experiment, and the failure never reproduced.
  **Unpredictable and destructive is the worst pairing a feature can have.**

An allowlist version — delete only the catalogue's own entries, `settings.json` and the interpreter
bundle, leaving anything unrecognised — was written and also dropped: the second and third reasons
stood, and code nothing calls is worse than no code.

**On 2026-08-29 the hook came back, asking first.** The first two reasons are about the deletion
being *silent*, and a question answers both. The sentence that had stood in `Program.cs` as a
reason — that an uninstaller "cannot ask anybody anything" — was an assumption nobody had tested,
and it is false. `OnBeforeUninstallFastCallback` cannot show an *Avalonia* dialog, because it runs
from `VelopackApp.Run()` before the toolkit is up and on a build about to be deleted; `MessageBoxW`
is in `user32`, needs no toolkit, blocks, and returns an answer. `UninstallPrompt` names the size
and the path, leads with the reinstall case, and defaults to keeping. Below 64 MiB it asks nothing,
because a dialog nobody needed is its own defect.

**The third reason is not answered, so the design fails towards it.** Nothing explains the 98 ms
no-op and nothing here fixes it. Every failure lands on the previous day's behaviour instead: no
interactive desktop, a refused call, an exception, a callback that never fires, an answer that is
not an explicit Yes — each leaves the downloads exactly where they are. **The only path that deletes
anything is a human pressing Yes**, and `UninstallCleanup` keeps every guard it was written with:
the directory must carry the expected name, must not contain the install root, a link is unlinked
rather than followed, and a file that will not delete strands only itself.

**The rule is unchanged: nothing this application does unattended may delete a user's files.** A
dialog is attended, and so is the Models tab's *Remove all downloaded models*, which is the route
that does not depend on the callback firing and the only one below the threshold where nothing is
asked. `docs/PHASES.md` records both episodes; `docs/UNPROVEN.md` records that no real uninstall has
ever exercised either of them.

## 9. Pin `SelfContained` in the project, not the CI workflow

On .NET 8+ a RuntimeIdentifier no longer implies self-contained, so a lost `--self-contained` flag
produces a build that is green in CI and broken on every machine without the exact runtime.

**Here:** in `Directory.Build.targets`, gated on `IsPublishableApp`. **Not** in
`Directory.Build.props` — that file is imported before the project body, so the condition would be
evaluated before the project sets the property and would silently do nothing. That exact mistake was
made and caught here by counting the files in a publish output: eleven means framework-dependent,
~200 means self-contained. The comment in that file records the check.

## 10. Sign every PE, not just `Setup.exe`

Smart App Control and WDAC/AppLocker evaluate every loaded binary, and unsigned native DLLs are
exactly what gets blocked. A signed installer dropping unsigned executables is itself a recognised
malware shape. Budget for SmartScreen reputation: a 29k-star project still fields "Windows Defender
detected Trojan in installer" reports.

**Here:** not done, and now deliberately so — v1.0 ships unsigned (`docs/PHASES.md`, *Decisions
taken*). The installer exists and passes `neither --signParams nor --signTemplate`; `vpk` says so on
every pack, twice, and it is not a warning to silence: *"No signing parameters provided, 229 file(s)
will not be signed."* The layout is still ready for signing whenever it is taken up: every native
lives under `native/<rid>/<backend>/` where a signing step can enumerate it, nothing is bundled into
a single file that would hide a binary from the signer, and `vpk pack --signTemplate` takes a command
with `{{file}}` substituted, so the step is one argument rather than a rewrite. The route decided on
2026-08-16 is SignPath Foundation's free open-source programme, whose terms sign this project's own
binaries only — so on that route the upstream `parakeet.dll`s stay unsigned, and this gotcha stays
open for Smart App Control machines even once the installer and the app are signed.

## 11. Avalonia 12 breaking changes

`SystemDecorations` is obsolete in favour of `WindowDecorations`, and
`OnLostFocus(RoutedEventArgs)` became `OnLostFocus(FocusChangedEventArgs)`. Two more found while
building this:

- **`TextBox.Watermark` is obsolete → `PlaceholderText`.** The XAML compiler reports this as
  `AVLN5001`, which is *not* affected by `TreatWarningsAsErrors`, so it will sit in your build log
  until it is removed.
- **Drag-and-drop moved from `DragEventArgs.Data` to `DragEventArgs.DataTransfer`,** with
  `DataFormat.File` and `TryGetFiles()` in place of `DataFormats.Files` and `GetFiles()`.

`Avalonia.Diagnostics` has no 12.x release (latest 11.3.20); referencing it downgrades the whole
Avalonia graph. It is deliberately absent from `Directory.Packages.props`.

## 12. The NAudio metapackage cannot be built on a Linux SDK

`NAudio` pulls in `NAudio.WinForms`, whose `FrameworkReference` on
`Microsoft.WindowsDesktop.App.WindowsForms` cannot be resolved without the Windows Desktop targeting
pack — which ends cross-building the Windows target from CI.

**Here:** `NAudio.Wasapi` (which contains `MediaFoundationReader`) plus `NAudio.Core`, referenced
in a single `net10.0` assembly — see gotcha 14 for why the target framework matters here.

## 13. Do not name your executable after your native library

The CLI was originally `parakeet`, which publishes a managed `parakeet.dll` into the same directory
the native loader searches for `parakeet.dll`. A managed assembly is a valid PE and `LoadLibrary`
will happily load it; the failure then arrives as a missing export and reads as a corrupt native
build. The executable is `uindosill`.

## 14. Do not `#if` a feature out of the target framework your apps actually reference

`Parakeet.Audio` multi-targeted `net10.0;net10.0-windows` with the Media Foundation reader behind
`#if WINDOWS`. `Parakeet.Cli` and `Parakeet.App` target plain `net10.0`, so a project reference
always resolved the `net10.0` flavour — the one the decoder is compiled *out* of. Media Foundation
was unreachable dead code in every build that shipped, and on Windows the app told the user
"compressed containers need Media Foundation, which exists only on Windows".

CI never had a chance: the `-windows` flavour compiled cleanly and nothing referenced it. Neither
did any test, because there was no test that the type was *present*.

`Parakeet.Audio` is now a single `net10.0` assembly with the Windows surface guarded by
`OperatingSystem.IsWindows()`, which the platform-compatibility analyser understands. The guard is
a reflection test asserting the type exists in the assembly — the failure was that the code did not
exist, not that it misbehaved, so that is what is asserted, and it runs on Linux where the mistake
was invisible.

## 15. `PeakWorkingSet64` is gone the moment the process exits

`Start-Process -PassThru -Wait` returns a `Process` whose `PeakWorkingSet64` reads back as **zero**,
not as an error. Windows discards the counter at exit, and PowerShell turns the resulting property
failure into `$null`, which a `{0:N0}` format string renders as a confident `0 MB`. A three-hour
transcription that used gigabytes reported a peak of nothing at all, and reported it in the same
shape as a real measurement.

Sample it while the process is alive instead: start without `-Wait`, poll `Refresh()` and keep the
highest value seen. The counter is itself a peak and never falls, so polling is exact — unlike
sampling `WorkingSet64`, which really can miss a spike between reads. `scripts/measure-transcribe.ps1`
does this, and prints "not sampled" rather than a zero when the run ends inside one poll interval.

## 16. Do not report the output file you assumed was written

`TranscriptWriter` renames rather than clobbers, so transcribing `chunk.m4a` when `chunk.srt`
already exists writes `chunk (2).srt`. The measurement harness reconstructed `<stem>.<ext>` to
report output sizes, so it read the *stale* `chunk.srt` from a previous run and printed its size as
a result of this one. The CLI had said `wrote chunk (2).srt` on the line above.

It was harmless there only because the two runs produced identical bytes. On a run where the output
changed it would have shown the old output with nothing to indicate it was old — the same failure
as gotcha 15, a number that looks like a measurement of the thing you ran and is a measurement of
something else. The harness now finds outputs by modification time and says `NOT WRITTEN BY THIS
RUN` when nothing fresh exists, and the invariant checks parse the JSON that this run produced.

## 17. A CUDA library that will not load is indistinguishable from one that is not there

`NativeLibrary.TryLoad` returns `false` for a missing file and for a file whose dependencies cannot
be resolved. The loader treats both as "this backend is not vendored" and moves on. For a CUDA
request the next backend is CPU — Vulkan is deliberately skipped — so the predicted outcome is a run
that finishes with a correct transcript at CPU speed and no error anywhere, the only trace being the
RTF. Read out of the loader's code path rather than reproduced: `VCOMP140.DLL` was present in
`System32` on the machine measured, and no machine actually missing a dependency has been tried.

CUDA is the only backend this can happen to, because it is the only one with siblings. The v0.5.0
CUDA `parakeet.dll` imports `cudart64_12.dll` and `cublas64_12.dll` from its own directory, and
**`VCOMP140.DLL`**, the MSVC OpenMP runtime, which ships in the Visual C++ redistributable rather
than with Windows — a machine can have `MSVCP140` and `VCRUNTIME140` and still not have that one.

**Here:** two things. Windows only searches a module's own directory for that module's imports when
`LoadLibrary` was handed an **absolute** path, so `--native-dir` and
`UINDOSILL_PARAKEET_NATIVE_DIR` are rooted through `Path.GetFullPath` before use — a relative path
passes `File.Exists`, which resolves against the working directory, and then loads without the
sibling search. Test: `ARelativeNativeDirectoryIsSearchedAsAnAbsolutePath`. And
`scripts/vendor-cuda.ps1` reads `parakeet.dll`'s import table after unpacking and names any import
that is neither in the drop nor in `System32`, so a missing dependency is a named file rather than a
transcription that came out mysteriously slow.

The check that costs nothing: the `backend` field in the JSON and the `on <backend>` line from
`scripts/measure-transcribe.ps1` report the backend that **loaded**. Never quote an RTF without
reading it.

## 18. `doctor` proves the library loads, not that it can compute

`DoctorCommand.Probe` calls exactly one entry point, `parakeet_capi_abi_version`, which returns an
integer and touches no GPU state. That is the right check for what it was built for — the AVX2
static-initialiser crash in gotcha 1, and dependency resolution in gotcha 17 — and it is **not** a
check that the backend can decode.

A CUDA build with no kernels for the installed card loads perfectly, answers the ABI question, and
is reported `ok — abi 6`. It fails later, at the first kernel launch, with `no kernel image is
available for execution on the device`. An `ok` from `doctor` is therefore necessary and nowhere
near sufficient for a GPU backend; only a transcription settles it.

There is a second way the line can mislead. The loader's flat pass — the shape you get from
unzipping one upstream release into a directory — tags whatever it finds with the *requested*
backend, because a flat directory carries no evidence of which build it holds. A Vulkan
`parakeet.dll` in `native/win-x64/` is loaded by a `cuda` probe and reported as `cuda`.

**Here:** the probe prints `ok — abi 6 from <path>`, and the path is the discriminator. Read it.
`docs/NATIVE-BINARIES.md` says so where the command is documented.

## 19. ggml-CUDA prints a fatal-looking error at teardown, after a clean run

Both CUDA runs made through `scripts/measure-transcribe.ps1` ended like this, *after* all three
output files were written (the later sweep runs were not inspected for it):

```
CUDA error: driver shutting down
  current device: -1, in function ~ggml_backend_cuda_buffer_context at ...ggml-cuda.cu:635
  cudaFree(dev_ptr)
...ggml-cuda.cu:102: CUDA error
```

Exit code 0. Transcript complete, and byte-identical to the other run. This is ggml's CUDA buffer
destructor running during process teardown, after the driver has begun unloading, so `cudaFree`
returns `cudaErrorCudartUnloading`. It is upstream's shutdown ordering, not this codebase's.

Two ways it bites. Read literally it says a run failed that did not, and a harness keying on stderr
would discard a good result. And ggml's error path is `GGML_ABORT` — the only reason the process
still exited 0 is that the abort landed after the exit code was set, which is an ordering accident
rather than a guarantee. On another runtime or another driver the same teardown could plausibly
present as a crashed process with complete, correct output on disk.

**That last sentence is no longer hypothetical.** On 2026-08-15, on the same machine and the same
driver, eight consecutive CUDA runs took the abort *before* the exit code was set and returned
`0xC0000409` with complete, correct output on disk — so `measure-transcribe.ps1`, which keys on the
exit code, printed `THE RUN FAILED` over a run whose every figure was sound. The desktop app did
the same thing on close whenever a CUDA model had been loaded: a good session, then a crash on the
way out. The measurement and its limits are in `docs/UNPROVEN.md`.

**Where it actually comes from — read off the crash dumps on 2026-08-16, GUI and CLI alike:**
`ExitProcess → LdrShutdownProcess → parakeet.dll DLL_PROCESS_DETACH → execute_onexit_table →
pk::Backend::~Backend → abort`. parakeet.cpp keeps one `pk::Backend` per process — the ggml
backend plus a persistent device compute buffer — in a static `unique_ptr`, and its static
destructor frees device memory after the driver has torn down. It is not our `parakeet_ctx`: the
CLI frees its context and aborted anyway, and disposing the app's engine before closing changed
nothing. Upstream knows: `pk::shutdown_backend()` exists for exactly this, documented "call once at
program exit, after all model objects are destroyed", and their own CLI calls it after every
subcommand.

**Here:** that call is made — `ParakeetNativeLibrary.TryShutdownBackend()`, reached through the
export `?shutdown_backend@pk@@YAXXZ` because the function is not in the C ABI and only happens to be
exported (upstream exports every symbol). The CLI calls it in `CliEntryPoint.RunAsync`'s `finally`,
after every command's `await using` engine has gone; the app's `MainWindow` turns the first close
into `MainWindowViewModel.ShutdownAsync` — cancel and wait out a running batch, dispose the
`ModelSession`, which unloads and then calls `IEngineProvider.ReleaseBackend` — and only then closes.
Measured on the RTX 5080: eight CUDA processes without the call all exited `0xC0000409`, sixteen
with it exited 0 (GUI and console), the fixed app exits 0 on an idle close and a mid-batch close,
Vulkan and CPU exit 0 either way, and the CLI's CUDA run exits 0 with the error line gone. Two things survive from before. A
vendored build that stops exporting the symbol gets the old behaviour back — `uindosill doctor`
prints a warning under that backend's line when the export is missing, and
`ShutdownBackendAvailable` says so in code. And the exit code alone was wrong in both directions
for a while, so `scripts/measure-transcribe.ps1` still prints it first and the outputs are still
worth reading.

## 20. The first GPU run on a machine measures the driver compiling shaders, and calls it decoding

Vulkan on this project was first recorded at RTF 0.0230, 13.8 s for a ten-minute file. Every later
run on the same machine, the same binary and the same file came back at 6.4–6.8 s. Emptying the
NVIDIA driver's shader cache at `%LOCALAPPDATA%\NVIDIA\GLCache` and running twice reproduces it
exactly: **14.07 s, then 6.77 s.** About 7.3 seconds of that first run was the driver compiling
pipelines, not the model decoding audio.

The trap is where the cost lands. It is not in the model-load figure and not in the separately
reported warm-up decode — it is inside `processingSec`, the number the real-time factor is computed
from. So the first GPU benchmark anyone runs on a fresh machine is inflated by a factor of two, in
the one field that looks like it measures decoding, and it never happens again on that machine. Two
people benchmarking the same build on the same hardware get answers 2× apart and neither is wrong.

Gotcha 2 is the same lesson one level up and does not cover this: `WarmUpAsync` runs a throwaway
decode over ~0.5 s of dither at load, and that demonstrably does not compile the pipelines a real
workload needs. **CUDA does not have this problem** — its kernels ship as precompiled cubins for the
architectures upstream targeted, so its first-ever run on this machine decoded in 3.90 s against
3.84 s for the second. A CUDA build with *no* cubin for the installed card would have the same shape
as Vulkan: driver JIT from PTX is not free, and what it costs has not been measured here, because no
card that takes the PTX path was ever run.

**Here:** not fixed, because fixing it means either compiling every pipeline at startup (which moves
the cost rather than removing it) or persisting a pipeline cache this project does not own. It is
recorded so that a GPU number is never quoted from a single run on an unfamiliar machine. Run it
twice; if the two disagree by more than the few per cent of ordinary run-to-run noise, the first one
was measuring the driver. `docs/UNPROVEN.md` reports steady-state and first-run figures as separate
rows for this reason.

## 21. `Environment.SetEnvironmentVariable` is invisible to the native library you set it for

Setting a knob a native library reads — `GGML_VK_DISABLE_BFLOAT16`, or any other `getenv` lookup —
with `Environment.SetEnvironmentVariable` **does nothing on Windows, and reports no error**. .NET
calls `SetEnvironmentVariableW`, which updates the process environment block. The UCRT keeps a
*separate* table, filled once at startup and thereafter only through `_putenv`, and `getenv` reads
that one. The managed call succeeds, `Environment.GetEnvironmentVariable` reads the value back, and
the library never sees it.

Measured rather than reasoned about. The same variable, same value, same position before the load:

| How it was set | Native `getenv` | Model load |
|---|---|---|
| `Environment.SetEnvironmentVariable` | did not see it | failed |
| `ucrtbase!_putenv` | saw it | loaded |

`Interop/NativeEnvironment` writes both — the CRT copy because native code reads it, the managed
copy so a later managed reader is not told something different — and returns whether the native
write actually took, because "only the managed copy was set" is indistinguishable from success at
the call site otherwise.

Two traps sit behind this one. **Setting the knob after the thing that reads it has already run is
useless**, and for ggml's Vulkan backend that means before the *first model load*, since device
initialisation happens there and once per process. And **a failed Vulkan load cannot be retried in
the same process**: the device does not survive it, and a second `parakeet_capi_load` dies in
`vkCreateFence` with an invalid device rather than returning NULL again. So there is no
try-then-fix-then-retry; the decision has to be made before the first attempt.

## 22. Run the vendor's own binary before believing your bindings about their library

The Vulkan failure above returns NULL from `parakeet_capi_load`, and the C ABI carries no message —
so from this side the cause is unobservable and the temptation is to infer one. Two rounds of
inference here produced a confident, wrong answer (bf16 *shader variants* failing to compile).

The `bin-` archive beside the `lib-` one contains upstream's `parakeet-cli`, built from the same
source at the same tag. One command through it printed the actual cause:

```
transcribe failed: vk::PhysicalDevice::createDevice: ErrorExtensionNotPresent
```

Device creation, not shader compilation — a Vulkan device extension being requested that the driver
does not expose, which no amount of reading this repository's code could have revealed. `parakeet-cli
info <model.gguf>` is *not* the reproduction to reach for, incidentally: it reads GGUF metadata and
never creates a backend, so it succeeds on a machine where every transcription fails.

**Here:** the `bin-` archive is deliberately not vendored (see docs/NATIVE-BINARIES.md — it holds no
shared library and is of no use to the build). Downloading it for ten minutes to diagnose a native
failure is a different act from shipping it, and it is worth doing before filing anything upstream:
a bug report that says "returns NULL" is a bug report the maintainer has to reproduce from scratch.

## 23. Two transcripts compared by word index measure the offset, not the difference

Pair word *i* of one transcript with word *i* of the other and a single inserted word desynchronises
every pair after it, so each is counted as a difference. A guard on the two word totals catches the
common case and cannot catch the one that matters when two variants of one model are compared —
insertions and deletions that cancel out. f16 against q4_k on ten minutes gave exactly 1,606 words
each; the guard passed and the tool reported 727 differing tokens where a word-level edit distance
found 50. The tell was in its own output: joined text of 8,326 against 8,319 characters is not what
727 different words look like.

**Here:** `scripts/compare-transcripts.ps1` aligns the two word streams by word-level Levenshtein
distance (`src/Parakeet.Core/Text/WordAlignment.cs`, Hirschberg in linear memory, shared with
`word-distance.ps1` and `uindosill wer`, compiled into the scripts with `Add-Type` so they still need
no build) and reports substitutions, deletions and insertions separately, with timestamp and
confidence figures over the aligned pairs. `docs/UNPROVEN.md` keeps the 727 as the record of the
artefact.

## 24. A word error rate over speech with numbers in it measures the number convention first

The model writes numbers as words (`two hundred and fifty two`, `eighty-seven`); every human
transcript this project scores against writes digits (`262`, `87`). Score the two as written and
each number is several errors before recognition is even involved. On the first Earnings-22 call
scored, that was the largest single class of error, and rendering cardinal number words as digits on
both sides moved the call from 15.7% to 13.9% — a fifth of the apparent error rate — and left the
one real error in that phrase (`262` heard as `252`) as one substitution. Beyond numbers, the raw
figure over whitespace tokens is ~29% against a normalised ~10%, and the *style* of the human
transcript moves every model by three points (verbatim 10.2%, non-verbatim 13.4%), because the model
writes down repetitions a readability edit removes and expands `gonna` to `going to`.

**Here:** `TranscriptNormalizer.WordErrorRateTokens` states its rules — lower-case, punctuation off,
hyphens split, brackets dropped, six fillers dropped, `%` to `percent`, number words to digits — and
`uindosill wer` prints the normalised and the raw rate side by side and names the normaliser on
every run. What it does not do is also stated (paired years, contractions, spellings), which is
why a figure from here is comparable to another figure from here and not to a leaderboard entry for
the same model, and `docs/UNPROVEN.md` quotes both transcript styles rather than one.

## 25. `TimeSpan.FromSeconds(double)` truncates to the tick, and a scorer notices

`TimeSpan.FromSeconds` on .NET Core 3.0 and later converts the value to ticks and *truncates*
(`(long)ticks`), so a value that arithmetic left a hair under its decimal — an RTTM turn's end
computed as `onset + duration`, say `10.200 + 8.100`, which in binary64 is `18.299999999999997` and
scales to `182999999.99999997` ticks — comes back one tick (100 ns) short. Not every such sum does:
`0.42 + 5.63` is exactly representable enough to scale to `60500000.0` and survives, which is why
the bug looks absent until enough turns are read at once. Individually invisible; the diarisation
scorer's validation against pyannote.metrics found it as a ~1 µs disagreement on a ten-minute
fixture, several turns each a tick short of the reference implementation.
`SpeakerTurns.FromSeconds` rounds to the nearest tick instead, and every turn boundary parsed from
an RTTM file or an Audacity label export goes through it. The general lesson is older than this bug:
validate a scorer against the reference implementation on material long enough for a hundred small
errors to add up to one you can see.

**The ASR path had the same bug on every sample-indexed time, and a subtitle showed it.** Segment
starts and durations, the segmenter's report and the WAV duration all went through
`FromSeconds(samples / (double)rate)`; the native decoder's word times and the sidecar's turn
boundaries through `FromSeconds(double)`. A segment starting at sample 9,120 of a 16 kHz file is
0.57 s, came out as 5,699,999 ticks, and the SRT said `00:00:00,569` while the JSON beside it said
`0.57` — one in a few hundred boundaries, about twenty thousand per three hours. Since 2026-08-22
the sample-indexed times go through `AudioMath.SamplesToTime`, which is integer arithmetic and
exact, and the parsed decimals through `AudioMath.SecondsToTime`, which rounds; `SpeakerTurns.
FromSeconds` is now a name for the latter. Nothing is left on `TimeSpan.FromSeconds` that carries
a measured time.

## 26. The updater runs your `Main`, and its defaults are not your decisions

These notes describe the retired Velopack update path.

**Velopack re-runs the application's own executable to perform install, update and uninstall steps,**
passing them as command-line arguments. `VelopackApp.Build().Run()` is what recognises those, does
the work, and exits the process — so every line above it runs in each of those short-lived
invocations. For a GUI application that means a window flashing up during an install, and for this
one it would have meant a `MainWindowViewModel`, an engine provider and a model store constructed in
a process that exists to move some files. Nothing warns you: the install still succeeds.

`vpk pack` does statically decompile the main executable and refuse to build if the call is absent —
*"Unable to verify VelopackApp is called"*, with `--skipVeloAppCheck` as the escape hatch — but it
checks that the call **exists**, not that it is first. Ours prints
`Verified VelopackApp.Run() in 'System.Int32 Parakeet.App.Program::Main(System.String)'` (vpk's own rendering, quoted as printed — the method takes `string[]`) on every
pack; that line is not evidence of correct placement.

**`SetAutoApplyOnStartup` defaults to ON.** An update already downloaded is applied during the next
startup, without asking. That is a reasonable default and it is not this product's decision
(`docs/PHASES.md`, decision 4: nothing installs itself), so `Program.Main` sets it to `false`
explicitly. A decision that happens to match a default still has to be written down, because the
default is the vendor's to change.

**Applying an update exits the process without a `Closing` event.** The window's close handler is
where a running batch is stopped, the model unloaded and the native backend released while the GPU
driver is still alive — gotcha 19. `ApplyUpdatesAndRestart` never returns, so a CUDA user pressing
*Download and restart* would have reached the native static teardown with a backend resident and
aborted with `0xC0000409` after a perfectly good run. **Here:** `UpdatesViewModel` checks for
unexported transcripts before asking the window to shut down. After consent, it awaits `ShutdownAsync`
before applying the update and restarting.

## 27. `OrtValue` exposes four members that are compile errors under `TreatWarningsAsErrors`

`Microsoft.ML.OnnxRuntime` depends on `System.Numerics.Tensors`, which marks twelve of its public
types `[Experimental("SYSLIB5001")]` — `Tensor<T>`, `TensorSpan<T>`, `ReadOnlyTensorSpan<T>` and
friends. **`[Experimental]` is an error by default, not a warning**, so it does not need this
repository's `TreatWarningsAsErrors` to bite; it bites anyway.

Referencing the package is fine and nullability is a non-issue — the ORT assembly carries no
nullable annotations at all, so `Nullable=enable` produces nothing. What fails is calling
`OrtValue.GetTensorDataAsTensorSpan`, `GetTensorMutableDataAsTensorSpan`,
`GetTensorSpanMutableRawData` or `CreateTensorValueFromSystemNumericsTensorObject`. Each has a plain
`Span<T>` sibling that does the same job — `GetTensorDataAsSpan<T>`, `GetTensorMutableDataAsSpan<T>`
— and those are the ones to use.

The trap is the fix that looks obvious: adding `SYSLIB5001` to `NoWarn`. It compiles, and it silences
the diagnostic for the whole project rather than for the call that needed it, so the next preview API
to arrive under the same id arrives silently. Two `Tensor<T>` types are also in scope once ORT is
referenced — its own `Microsoft.ML.OnnxRuntime.Tensors.Tensor<T>` and the BCL's — and only one of
them is experimental, which makes a stray `using` enough to produce the error in code that never
meant to touch a preview API.

## 28. `check-test-counts.py` checks the newest TRX per live test project

It reads the reports `dotnet test --logger trx` leaves under `tests/*/TestResults/` and rejects
reports that predate their assembly. By default, missing or stale reports trigger a suite run.
CI runs every project without a filter, in two legs: `Parakeet.App.Tests`, and the rest of the
solution. Each passes `--no-run` with `--only` or `--except` to validate its own reports, and the two
name the same project, so a new one lands in the second leg by default. TRX records the selected
tests. A successful filtered run can produce a consistent report for each project, so use the
unfiltered command below when checking the whole suite.

On 2026-08-20 it reported **549 tests and 94 CLI tests** against documents claiming 637 and 125, from
TRX left by an earlier run, and the suite had in fact just passed 637. Two minutes went into looking
for 88 tests that had never gone missing. To review a fresh local run, write the TRX files as part
of the test command:

```bash
dotnet test Uindosill.slnx -c Release --logger "trx;LogFileName=results.trx" && python3 scripts/check-test-counts.py --no-run
```

**And do not pipe `dotnet test` through `tail`.** The per-assembly `Passed!` lines are what say which
projects ran, and `| tail -8` in the same session hid two of the six assemblies — which is how a run
that covered everything looked like a run that had lost a third of the suite.

**A retired project's leftovers used to keep voting, and the staleness guard could not see them.**
`bin/`, `obj/` and `TestResults/` are gitignored, so moving a project to `attic/` takes its sources
out of the solution and leaves all three sitting in the working copy. The leftover TRX is not stale
by the rule above — it is *newer* than the leftover DLL, because one run produced both — so the
pair is self-consistent and sailed through. On 2026-08-22 the remains of
`Parakeet.Engine.Sortformer.Tests` and `Parakeet.Engine.Marian.Tests` — both in `attic/` since
2026-08-21 and unbuilt — added 46 and 31 tests to a
suite that no longer contains either, and the check reported **854 against a documented 777** with
every per-assembly line looking plausible. A `TestResults/` now counts only when a `*.csproj` sits
beside it, and the directories skipped are **named in a line above the totals** rather than dropped
in silence: they do not appear in `git status`, so that notice is the only thing in the repository
that says they are on the disk at all. Deleting them is safe and is the actual fix.

That rule and the staleness rule are both exercised by `python3 scripts/check-test-counts.py
--self-check`, which builds a live project and a retired one's leftovers in a temporary directory
and needs no toolchain. It exists because each failure needs the working copy in one particular
shape and a checkout is only ever in one shape at a time, so the real tree can demonstrate neither.
CI runs it in the `script-checks` job.

## 29. Scripted logits mean nothing in absolute terms, because the search takes a log-softmax first

The beam search's tests write their own distributions — `Logits((Eos, -5f))` and the like — so that
cases a real model will never produce on demand can be reached: a banned token as the single most
likely continuation, a short hypothesis losing to a long one by a hair. **Only the gaps between the
listed values do anything.** A step that lists one token gives that token a log probability of about
zero however small a number it was written with, because normalising one entry produces certainty.

Three of the first six such tests failed for that reason and each looked like a bug in the search.
The one written to prove beam search beats a one-beam decode gave the bad branch `Logits((Eos, 0f))`
as its continuation, meaning to make finishing there expensive; it made it free, and the bad branch
won on merit. The one meant to prove the cache is permuted gave the leading beam a continuation of
`-5f` alone, which normalised to the same zero as its rival's, so nothing overtook anything and the
surviving order was the identity.

**A step that is meant to cost something has to have somewhere else for the probability to go.** All
three were fixed by giving the branch a four-way tie to pay for rather than a smaller number.

## 30. Under `Set-StrictMode -Version Latest`, a one-element result is not an array and has no `.Count`

Every script here sets it, and PowerShell unwraps a single-element collection to a scalar on
assignment. Wrapping each branch is not enough — the unwrap happens on the way out of the
conditional:

```powershell
# Throws "The property 'Count' cannot be found on this object" for -Languages es, and only for
# a single language, which is exactly how it will be run the first time.
$codes = if ($Languages) { @($Languages -split ',') } else { @(Get-ChildItem ... ) }
if ($codes.Count -eq 0) { ... }

# The @() has to be around the whole expression.
$codes = @(if ($Languages) { $Languages -split ',' } else { Get-ChildItem ... })
```

Slicing has the same edge: `$rows[0..($n - 1)]` is an array for `$n` above one and a scalar for
`$n` of one. The failure arrives with no line number from the caller's point of view and names a
property nobody wrote, which is why it is worth recognising on sight rather than debugging.

## 31. `FindControl` answers for a tab that is not showing; `GetVisualDescendants` does not

Avalonia's `TabControl` realises only the selected tab into the **visual** tree. The obvious
conclusion — that a control on another page cannot be found — is wrong, and both halves of that
matter.

The markup tree is built in full when the XAML loads, so every `Name` in the file is registered in
the window's single name scope. `FindControl` reads that scope. Measured on 2026-08-23, with the
window on tab 0 and the button on tab 2:

```
ctor-scope=found  after-show=found  inVisualTree=False  visualCheckboxes=0
```

So `this.FindControl<Button>("BrowseOutput")` in `MainWindow`'s constructor finds a button that
lives on the Export page, and `browse.Click += …` on it works — which is why moving controls to new
tabs did not silently unwire them, and why this file wires every handler by name rather than naming
handlers in the markup.

The trap is the other direction, and it is a testing one:

- `Assert.NotNull(window.FindControl<T>("X"))` passes for a control on a page nobody can reach, and
  for a control the window never draws. It proves the markup declares it, not that a user can see it.
- `Assert.Null(window.FindControl<T>("X"))` is not a test that a control left a page. It only passes
  once the control is deleted from the file, so a control **duplicated** onto a second tab — two
  boxes bound to one setting — passes it either way.

Ask the visual tree for anything about what is drawn: select the tab, `UpdateLayout()`, then
`GetVisualDescendants()`. `OptionTabTests` and `AboutWindowTests` both carry a `Drawn<T>(window,
name)` helper that does exactly that and fails when the count is not one, and every assertion in
either file about *which page* something is on goes through it.
`OptionTabTests.TheTranscribeTabKeptNoneOfItAndSaysWhereItWent` is the case that found this.

`FindControl` is still the right tool for a control the window always draws — the headerbar's
buttons, `MainWindowBuildsWithAllTabs` reaching the `TabControl` itself — because there is no page
for it to be wrong about. The rule is about the claim, not the API: use it to get hold of something,
never to prove where something is.

## 32. A prune written as "delete what is not on the list" deletes whatever the list has not heard of

`scripts/package-windows.ps1` drops the backend directories a channel does not promise, so the
default download carries no CUDA. It was written when `native/win-x64/` held backends and nothing
else, as `Remove-Item` for every directory `-notin $backends`.

Three features later added siblings to that directory — `tools/` (yt-dlp and Deno), `ffmpeg/` and
`mpv/` — and none of them is a backend. The prune deleted all three out of every package, on a
machine where all three had been vendored, printing a `dropping …` line for each that read as
correct. **`v1.0.0-rc.3` therefore shipped with links, video playback and transcript muxing
silently absent**, and the failure was invisible because the application degrades politely at each
of those three points: a link box that refuses, sound with no picture, a transcript that will not
go into the file. Nothing downstream noticed either — the post-pack read-back asserted
`parakeet.dll` and its `LICENSE` per backend, which were all present.

**Here:** the prune deletes a directory only when it is a **named backend** this channel does not
carry (`$everyBackend`), so an unrecognised directory survives instead of being destroyed; the
publish is checked for the three companion drops and their notices before packing; and the
read-back opens the `.nupkg` and requires each of them inside it. `.github/workflows/release.yml`
drops the same three from the CLI zip, which cannot use any of them.

The general rule: **an exclusion list fails safely, an inclusion list fails silently.** When the
code deletes, enumerate what may be deleted — never what may stay.

## 33. A constructor that defaults its store writes real user files, and the test suite is a user

`MainWindowViewModel` and `UpdatesViewModel` both take an optional `AppSettingsStore` and turn a
null one into `new AppSettingsStore()`, which resolves `%LOCALAPPDATA%\Uindosill\settings.json` —
the file the installed application reads. That default is right for the application, which has
exactly one settings file and no reason to name it. It is wrong for a test, and around thirty tests
took it: every one that constructed the window's view model to reach the tab underneath.

Nothing failed, which is the whole difficulty. The suite ran green while writing the maintainer's
own settings file twice per construction — once as the view model started, because an output
directory that no longer exists is cleared from the file there, and again for any test that chose
an output folder. It was found on 2026-08-25 by reading the file: `"outputDirectory"` naming a
`Directory.CreateTempSubdirectory("uindosill-vm")` path from a test helper that had exited weeks
earlier. Both fingerprints of the same shape were present, hours apart, so it was still happening.

**The fix that does not work is passing a store at each call site.** It repairs the call sites that
exist and none of the ones written next month, and the defect is a test forgetting rather than a
test misbehaving.

**Here:** `tests/Shared/TestUserData.cs` is a `[ModuleInitializer]` compiled into every test project
by `tests/Directory.Build.props`. Before a single test runs it creates a temporary directory for the
process and points `UINDOSILL_SETTINGS_PATH` and `UINDOSILL_MODELS_DIR` at it, unconditionally, so a
defaulted store lands there whatever the test does or forgets. `UserDataIsolationTests` holds the
redirect against the constants the product reads, and against a defaulted store's answer.

The general rule: **a product default that names a real user path is a hazard in a test process.**
Give it an override, set the override for the whole test assembly, and do not rely on remembering.

## 34. A test that returns a temporary directory's path has nowhere to put the cleanup

`Directory.CreateTempSubdirectory` is the obvious way for a test to get a scratch directory, and 78
call sites across this suite used it. Almost none deleted the result, and the reason is structural
rather than careless: the directory is handed out by a helper —

```csharp
private static (TranscribeViewModel ViewModel, string Directory) Create()
```

— so it has to outlive the method that created it, and there is nowhere for a `using` to go. The
three sites that did clean up were the three whose directory never left the test body.

Nothing failed and nothing reported it, because a test that leaves a directory behind passes.
Counted on a development machine on 2026-08-25: **17,140 directories and 4.2 GiB** under `%TEMP%`,
the oldest nine days old, and a suite that added several dozen more on every run.

**Here:** `tests/Shared/TestTemp.cs` gives the run one root under `%TEMP%` and hands out children of
it — `TestTemp.NewDirectory(prefix)` for a directory, `TestTemp.NewPath(fileName)` for a file inside
a fresh one — and deletes the whole root at process exit. No test owns a lifetime, so no test can
fail to. `TempDirectory` is still there for the tests that want their directory gone at a known
point rather than at the end, and it allocates from the same root, so a missed `Dispose` costs a
directory until the process ends rather than for ever. A full run now leaves nothing behind, which
is checked the only way it can be — a test cannot watch its own process exit — by comparing the
`%TEMP%` entries **by name** across a run. By name rather than by count: two worktrees building the
same suite on one machine write into the same `%TEMP%`, and a count silently adds the other one's
directories to yours.

Four paths are deliberately **not** routed through it — the ones naming a missing interpreter, a
missing model, a missing native directory and a missing GGUF. Those tests prove that an absent path
is handled, and a helper that creates what it names would quietly turn each of them into a test of
something else.

The general rule: **give the process one scratch root and delete it once**, rather than asking every
test to remember a lifetime it is not shaped to own.

## 35. pyannote picks a speaker-embedding loader by substring-matching the file path, and the first match wins

> **Gotchas 35 to 37 were found on DiariZen, which is in `attic/diarizen/`.** It was the second
> diariser from 2026-08-26 until 2026-08-27; `pyannote/speaker-diarization-community-1` replaced it
> that morning and became the only one that afternoon. Every path below beginning
> `python/uindosill_engines/diariser/diarizen.py` or `_vendor/diarizen/` now lives under
> `attic/diarizen/`, and the catalogue entry and attribution record they mention are gone.
>
> **They are kept because two of the three are about upstream rather than about that engine**, and
> upstream is still here: 35 is a property of `pyannote.audio`'s own
> `PretrainedSpeakerEmbedding`, and 36 is a property of how it treats speechbrain — which is why
> `requirements-bundle.txt` still cites 36 as the reason speechbrain stays out. **37 is the one to
> re-check rather than to trust**: pyannote 4 upstreamed the VBx clustering it describes, so the
> dead-branch finding may or may not hold for the code that ships now, and nobody has looked. The
> determinism it concludes was measured on DiariZen and does not transfer by itself.

`PretrainedSpeakerEmbedding` — the factory DiariZen's pipeline calls to build its embedder — decides
which of four loaders to use like this:

```python
if isinstance(embedding, str) and "pyannote" in embedding:      # torch checkpoint
elif isinstance(embedding, str) and "speechbrain" in embedding:
elif isinstance(embedding, str) and "nvidia" in embedding:
elif isinstance(embedding, str) and "wespeaker" in embedding:   # ONNX graph
else:                                                            # falls back to pyannote
```

It matches the **whole path string**, not the file name, not the file's contents, and not its
extension. So which loader a checkpoint gets depends on words that happen to appear anywhere in the
path it is handed — including directory names the caller never thought of as meaningful.

**Why this bites here.** The DiariZen entry installs `pyannote/wespeaker-voxceleb-resnet34-LM`, whose
weights are a torch checkpoint and want the *first* branch. Upstream never notices the trap, because
upstream hands over a HuggingFace cache path — `models--pyannote--wespeaker-...\pytorch_model.bin` —
which contains **both** words, and `"pyannote"` is tested first. This project installs the file into
a model directory of its own, where only the name survives. Named for the model it is, as
`wespeaker-voxceleb-resnet34-LM.bin`, it matches only `"wespeaker"`, takes the ONNX branch, and dies
with:

```
ImportError: 'onnxruntime' must be installed to use '...\wespeaker-voxceleb-resnet34-LM.bin' embeddings.
```

— a message about a missing package, for a file that is not an ONNX graph and never needed one.

**The fix is the file name, and it is deliberate rather than cosmetic.** It installs as
`pyannote-wespeaker-voxceleb-resnet34-LM.bin`; `EMBEDDING_FILE` in
`attic/diarizen/uindosill_engines/diariser/diarizen.py` says why, and the catalogue entry, the attribution
record and `docs/LICENSING.md` all name it that way. The prefix is also simply true — the file comes
from the `pyannote` organisation — which is what makes it a name worth keeping rather than a
workaround to be tidied away by the next person who reads it as redundant.

**The general shape.** *A dependency that dispatches on a string you control is a dependency whose
naming is part of your configuration.* Renaming a downloaded artefact is normally free; here it
silently changes which code path loads it. Nothing type-checks it and nothing fails until the model
is actually constructed — which is why this was found by running the shipping engine against a real
directory rather than by reading it.

## 36. An `AttributeError` is not an `ImportError`, so an optional dependency stops being optional

`pyannote.audio` treats speechbrain as optional and says so in the ordinary way:

```python
try:
    from speechbrain.pretrained import EncoderClassifier as SpeechBrain_EncoderClassifier
    SPEECHBRAIN_IS_AVAILABLE = True
except ImportError:
    SPEECHBRAIN_IS_AVAILABLE = False
```

That guard holds when speechbrain is *absent*. It does not hold when speechbrain is **present and
broken against its own dependencies**, which is what happens on the version of torch this project
pins: speechbrain 0.5.16 imports `speechbrain.dataio.dataio`, which calls `check_torchaudio_backend()`,
which calls `torchaudio.set_audio_backend` — removed in torchaudio 2.11. The result is an
`AttributeError` raised *during* the import, and `except ImportError` does not catch it. An
optional dependency took the whole process down.

speechbrain 1.0.3 fails the same way one line further on, at `torchaudio.list_audio_backends`.
**1.1.0 dropped the check** and imports cleanly; its own `speechbrain.pretrained` shim then fails as
a genuine `ImportError`, which *is* caught, leaving `SPEECHBRAIN_IS_AVAILABLE = False`. That costs
nothing here — this project uses the pyannote embedder, not the speechbrain one — and the package
stays present and usable at `speechbrain.inference`.

**Why this is worth a number rather than a comment.** The failure looks like a missing package and
is not one; the traceback names `torchaudio`, the fix is a `speechbrain` version, and the guard that
was supposed to make the whole question moot is three frames above the crash and did nothing. The
first instinct — uninstall the optional dependency, since the code says it is optional — does
"work", which is worse: it makes the symptom disappear while removing something the maintainer
wanted kept.

**And the version that fixed it broke something else, which is how speechbrain left the bundle
entirely.** 1.1.0 imports cleanly in a virtualenv and the pipeline ran. In the *assembled
bundle* it does not: importing `pytorch_lightning` walks `sys.modules` through `inspect`, meets
speechbrain's lazy-module machinery — `__getattr__` → `ensure_module` → `getframeinfo` →
`getsourcefile` → `getmodule` → `__getattr__` — and recurses until the stack ends, so DiariZen
cannot load at all. It needs the bundle's `._pth` import configuration to reproduce; no
virtualenv shows it. Since pyannote treats speechbrain as optional and this project uses the
pyannote embedder, the resolution was to stop shipping it — verified by loading and labelling
from the bundle with it absent.

**Both halves of this entry share one lesson, and it is not about speechbrain.** *A dependency
that is optional in a virtualenv is not thereby optional in the artefact you ship.* The guard
that makes it optional runs in whatever import environment it finds, and the bundle's is not the
developer's. Neither failure was visible until the bundle was assembled **and driven** — the
handshake alone passes, because it never loads a model.

**The general rule.** *A `try/except ImportError` around a third-party import is only as good as
that package's own import-time health.* Any package that touches a fast-moving dependency at import
time can fail with something else — `AttributeError`, `OSError`, `RuntimeError` — and the narrow
guard will not hold. When an import guard has to survive a dependency *upgrade* rather than a
dependency *absence*, it needs `except Exception`, or the dependency needs pinning to a version
whose import is known to be clean. This project chose the pin, and
`python/requirements-bundle.txt` records why the number matters.

**Related.** The same upgrade removed two more things this stack reaches for — `torchaudio.AudioMetaData`
(gone entirely) and `torchaudio.load`'s built-in decoding (now delegated to TorchCodec) — and flipped
`torch.load`'s `weights_only` default. All three are repaired in `attic/diarizen/uindosill_engines/diariser/diarizen.py`'s
`_prepare_imports`, deliberately from this project's own code rather than by editing the vendored
fork, so the vendored copy stays byte-identical to the source the published figures describe. They
surface strictly one at a time, each only after the previous is fixed, which is why they were
enumerated by running rather than by reading.

## 37. The second diariser's clustering contains an unseeded RNG that never runs, and it costs an hour to find that out

`attic/diarizen/uindosill_engines/_vendor/diarizen/clustering/VBx.py` initialises its variational EM
from a flat Dirichlet prior drawn
from numpy's **global, unseeded** generator:

```python
if gamma is None:
    # initialize gamma from flat Dirichlet prior with
    # concentration parameter alphaQInit
    gamma = np.random.gamma(alphaQInit, size=(X.shape[0], len(pi)))
```

Nothing in `uindosill_engines` seeds that generator — the two parity fixtures build their own
`np.random.default_rng(...)`, which is a separate generator and deliberately does not touch global
state. Read on its own, that says the diariser is nondeterministic.

**It is not, because the branch is dead on this pipeline's path.** Forty lines below, `cluster_vbx`
builds `qinit` deterministically from the AHC assignment and passes it in:

```python
qinit = np.zeros((len(ahc_init), ahc_init.max() + 1))
qinit[range(len(ahc_init)), ahc_init.astype(int)] = 1.0
qinit = qinit if init_smoothing < 0 else softmax(qinit * init_smoothing, axis=1)
gamma, pi, _, _, _ = VBx(fea, Phi, ..., gamma=qinit, ...)
```

`gamma` is never `None`, so `np.random.gamma` never executes. That pipeline was deterministic:
measured 2026-08-26, two unseeded runs of the same build over the same ten-minute stretch differed by
**0 of 300,000 frames**, and four runs all returned 225 turns.

**Whether the shipping pipeline is deterministic has one data point and no reading.**
`pyannote.audio` 4 upstreamed this same VBx implementation, so both the unseeded prior and the
`qinit` that makes it unreachable are plausibly still there — but "plausibly" is not a reading, and
nobody has opened 4.0.7's copy to check. What exists is a repeat: AMI ES2004a run twice on
2026-08-27, in separate processes and either side of a change to the host, produced identical turns
and a DER agreeing in every component. That is consistent with the branch still being dead and does
not demonstrate it; a seeded-versus-unseeded comparison, or reading the installed source, is what
would.

**Why this is worth a gotcha rather than a shrug.** When the ONNX speaker embedder changed the turn
count from 225 to 222, this RNG was the obvious suspect, and ruling it out took two control runs of
ten minutes of audio each — a seeded comparison and an unseeded self-comparison — before anyone read
forty lines further down and found the branch unreachable. Both controls were sound but neither was
necessary: on a deterministic pipeline, *any* difference between two runs that change one component
is that component, and no control is needed to establish it. **Check whether the suspicious code
path executes before designing an experiment around it** — the reading takes a minute and the
experiment took an hour.

The first version of this entry, written the same evening, asserted the clustering was unseeded and
scoped it as a "latent risk"; an adversarial review found the dead branch on 2026-08-27.

## 38. A torch ONNX export writes its weights beside the graph, so a graph that loads here fails there

`torch.onnx.export(..., dynamo=True)` defaults to `external_data=True`. It writes the graph to the
path you named and the *weights* to a sibling `<name>.onnx.data`, and it does so silently — the
export prints nothing about it and the file it reports is the one you asked for.

Everything then works right up until the graph is installed somewhere. Copying `embedding.onnx` on
its own produced a 297 KiB file that a parity check in the export directory had just passed, and
`ort.InferenceSession` refused it with

    FAIL : External data path validation failed for initializer: wrapped.conv1.weight.
    External data path does not exist: "...\onnx\embedding.onnx.data"

The size is the tell and it is easy to miss: a 26 MiB ResNet34 that serialises to 297 KiB has not
been compressed. Note also that the two exporters differ — the TorchScript fallback wrote
`segmentation.onnx` self-contained at 5.6 MiB — so a repository can have one graph of each kind and
only discover it when the smaller one is moved.

`external_data=False` fixes it, but the fix belongs next to a check rather than on its own, because
the failure is silent at the point it is introduced and loud only much later:

```python
sidecar = path.with_suffix(path.suffix + ".data")
if sidecar.exists():
    raise RuntimeError(f"{path.name} was written with external data at {sidecar.name}")
```

`scripts/export-diariser-onnx.py` asserts exactly that after every export, on both exporter routes.

## 39. `torch.vmap` has no ONNX lowering, and the model that uses it is not the model you export

`WeSpeakerResNet34.forward` is two steps — `compute_fbank` then `resnet` — and only the second one
exports. `compute_fbank` runs `torch.vmap(self._fbank)` over the batch, and vmap has no ONNX
lowering at all.

**The useful part is that this is not a defect to work around.** wespeaker's own `infer_onnx.py`
computes fbank outside the graph and feeds features in, so the split the exporter forces is the
split upstream already ships. The ONNX route therefore starts at the ResNet, fbank stays in torch
on the CPU, and the graph takes `(batch, frames, mel_bins)`.

What this does mean is that "export the model" is the wrong instinct for any pipeline with a
featuriser: find the seam upstream's own ONNX path uses, and export from there. Exporting the whole
thing would have failed, and forcing it through would have produced a graph whose FFT was traced at
one batch size.

## 40. An exported LSTM must be swept across batch sizes, because the warning that it might not be is only a warning

The TorchScript exporter emits:

> Exporting a model to ONNX with a batch_size other than 1, with a variable length with LSTM can
> cause an error when running the ONNX model with a different batch size.

It is a warning rather than an error because whether it bites depends on the graph. The segmentation
model here was traced at batch 4 and the pipeline runs `segmentation_batch_size` (32) and then a
final padded chunk at batch 1 — so had it bitten, almost every window of every real recording would
have been affected, and the failure mode is a wrong number rather than an exception.

Sweeping 1, 2, 4, 8, 32 against the torch output settled it in seconds: worst deviation 2.670e-05 on
the CPU provider and 1.907e-05 on WebGPU, flat across batch size. **The sweep is now part of the
export script rather than a thing somebody did once**, and the same applies to any axis the traced
example fixed by accident: the embedding's mask length and its fbank length are independent in the
pipeline because `StatsPool` interpolates one to the other, so they are swept independently too.

## 41. Greedy decoding is not byte-identical across drafting modes or slot batching, so "the same answer faster" is a measurement per model, not a property of the flag

Temperature 0 is deterministic for a fixed graph. Speculative decoding verifies drafted tokens in a
batch, and a server handling four requests at once batches their tokens together, and either
changes which kernels run and in what order — so the argmax can land on a different token where two
logits sit close. Measured on `gemma-4-E4B-it` on the second machine, 2026-09-01: the same 200
transcript lines came back **identical on 193** between a sequential pass and one with four requests
in flight, and one of the seven that differed had dropped a name; the same 1,496-word chunk
rewritten plain, with the MTP head and with `ngram-simple` differed by a few deletions and one or
two substitutions. None of the differences was a new kind of edit, and all of them were words.

The trap was already in the record. The 26B's drafting head was written up on 2026-08-27 as the
same answer faster — every citation still resolved with it, as without — and the same table shows
it wrote a different answer: 16 quotes verified against 17 and 47 citations against 52, in a
session whose own noise-floor paragraph says a changed quote count is a real change in what the
model wrote (`docs/UNPROVEN.md`, *The Ask tab is three times faster*). The 12B's head, 1.27x on
2026-08-28, has the same standing: equivalent on what was checked, not identical. Anything that
pairs a head with a model, or raises `-np` above one, and then claims the output is the same has
to show it on the output — which is why the tidy's contract verifies every line against the spoken
words rather than trusting the model to have copied them.

## 42. A PowerShell harness's `-f` follows the machine's culture, so a summary written on one machine is misread on another

`"{0:F2}%" -f 10.213` is `10.21%` on the desktop and `10,21%` on the second machine, whose Windows
runs in es-PY; `"{0:N0}" -f 5599` is `5,599` on the one and `5.599` on the other. The first
summary.md of the tidy's WER-corpus run, 2026-09-02, carried both — a table reading `10,21%` and
`5.599 / 1.924 / 2.846` — and a reader from the other machine, or a script, takes the second for a
decimal. `summary.json` was untouched, because `ConvertTo-Json` is invariant, which is why the
record was written from the JSON. `measure-der.ps1` had set the thread's culture invariant from
the start; `measure-wer.ps1` and the other harnesses that write run records — `measure-transcribe`,
`measure-second-machine`, `measure-translation-agreement`, `compare-transcripts`, `word-distance` —
do the same from 2026-09-02, before they format anything. The vendoring and packaging scripts
still format in the machine's locale, on purpose: their sizes are read by the person at the
keyboard. The trap is invisible on the machine that has it and on CI, which runs invariant.

## 43. A Marian target token is a vocabulary piece, and a checkpoint that has no such piece translates the token

`>>eng<<` is entry 693 of `opus-mt-tc-bible-big-mul-deu_eng_nld`'s vocabulary, and putting it in
front of a source is how a many-to-one checkpoint is told which of its targets to write; leave it
off and Spanish comes back as fluent German. `staka/fugumt-ja-en` reads one language into one and
has no such piece at all, so the same prefix is tokenised as text — `>`, `>`, `eng`, `<`, `<` —
and translated along with the sentence. Neither mistake is an error anywhere: both decode
fluently. Since 2026-09-04 the sidecar reports whether the loaded vocabulary holds the piece, the
catalogue declares whether the entry should, and a disagreement is refused at load
(`SidecarTranscriptTranslator.ApplyTargetToken`); the seam then marks every source or none
(`TranslationRequest.Build` with a null token). What a `--model-path` checkpoint gets is the
vocabulary's answer alone.

## 44. Banning the pad token leaves beam search a distribution that does not sum to one, and length normalisation runs away with it

A Marian checkpoint starts decoding on its pad token and bans it from being emitted
(`bad_words_ids`). Where the model puts most of its first-step mass on that pad, the mask leaves
every real token at a large negative constant — correctly ordered, but not a probability. Beam
search divides a hypothesis' cumulative score by its length, so the constant is diluted by
generating more tokens, and at beam 6 猫はかわいいです。 decodes through `fugumt-ja-en` as *"The
Cat is slurpy slurp slurb slur slur sl sl s s"*. Greedy decoding was never affected, because greedy
does not normalise by length, and the shipped checkpoint is not either, because its pad scores
−10.8 at that step rather than 0.0. `renormalize_logits=True` in `generate` is the fix, measured
2026-09-04 to be a no-op on the shipped checkpoint and to turn every one of 321 FLEURS sentences
from a collapse into a translation on the other; it is set in the sidecar and in the export
script's smoke, and `docs/UNPROVEN.md` § *FuguMT exports cleanly and decodes correctly only below
beam 5* has the day it was found.

## 45. A Fluent resource key that exists in the shipped assembly can still change nothing, because the theme folds its Color keys into brushes at load

`Theme/Tokens.axaml` overrides the Fluent theme by key, and its own rule is that every key is first
found in `Avalonia.Themes.Fluent.dll`, because an override on a key that does not exist loads
without complaint and changes nothing. Existing is not enough. The scroll bar's
thumb was overridden through `ScrollBarThumbBackgroundColor` on 2026-09-06 — a `Color` key, present
in the assembly, the pattern the accent keys use — and the thumb stayed `#7A7A7A`: the theme
resolves that colour into a brush with `StaticResource` when it loads, so the application's copy
is never consulted, where the accent colours are read dynamically and do take. What the thumb
reads is `ScrollBarPanningThumbBackground`, a brush, and it took at once. The way to tell the two
apart is not the assembly and not the render — the first render was read as changed by eye and had
not — but a test that reads the brush off the control (`ScrollBarTests`), or a runtime probe that
writes a loud colour into `Application.Current.Resources[key]` and watches whether the control
follows it. The same probe is how the hover and pressed keys beside it were found to move nothing
under a pointer in the headless host, which `docs/UNPROVEN.md` records rather than the tokens
claiming otherwise.

## 46. A simulated hover only reaches a control the machine left enabled, so a vendored binary can decide whether a UI test passes

`FieldStateTests.AHoveredFieldKeepsItsGround` moves a pointer onto the Transcribe tab's link box
and reads the ground it keeps under it. That box is bound to `CanAddUrl`, which is
`BundledTools.CanFetchUrls` — whether `yt-dlp.exe` and `deno.exe` are found under
`native/win-x64/tools/` — and a disabled control never takes the pointer. So the assertion held on
the clone that wrote it, where `vendor-tools.ps1` had run, and could not hold anywhere else: green
on the machine, red the first time CI saw it, 2026-09-06, saying only *the pointer did not reach
the field*. It would have failed the release job too, which builds and tests on a fresh Windows
runner before `package-windows.ps1` vendors anything. `MainWindowViewModel` takes a `fetcher:`, and
`FakeMediaUrlFetcher` answers `IsAvailable` without consulting a filesystem, so the box is live
wherever the suite runs. A hover test whose target has a bound `IsEnabled` should assert
`IsEffectivelyEnabled` first — otherwise the failure blames the pointer for a control that was
never alive.

## 47. An exception filter that declines on cancellation does not surface the cancellation — it surfaces whatever the cancelled work died of

`ModelInstaller`'s retry loop caught transient failures `when (IsTransient(exception) &&
!ct.IsCancellationRequested)`. The second half is right about the case it was written for: an
`HttpClient` timeout arrives as an `OperationCanceledException` that nobody asked for and that must
stay retryable, so the caller's own token is what tells the two apart. What it misses is the order
of events when a real cancel lands *during* an attempt. The read fails on its own `IOException`,
the filter runs afterwards, sees the token set, and declines — so the loop does not retry and does
not cancel either: the connection error escapes in place of the cancellation, and a download the
user stopped is reported as one that failed.

A filter is not a place to decide that something else should be thrown. The fix is to catch on
`IsTransient` alone and make `ct.ThrowIfCancellationRequested()` the first line of the handler, so
the caller's cancel leaves as a cancel whatever shape it arrived in, and the timeout path is
untouched because nobody cancelled that token.

**It reads as flakiness, and that is the expensive part.** The test that held this
(`CancellationIsStillCancellationAndNotARetry`) cancels on a 50 ms timer and passes whenever the
token fires during a backoff, which is nearly always — it went 12 for 12 on the maintainer's laptop
while failing a Windows release runner on 2026-09-06, having passed on that same runner twenty
minutes earlier. A test that can only reach the interesting interleaving by luck reports a real
defect as noise. `ACancelThatLandsDuringAReadIsStillACancel` reaches it on purpose: the stream
cancels the token and then throws, so the losing order is the only order, and it fails against the
old filter every time.

## 48. `vpk download github` ignores prereleases, and exits 0 when it has found nothing

This entry records the retired Velopack release workflow.

Velopack's seeding command takes `--pre` — *"Get latest pre-release instead of stable"* — and
without it considers only stable releases. Every release this project publishes is a prerelease,
marked so deliberately, so the release job's seeding step asked a repository holding three releases
for a previous package and was told there were none. That is half the trap. The other half is that
it then **exits 0**: it logs `No releases found`, `Found 0 release(s)` and `No full / applicable
release was found to download. Aborting.`, and returns success. The step guarded itself with
`if ($LASTEXITCODE -ne 0)`, which therefore never fired — not even the `::notice::` it would have
printed — and the job went green having downloaded nothing, on every release from the first to
`v1.0.0-rc.12`. The cost was silent and entirely borne by users: a 754 MB update on the default
channel, about 2 GB on `win-cuda`, where a delta is a fraction of either.

Both halves generalise. **A tool that declines to do its job is not obliged to tell your shell
about it**, so a step whose whole purpose is to fetch something should assert that something
arrived — counting the files is one line and does not depend on anyone else's exit code. And a
flag whose default excludes the only kind of release a project makes will read as working
correctly for as long as nobody looks at the assets. Measured 2026-09-06 against the pinned vpk
1.2.0 on this repository: without `--pre`, 0 releases found and no files written; with it, 3 found
and the download starts.

**Fixing it broke the step downstream, which is the part worth remembering.** The seeded packages
land in the same directory the new ones are built into, so the publish step's
`UindosillDesktop-*-full.nupkg` — right for every release until then, because that directory had
only ever held one version — began matching the *previous* release as well. `v1.0.0-rc.13`
published rc.12's two full packages beside its own, 2,748,837,493 bytes of duplication, on the
first green run after the seed was repaired. A glob over a shared directory is a bet that nothing
else will ever be written there, and repairing an upstream step is exactly the thing that changes
what is written there. The nupkg globs carry the version now.
