## What's new in 1.1.1

- Get a warning when a recording is cut short or damaged. Uindosill keeps the transcript of the part
  it could read, and the command line returns exit code 3.
- Transcribe Ogg recordings with Opus audio (`.ogg`, `.oga`, `.opus`) in the desktop app and the
  command-line tool.
- Confirm before closing, clearing the queue, running a recording again or restarting for an update
  would discard unexported transcripts or speaker names. Cancelling a new run keeps the previous
  completed transcript.
- Number speakers in the order they first appear, and mark speech without a reliable speaker as
  **Unknown speaker** in the transcript, text, Markdown and subtitles.
- Let Nemotron recheck some long recordings that fill all eight speaker slots. It can separate more
  voices, but may still split or merge them. Set the speaker count to eight or fewer to skip this.
- Cancel a link download, and paste the same link again without downloading or queuing it twice.
- Replay a recording reliably after it reaches the end.
- Check Ask citations and summary claims more strictly against the transcript.
- Keep every word in subtitle cues, and keep the original text and word timings in the English version
  of a transcript already identified as English.
- On the command line, refuse outputs that would overwrite each other or an input file, and refuse a
  `--max-segment` value outside the supported range instead of adjusting it silently.
- Recover or repeat an uninstall that was interrupted.

Transcription accuracy, speaker accuracy and GPU speed were not measured again for this release.

---

## Uindosill 1.1

Local speech-to-text for 64-bit Windows, with audio and video playback beside the transcript.

- Transcribe locally in 14 languages with Cohere Transcribe 2, then export text, Markdown,
  subtitles or timestamped JSON.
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
click through it to continue.

The Windows installers are for x64 PCs.

## Upgrading and downloading Cohere Transcribe 2

**v1.0.3 and later** already use Inno Setup. Update from the **Updates** tab or run the new installer for
your existing standard or CUDA flavour.

An update needs room on the installation drive for a second unpacked copy of the application plus
64 MiB. Setup restores replaced files if the swap fails. Silent uninstall preserves user data.

**v1.0.2 and earlier** use Velopack. Download the installer above for your existing flavour. Close
Uindosill, uninstall the old copy in Windows Settings and choose **No** if asked to delete
downloaded models. Then run the new installer. Subsequent updates use the installer for your
flavour from GitHub Releases.

After upgrading from Parakeet, open **Models** and download **Cohere Transcribe 2 Q8_0** (2.19 GiB)
before transcribing. The download starts when you request it. **Models** labels retired speech files
and lets you remove them individually. For the CLI, run
`uindosill models download cohere-transcribe-2.0-q8_0`.

The **Updates** tab reports interrupted or failed setup attempts, can retry with a previously verified
installer, and offers to repair incomplete installations.

## Using it from the command line

**`uindosill-cli-win-x64.zip`** is the command-line tool. It is deliberately not inside either
installer, so unzip it wherever you like and put it on your PATH yourself.

**`uindosill-python-win-x64.zip`** is for CLI users who want pyannote speaker labels or English
translation. Unzip it into `%LOCALAPPDATA%\Uindosill` so a `python` folder sits directly inside.
Both desktop installers include Python. CLI transcription and Nemotron 3 speaker labelling can run
without Python.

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

- **Cohere Transcribe 2 Q8_0 speech recognition** (2.19 GiB) covers Arabic, Dutch, English, French,
  German, Greek, Italian, Japanese, Korean, Mandarin Chinese, Polish, Portuguese, Spanish and
  Vietnamese.
- **English translation** uses separate weights. Choose the translation model for your source language.
- **Speaker labelling** uses Nemotron 3 Diarization Q8_0 or pyannote. Nemotron is a public download.
  Pyannote requires a Hugging Face account, an accepted user agreement and a token.
- **Answering questions** and **cleaning up transcripts** use optional Gemma models, also
  downloaded separately.

The desktop app and CLI share downloads in `%LOCALAPPDATA%\Uindosill`. Updates and reinstalls keep
them. Interactive uninstall offers separate choices for verified downloads, preferences and the saved
Hugging Face token, with **No** selected by default. Keep downloads if you use the CLI. Manually
added files outside verified download paths and unpacked runtimes stay in that folder.

## Release verification files

`release-verification.json` records the release files' byte counts, digests and source commit.

If this release includes `uindosill-python-cuda-win-x64.zip.001` to `.004` and `manifest.json`,
Uindosill fetches those files when setting up NVIDIA acceleration for pyannote.
