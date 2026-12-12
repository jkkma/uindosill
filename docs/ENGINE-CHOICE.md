# Local speech recognition with Cohere Transcribe 2

The app, `transcribe` and `bench` use the full [Cohere Transcribe 2](https://huggingface.co/CohereLabs/cohere-transcribe-2.0)
model. Its Q8_0 GGUF runs through [transcribe.cpp v0.6.0](https://github.com/handy-computer/transcribe.cpp/releases/tag/v0.6.0).
That release supports the `cohere_v2` architecture, word alignment, language prompts,
batched clips and cooperative cancellation through one C interface. It lets ASR remain
offline on CPU and keeps Vulkan and CUDA available without a Python or HTTP dependency.

## What changes for a user

- Download [the Q8_0 weights](MODELS.md) once. Older files remain on disk.
- The same model covers all 14 supported languages, including Japanese. Automatic detection
  transcribes without a language label. A known language helps on short utterances and
  lets the app choose an English translator when one is available.
- The decoder requests verbatim speech so the optional cleanup pass can preserve the original.
  The batch API returns word boundaries without calibrated word confidence. If joining the
  aligned words changes the text, the segment retains its full text and timing.
- The Q8_0 download is 2.19 GiB. The runtime also needs memory for working buffers.

See [architecture](ARCHITECTURE.md#the-interop-layer) for ownership, [native binaries](NATIVE-BINARIES.md)
for installation, and [verification limits](UNPROVEN.md) for the scope of testing.
