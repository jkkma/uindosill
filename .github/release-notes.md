## Uindosill 1.0

Local speech-to-text for 64-bit Windows, with audio and video playback beside the transcript.

- Transcribe European languages or install the optional Japanese recogniser, then export text,
  Markdown, subtitles or timestamped JSON.
- Paste a recording's link to download its audio and queue it for transcription.
- Add optional speaker labels and an English translation beside the spoken transcript.
- Ask questions about a recording and follow citations back to the relevant moment.
- Optionally tidy fillers and false starts into a separate copy, with each edit checked against
  the spoken words.

Ask answers can still omit topics or misstate details. Timestamps help check an answer and do
not guarantee its accuracy.

## Which file do I want?

**Most people: `UindosillDesktop-win-Setup.exe`.** The desktop application, carrying the CPU and
Vulkan backends and the bundled Python inside it. Vulkan covers AMD, Intel and NVIDIA cards alike,
so this is the right download unless you specifically want CUDA.

**`UindosillDesktop-win-cuda-Setup.exe`** is the same application with NVIDIA's CUDA runtime added,
which makes it roughly a gigabyte larger. Take it only on an NVIDIA card. Whichever you install,
the application remembers which flavour it came from and keeps updating from that one, so a CUDA
install is never quietly moved onto the default build.

**Both are unsigned**, so Windows will warn you about an unknown publisher and you will have to
click through it. That is a decision recorded in `docs/PHASES.md` rather than an oversight: v1.0
ships without a signing identity.

Only 64-bit Windows gets an installer. There is no ARM64 build, because upstream publishes no ARM64
speech-recognition binary and an installer that cannot transcribe is worse than none.

## Upgrading from a Velopack installation

Uindosill now uses Inno Setup for both Windows installers.
Download the installer for your existing flavour. Close Uindosill and uninstall the old copy in
Windows Settings. Choose **No** if asked to delete downloaded models. Then run the new installer.
Subsequent updates download and verify the full installer for your flavour from GitHub Releases.

## Using it from the command line

**`uindosill-cli-win-x64.zip`** is the command-line tool. It is deliberately not inside either
installer, so unzip it wherever you like and put it on your PATH yourself.

**`uindosill-python-win-x64.zip` is for command-line users only.** Both installers already carry
this interpreter inside themselves, so you need this one only if you are using the CLI, and only if
you want `uindosill diarise` or `transcribe --translate` to work. Unzip it into
`%LOCALAPPDATA%\Uindosill` so that a `python` folder sits directly inside. Without it those two
verbs refuse to run and say why; everything else in the CLI works without it.

## Optional: NVIDIA acceleration for speaker labelling

**You do not download this yourself.** The CUDA build of PyTorch is a separate download of about
1.8 GB that the application manages for you: every part is checked against the digest the
application pins, and a connection that drops resumes where it stopped instead of starting again.
It travels as four numbered parts because a single 1.8 GB asset leaves too little room under
GitHub's 2 GiB per-file limit, and the application knows which release carries them — not
necessarily this page.

The CUDA flavour sets this up by itself: on a machine whose driver actually reports CUDA, the
launch starts the download, visible in a strip above the tabs. Pressing **Stop** there is
remembered, and no later launch starts it again; closing the application instead merely pauses
it, and the next launch carries on. The default flavour never starts it by itself.

The manual path on either flavour — and the way back after a Stop — is the **Set up graphics
acceleration** button on **Settings, General**, offered only on a machine whose driver reports
CUDA.

## What is inside, and what still has to be downloaded

Speech detection ships **inside** both installers, 2.2 MiB of it, so that option works the moment
you first open the application.

The other models are downloads from the **Models** tab:

- **European speech recognition**, 1.34 GiB, and **European-to-English translation**, 1.34 GiB.
  Either one alone would put a release asset past GitHub's 2 GiB limit, which is the whole reason
  they are not bundled.
- **Japanese speech recognition** and **Japanese-to-English translation** are separate choices;
  installing a European model does not add Japanese support.
- **Speaker labelling**, 31 MiB, which additionally needs a free Hugging Face account and an
  accepted user agreement, because the weights are gated. That option stays inactive until you
  fetch it.
- **Answering questions** and **cleaning up transcripts** use optional Gemma models, also
  downloaded separately.

Everything you download lives in `%LOCALAPPDATA%\Uindosill`, outside the application folder, so
updating and reinstalling never touch it. Uninstalling asks you first, naming the size and the
folder, and keeps the files unless you explicitly answer Yes.

## Files you should ignore

`release-verification.json` records the release files' byte counts, digests and source commit.

`uindosill-python-cuda-win-x64.zip.001` to `.004` and `manifest.json`, when they appear here, are
the CUDA pack described above — also fetched by the application, never by hand.

---

The `mpv-dev-*.7z` and `VulkanRT-*-Components.zip` archives preserve verified player build inputs.
They are for rebuilding, and are not needed to install the application.
`source-provenance-evidence.zip` preserves partial source revision and build-log evidence;
complete exact dependency-source reconstruction remains unproven. It is not a complete
corresponding-source archive.
