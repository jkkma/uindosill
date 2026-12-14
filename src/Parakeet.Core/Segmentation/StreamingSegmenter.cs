using Parakeet.Core.Audio;

namespace Parakeet.Core.Segmentation;

/// <summary>
/// Cuts a stream of mono float32 PCM into segments short enough to decode reliably.
/// </summary>
/// <remarks>
/// <para>
/// Streaming rather than buffer-the-file: three hours of 16 kHz mono float32 is 690 MB, and a
/// desktop app that needs the whole recording resident before it can start is one that dies
/// on the recordings people actually have.
/// </para>
/// <para>
/// The detector is an adaptive energy gate with hysteresis. It has one job — put boundaries
/// in gaps rather than through words — and two rules it never breaks: audio classified as
/// speech is never dropped, and when the cap forces a cut, the cut goes at the quietest
/// frame nearby instead of at an arbitrary sample.
/// </para>
/// <para>
/// TEN-VAD is deliberately not used here: its modified Apache-2.0 licence carries an Agora
/// non-compete clause.
/// </para>
/// </remarks>
public sealed class StreamingSegmenter
{
    private enum State
    {
        Idle,
        Speech,
    }

    private readonly VoiceActivityOptions _options;
    private readonly int _sampleRate;
    private readonly int _frameSamples;
    private readonly int _minSpeechFrames;
    private readonly int _minSilenceFrames;
    private readonly int _onsetGapLimit;
    private readonly int _preRollFrames;
    private readonly int _postRollFrames;
    private readonly int _maxSegmentFrames;
    private readonly int _minSegmentFrames;
    private readonly int _splitSearchFrames;

    private readonly List<float> _buffer = [];
    private readonly List<float> _frameDb = [];
    private readonly float[] _partialFrame;

    private int _partialCount;
    private long _bufferStartSample;
    private long _totalSamples;
    private State _state = State.Idle;
    private int _onsetSpeechFrames;
    private int _onsetFrames;
    private int _silenceRun;
    private int _leadingFrames;
    private bool _lastFrameWasSpeech;
    private int _nextIndex;
    private long _segmentedSamples;
    private long _speechSamples;
    private bool _digitalSilence = true;
    private float _peak;
    private float _noiseFloorDb;
    private long _unsegmentedAudibleSamples;
    private bool _lastEmitReachedBufferEnd;

    /// <summary>The speech detector in place of the gate, or null for the gate.</summary>
    private readonly ISpeechDetectorStream? _detector;

    /// <summary>The detector's decision with hysteresis applied: open at one threshold, closed below another.</summary>
    private bool _detectorSpeaking;

    /// <summary>What the report names when no detector was given.</summary>
    public const string EnergyGateName = "energy gate";

    /// <summary>
    /// What the report names under fixed windows, where neither the gate nor a detector decided
    /// anything: every frame was speech by fiat and the cuts fell at the cap.
    /// </summary>
    public const string FixedWindowsName = "fixed windows";

    /// <summary>
    /// A segmenter over <paramref name="sampleRate"/> audio, cutting on the energy gate — or on
    /// <paramref name="detector"/> where one is given, which is a stream already opened at this rate.
    /// </summary>
    /// <remarks>
    /// The detector replaces the gate's <i>decision</i> and nothing else: the minimum durations, the
    /// padding, the cap and the forced cut at the quietest frame are the segmenter's whatever says
    /// where speech is, and the gate still runs underneath for the report — the peak, the floor and
    /// the audible material nothing decoded are facts about the audio rather than about the
    /// detector. With <see cref="VoiceActivityOptions.Enabled"/> false the detector is ignored along
    /// with the gate: fixed windows are the escape hatch for material no detector handles, and a
    /// detector that says "never speech" must not turn them into "never decode".
    /// </remarks>
    public StreamingSegmenter(int sampleRate, VoiceActivityOptions? options = null, ISpeechDetectorStream? detector = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        _options = options ?? VoiceActivityOptions.Default;
        _options.Validate();
        _sampleRate = sampleRate;
        _detector = _options.Enabled ? detector : null;

        _frameSamples = Math.Max(1, (int)Math.Round(_options.FrameLength.TotalSeconds * sampleRate));
        _partialFrame = new float[_frameSamples];

        _minSpeechFrames = FramesFor(_options.MinSpeechDuration, minimum: 1);
        _minSilenceFrames = FramesFor(_options.MinSilenceDuration, minimum: 1);
        _onsetGapLimit = Math.Min(_minSpeechFrames, _minSilenceFrames);
        _preRollFrames = FramesFor(_options.PaddingBefore, minimum: 0);
        _postRollFrames = FramesFor(_options.PaddingAfter, minimum: 0);
        // Round down so the final whole frame cannot extend a decode past the cap.
        _maxSegmentFrames = Math.Max(2, (int)Math.Floor(_options.MaxSegmentLength.TotalSeconds * sampleRate / _frameSamples));
        _minSegmentFrames = FramesFor(_options.MinSegmentLength, minimum: 1);
        _splitSearchFrames = Math.Clamp(FramesFor(_options.ForcedSplitSearchWindow, minimum: 1), 1, _maxSegmentFrames - 1);

        // Start from "quiet room" and adapt upward, never from the first frame. Seeding from the
        // first frame means a recording that opens on speech teaches the detector that speech is
        // the noise floor, and the file comes back empty. Seeded one margin *below* the absolute
        // line rather than on it, so that the gate opens at the line: seeded on it, the opening
        // threshold was line plus margin — −47 dBFS with the defaults — and quiet speech sat under
        // it until a sub-floor pause let the floor fall. Until 2026-08-22 that lost the first ten
        // seconds of a −45.6 dBFS tone with no warning.
        _noiseFloorDb = _options.AbsoluteThresholdDb - _options.SpeechMarginDb;
    }

    /// <summary>Audio in frames classified as speech by the detector or energy gate.</summary>
    public TimeSpan SpeechDuration => AudioMath.SamplesToTime(_speechSamples, _sampleRate);

    /// <summary>Running estimate of the noise floor, in dBFS.</summary>
    public float NoiseFloorDb => _noiseFloorDb;

    /// <summary>
    /// Feeds a block of samples and appends any segments it completed to
    /// <paramref name="completed"/>. Block sizes need not align to frames.
    /// </summary>
    public void Push(ReadOnlySpan<float> block, List<AudioSegment> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);

        _totalSamples += block.Length;
        TrackLevels(block);

        var offset = 0;
        while (offset < block.Length)
        {
            var take = Math.Min(_frameSamples - _partialCount, block.Length - offset);
            block.Slice(offset, take).CopyTo(_partialFrame.AsSpan(_partialCount));
            _partialCount += take;
            offset += take;

            if (_partialCount == _frameSamples)
            {
                ProcessFrame(_partialFrame, _partialCount, completed);
                _partialCount = 0;
            }
        }
    }

    /// <summary>
    /// Ends the stream, emitting whatever is still open. A short utterance that ends at
    /// end-of-file is emitted here even though it never satisfied the silence rule.
    /// </summary>
    public void Flush(List<AudioSegment> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);

        var emittedBefore = completed.Count;
        var padding = 0;

        if (_partialCount > 0)
        {
            // Zero-pad the tail to a whole frame so its energy is measured on the same basis
            // as every other frame rather than exaggerated by a short window.
            padding = _frameSamples - _partialCount;
            Array.Clear(_partialFrame, _partialCount, padding);
            ProcessFrame(_partialFrame, _partialCount, completed);
            _partialCount = 0;
        }

        var hasOpenSpeech = _state == State.Speech && (!_options.Enabled || _silenceRun < _frameDb.Count);
        if (hasOpenSpeech || (_onsetSpeechFrames > 0 && _lastFrameWasSpeech))
        {
            // A short final utterance may still be waiting for the onset threshold.
            if (_state == State.Idle)
            {
                TrimOnsetPreRoll();
            }
            SplitAtCap(completed);

            // In fixed-window mode this branch always holds — every frame is speech by fiat —
            // and the flag says so rather than claiming a detection nothing made.
            EmitFrames(_frameDb.Count, completed, speechDetected: _options.Enabled);
        }

        // The padding above is measurement scaffolding, not audio. Left in place it makes the
        // final segment end after the file does — a transcript whose last timestamp is past the
        // end of the media, and a subtitle cue a player has nowhere to show. Trimmed only from a
        // segment that actually holds it: the silence rule can close a segment short of the
        // buffer's end inside the padded frame's own processing, and until 2026-08-22 that segment
        // lost its last samples to padding it never contained — 24 ms early in the reproduction,
        // with the segmented-audio figure under-counted by the same.
        if (padding > 0 && completed.Count > emittedBefore && _lastEmitReachedBufferEnd)
        {
            var last = completed[^1];
            var real = last.Samples.Length - padding;

            if (real > 0)
            {
                completed[^1] = new AudioSegment
                {
                    Index = last.Index,
                    SampleRate = last.SampleRate,
                    Start = last.Start,
                    Samples = last.Samples[..real],
                    SpeechDetected = last.SpeechDetected,
                };

                _segmentedSamples -= padding;
            }
        }

        // Whatever is still buffered was never in a segment and never will be — the pre-roll an
        // onset never came for. Dropped through the counting path, so the report's figure for
        // audible-but-unsegmented material covers the whole file.
        DropFront(_frameDb.Count);

        _state = State.Idle;
        _onsetSpeechFrames = 0;
        _onsetFrames = 0;
        _silenceRun = 0;
        _leadingFrames = 0;
    }

    public SegmentationReport CreateReport() => new()
    {
        SpeechDetector = !_options.Enabled ? FixedWindowsName : _detector?.Name ?? EnergyGateName,
        SegmentCount = _nextIndex,
        TotalAudio = AudioMath.SamplesToTime(_totalSamples, _sampleRate),
        SegmentedAudio = AudioMath.SamplesToTime(_segmentedSamples, _sampleRate),
        SpeechAudio = SpeechDuration,
        UnsegmentedAudibleAudio = AudioMath.SamplesToTime(_unsegmentedAudibleSamples, _sampleRate),
        AudibleThresholdDb = _options.AbsoluteThresholdDb,
        IsDigitalSilence = _digitalSilence,
        PeakDb = AudioMath.ToDecibels(_peak),
        NoiseFloorDb = _noiseFloorDb,
    };

    private int FramesFor(TimeSpan duration, int minimum) =>
        Math.Max(minimum, (int)Math.Round(duration.TotalSeconds * _sampleRate / _frameSamples));

    private void TrackLevels(ReadOnlySpan<float> block)
    {
        foreach (var sample in block)
        {
            if (sample != 0f)
            {
                _digitalSilence = false;
            }

            var magnitude = Math.Abs(sample);
            if (magnitude > _peak)
            {
                _peak = magnitude;
            }
        }
    }

    private void ProcessFrame(ReadOnlySpan<float> frame, int realSamples, List<AudioSegment> completed)
    {
        var db = AudioMath.RmsDecibels(frame);

        // The gate runs even in fixed-window mode so the report still describes the audio
        // honestly — the mode changes what is decoded, not what was measured.
        var aboveThreshold = UpdateGate(db);

        // The detector's answer, with hysteresis: open at one threshold, closed only below a lower
        // one, and a probability between them leaves the state where it was. When a detector is
        // enabled, ask it every frame so its context and state run over the whole recording.
        if (_detector is not null)
        {
            var probability = _detector.Push(frame);
            if (probability >= _options.SpeechProbability)
            {
                _detectorSpeaking = true;
            }
            else if (probability < _options.SilenceProbability)
            {
                _detectorSpeaking = false;
            }
        }

        var detected = _detector is null ? aboveThreshold : _detectorSpeaking;
        var isSpeech = !_options.Enabled || detected;
        _lastFrameWasSpeech = isSpeech;

        // Report actual speech samples even when the final decision used a zero-padded frame.
        if (detected)
        {
            _speechSamples += realSamples;
        }

        _buffer.AddRange(frame);
        _frameDb.Add(db);

        if (_state == State.Idle)
        {
            ProcessIdleFrame(isSpeech);
        }
        else
        {
            ProcessSpeechFrame(isSpeech, completed);
        }

        if (_state == State.Speech)
        {
            SplitAtCap(completed);
        }
    }

    /// <summary>
    /// Updates the adaptive noise floor and answers whether this frame is speech. The floor
    /// falls quickly and rises slowly, so a passage of quiet does not drag the threshold up
    /// behind it and swallow the speech that follows.
    /// </summary>
    private bool UpdateGate(float db)
    {
        if (db < _noiseFloorDb)
        {
            _noiseFloorDb = (0.90f * _noiseFloorDb) + (0.10f * db);
        }
        else
        {
            _noiseFloorDb = (0.995f * _noiseFloorDb) + (0.005f * db);
        }

        // The floor may not climb high enough to hide speech behind it. Without this clamp a
        // sustained loud passage drags the threshold up over the following speech.
        var ceiling = _options.AbsoluteSpeechDb - _options.SpeechMarginDb;
        if (_noiseFloorDb > ceiling)
        {
            _noiseFloorDb = ceiling;
        }

        var threshold = Math.Max(_noiseFloorDb + _options.SpeechMarginDb, _options.AbsoluteThresholdDb);
        return db >= threshold;
    }

    private void ProcessIdleFrame(bool isSpeech)
    {
        if (isSpeech)
        {
            _onsetSpeechFrames++;
            _onsetFrames++;
            if (_onsetSpeechFrames >= _minSpeechFrames)
            {
                TrimOnsetPreRoll();
                _state = State.Speech;
                _onsetSpeechFrames = 0;
                _onsetFrames = 0;
                _silenceRun = 0;
            }

            return;
        }

        // A neural score can briefly dip within a word. Count only positive frames toward
        // the minimum and bound the total gaps so isolated events never build up over time.
        if (_detector is not null && _onsetSpeechFrames > 0)
        {
            _onsetFrames++;
            if (_onsetFrames - _onsetSpeechFrames < _onsetGapLimit)
            {
                return;
            }
        }

        _onsetSpeechFrames = 0;
        _onsetFrames = 0;

        // Idle: retain only enough tail to serve as pre-roll for a future onset.
        var retain = _preRollFrames + _minSpeechFrames;
        if (_frameDb.Count > retain)
        {
            DropFront(_frameDb.Count - retain);
        }
    }

    private void TrimOnsetPreRoll()
    {
        var onsetFrame = _frameDb.Count - _onsetFrames;
        // Reserve space for detected speech even when a short cap cannot fit the usual pre-roll.
        _leadingFrames = Math.Min(onsetFrame, Math.Min(_preRollFrames, _maxSegmentFrames - 1));
        DropFront(onsetFrame - _leadingFrames);
    }

    private void ProcessSpeechFrame(bool isSpeech, List<AudioSegment> completed)
    {
        if (isSpeech)
        {
            _silenceRun = 0;
        }
        else
        {
            _silenceRun++;
        }

        var atCap = _frameDb.Count >= _maxSegmentFrames;
        // A caller can set a cap shorter than the silence threshold. In that case an
        // entirely silent remainder would otherwise be cut repeatedly before it could close.
        if (_silenceRun >= _minSilenceFrames || (atCap && _silenceRun == _frameDb.Count))
        {
            var offsetFrame = _frameDb.Count - _silenceRun;
            var endFrame = Math.Min(_frameDb.Count, offsetFrame + _postRollFrames);

            // Keep a short utterance for the next onset while there is room. At the cap, close
            // it at its padded end instead of forcing a cut into the silence. If a previous cap
            // cut already emitted every speech frame, wait idle for the next onset.
            if (offsetFrame == 0 || endFrame >= _minSegmentFrames || atCap)
            {
                if (offsetFrame > 0)
                {
                    EmitFrames(endFrame, completed, speechDetected: true);
                }
                _state = State.Idle;
                _onsetSpeechFrames = 0;
                _silenceRun = 0;
            }
        }
    }

    private void SplitAtCap(List<AudioSegment> completed)
    {
        // Onset and pre-roll can already span several short windows when the gate opens.
        while (_frameDb.Count >= _maxSegmentFrames)
        {
            // The quietest frame can sit inside the pre-roll. Make the first cut include
            // detected speech so the decoder never receives a clip made from only that padding.
            var searchStart = Math.Max(_maxSegmentFrames - _splitSearchFrames, _leadingFrames);
            var cut = FindQuietestFrame(searchStart, _maxSegmentFrames);

            // A cap cut mid-utterance is still detected speech — the clock placed the cut, the
            // detector affirmed the content — so the flag follows the mode, not the cut: in
            // fixed-window mode, where every segment but the flush's tail lands here and speech
            // is by fiat, it is false, which is the distinction the property documents.
            EmitFrames(cut + 1, completed, speechDetected: _options.Enabled);

            // Still mid-utterance; the remaining tail carries whatever silence run it had.
            _silenceRun = Math.Min(_silenceRun, _frameDb.Count);
        }
    }

    /// <summary>Index of the lowest-energy frame in [from, to), clamped to a valid range.</summary>
    private int FindQuietestFrame(int from, int to)
    {
        from = Math.Clamp(from, 1, Math.Max(1, _frameDb.Count - 1));
        to = Math.Clamp(to, from + 1, _frameDb.Count);

        var best = from;
        var bestDb = float.MaxValue;
        for (var i = from; i < to; i++)
        {
            if (_frameDb[i] < bestDb)
            {
                bestDb = _frameDb[i];
                best = i;
            }
        }

        return best;
    }

    private void EmitFrames(int frameCount, List<AudioSegment> completed, bool speechDetected)
    {
        frameCount = Math.Clamp(frameCount, 0, _frameDb.Count);
        if (frameCount == 0)
        {
            return;
        }

        var sampleCount = Math.Min(frameCount * _frameSamples, _buffer.Count);
        if (sampleCount == 0)
        {
            return;
        }

        var samples = new float[sampleCount];
        _buffer.CopyTo(0, samples, 0, sampleCount);

        completed.Add(new AudioSegment
        {
            Index = _nextIndex++,
            SampleRate = _sampleRate,
            Start = AudioMath.SamplesToTime(_bufferStartSample, _sampleRate),
            Samples = samples,
            SpeechDetected = speechDetected,
        });

        _segmentedSamples += sampleCount;
        _leadingFrames = 0;
        _lastEmitReachedBufferEnd = frameCount == _frameDb.Count;
        TrimFront(frameCount);
    }

    /// <summary>
    /// Drops frames that will never be in a segment — the idle stretch behind a pre-roll window,
    /// the frames before an onset's pre-roll — and counts the audible ones as it goes: a frame
    /// above the absolute line that the adaptive gate kept out is material an energy detector
    /// cannot tell from quiet speech, and the report owes a number for it rather than silence.
    /// </summary>
    private void DropFront(int frameCount)
    {
        frameCount = Math.Clamp(frameCount, 0, _frameDb.Count);
        for (var i = 0; i < frameCount; i++)
        {
            if (_frameDb[i] >= _options.AbsoluteThresholdDb)
            {
                var frameStart = _bufferStartSample + (long)i * _frameSamples;
                _unsegmentedAudibleSamples += Math.Clamp(_totalSamples - frameStart, 0, _frameSamples);
            }
        }

        TrimFront(frameCount);
    }

    private void TrimFront(int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        frameCount = Math.Min(frameCount, _frameDb.Count);
        var sampleCount = Math.Min(frameCount * _frameSamples, _buffer.Count);

        _buffer.RemoveRange(0, sampleCount);
        _frameDb.RemoveRange(0, frameCount);
        _bufferStartSample += sampleCount;
    }
}
