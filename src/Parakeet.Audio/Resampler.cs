using System.Runtime.CompilerServices;

namespace Parakeet.Audio;

/// <summary>
/// Converts an arbitrary sample rate to the 16 kHz the model was trained at, with a windowed-sinc
/// filter that band-limits before it decimates.
/// </summary>
/// <remarks>
/// <para>
/// Cohere Transcribe 2 expects mono PCM at 16 kHz. Resample each bounded segment before
/// batching it, keeping the original rate for segmentation and the recording timeline.
/// </para>
/// <para>
/// The filter is a Blackman-windowed sinc with 32 zero crossings either side of the cutoff, which
/// is at the lower of the two Nyquist frequencies. Note what that means when downsampling: the
/// cutoff moves down by the ratio, so the kernel stretches by it, and the tap count per output
/// grows with it — <c>64 x ratio</c>, so 193 taps for 48 kHz and 771 for 192 kHz, not a fixed 64.
/// </para>
/// <para>
/// <b>The kernel is tabulated, and that is what makes this usable on a long recording.</b> Until
/// 2026-08-23 <see cref="Kernel"/> was evaluated per tap per output sample — a sine and two cosines
/// each time — which at 48 kHz is about 9.3 million transcendental calls per second of audio.
/// Measured on the desktop it ran at <b>25.7x realtime</b>; tabulated it runs at <b>722x</b>, and
/// 44.1 kHz at 784x. The old remark called a tabulated kernel the answer "if a very high input rate
/// ever matters"; 48 kHz is not a high rate, and it mattered.
/// </para>
/// <para>
/// <b>Those two figures are from a Windows desktop, and Linux had a cost of its own.</b> Measured
/// 2026-12-29 on a Ryzen AI 9 365 under Linux, the same code ran at about 150x at 48 kHz, with the
/// JIT storing and reloading the running sum on every tap. Summing four outputs at a time, in a
/// method of its own and over samples already widened to double, runs at about 1,100x there. The
/// samples are the same bits: see <see cref="EmitInterleaved"/> for why they have to be. The
/// Windows figure has not been taken again.
/// </para>
/// <para>
/// <b>This was most of what a diarisation cost, which nobody had noticed because the two were
/// timed together.</b> On <c>csb384-8438.m4a</c> (10 min) the labelling pass reported 25.3 s and
/// 24x realtime; after this change the same file reports <b>3.3 s and 183x</b>, with identical
/// turns. So roughly nine tenths of what looked like the diariser was this filter, and the model's
/// own speed — the thing every earlier sentence about "the diariser runs at Nx" was describing —
/// was never measured apart from it. It also hid the GPU: CPU against WebGPU was 37.0 s to 25.3 s,
/// a ratio of 1.5x that says the provider barely mattered, and is 10.6 s to 3.2 s once the shared
/// bottleneck is gone.
/// </para>
/// <para>
/// <b>It is a phase table rather than an interpolated one, so nothing is approximated.</b> Every
/// sample rate is a rational multiple of 16 kHz. Reduce <c>source/target</c> to <c>A/B</c> and
/// output <c>n</c> sits at input position <c>n*A/B</c>, whose fractional part depends only on
/// <c>n mod B</c> — one phase for 48 kHz (where every output lands exactly on an input sample), 160
/// for 44.1 kHz. Each phase's taps are computed once with the same <see cref="Kernel"/> and reused,
/// so a tap value here is a value that function returned, not an interpolation between two of them.
/// </para>
/// <para>
/// <b>What that does and does not preserve.</b> For an integer ratio the phase is zero and the
/// centre is an exact integer either way, so the output is bit-identical to the untabulated
/// version — pinned by test. For a non-integer ratio it is not: the centre now comes from exact
/// integer arithmetic on <c>A</c> and <c>B</c> rather than from <c>n * ratio</c> accumulating
/// rounding in a double, which is the more accurate of the two and differs from the old result in
/// the last bits. That difference is measured rather than asserted — see <c>docs/UNPROVEN.md</c>.
/// </para>
/// </remarks>
public sealed class Resampler
{
    /// <summary>Zero crossings of the sinc kept either side of each output sample.</summary>
    private const int HalfWidth = 32;

    /// <summary>
    /// Above this many phases the table is not built and the kernel is evaluated per tap, as it
    /// always was.
    /// </summary>
    /// <remarks>
    /// The phase count is the reduced denominator, so it is 1 for 48 kHz and 160 for 44.1 kHz —
    /// but a rate coprime with 16000, which a deliberately odd file could carry, makes it 16000 and
    /// the table tens of megabytes. Falling back keeps the memory bounded and costs only the speed
    /// this class had before, on inputs nobody has.
    /// </remarks>
    private const int MaximumPhases = 4096;

    /// <summary>The most input taken into the history before the outputs it completes are emitted.</summary>
    private const int SliceSamples = 16 * 1024;

    /// <summary>How many consecutive outputs <see cref="EmitInterleaved"/> sums side by side.</summary>
    private const int Lanes = 4;

    private readonly double _ratio;
    private readonly double _cutoff;
    private readonly double _taps;

    /// <summary>Numerator and denominator of <c>source/target</c>, reduced.</summary>
    private readonly long _numerator;
    private readonly long _phases;

    /// <summary>The tabulated kernel, by phase. Null when tabulation is off.</summary>
    private readonly Phase[]? _table;

    /// <summary>
    /// The input still in reach of an output, widened once as it arrives.
    /// </summary>
    /// <remarks>
    /// Every sample is under about 64 taps, and widening it at each of them is not free: x64's scalar
    /// conversion leaves the rest of its destination register as it was, so it waits for whatever
    /// last wrote that register, and sums that share nothing else wait for each other when the JIT
    /// gives them one scratch register. Float to double is exact, so doing it earlier changes no
    /// sample.
    /// </remarks>
    private double[] _history = [];
    private int _historyCount;
    private long _historyBase;
    private long _outputIndex;
    private bool _completed;

    public Resampler(int sourceRate, int targetRate = 16000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetRate, 1);

        _ratio = sourceRate / (double)targetRate;

        // Downsampling has to cut at the *output's* Nyquist or the discarded band aliases into
        // speech; upsampling cuts at the input's, because there is nothing above it to keep.
        _cutoff = Math.Min(1.0, 1.0 / _ratio);
        _taps = HalfWidth / _cutoff;

        var divisor = Gcd(sourceRate, targetRate);
        _numerator = sourceRate / divisor;
        _phases = targetRate / divisor;

        if (IsIdentity || _phases > MaximumPhases)
        {
            return;
        }

        _table = new Phase[_phases];

        for (var phase = 0; phase < _table.Length; phase++)
        {
            // Integer arithmetic, so the fractional part is the exact rational one rather than
            // whatever a double multiply accumulated by output n.
            var position = phase * _numerator;
            var fraction = (position % _phases) / (double)_phases;

            // The same window Emit derives from the centre: i runs over [ceil(c - taps),
            // floor(c + taps)], so k = centreInt - i runs over [-floor(f + taps), floor(taps - f)].
            var lowest = -(long)Math.Floor(fraction + _taps);
            var highest = (long)Math.Floor(_taps - fraction);

            // Stored in the order the input is walked, which is k downwards.
            var taps = new double[highest - lowest + 1];
            for (var index = 0; index < taps.Length; index++)
            {
                taps[index] = Kernel(highest - index + fraction);
            }

            _table[phase] = new Phase(position / _phases, fraction, highest, taps);
        }
    }

    /// <summary>
    /// One phase of the kernel: the whole and fractional parts of <c>p*A/B</c>, how far before the
    /// centre its first tap reaches, and the taps from the earliest input sample to the latest.
    /// </summary>
    private readonly record struct Phase(long Whole, double Fraction, long Reach, double[] Taps);

    private static int Gcd(int left, int right)
    {
        while (right != 0)
        {
            (left, right) = (right, left % right);
        }

        return left;
    }

    /// <summary>True when the rates match and the samples can pass straight through.</summary>
    public bool IsIdentity => _ratio == 1.0;

    /// <summary>
    /// How many distinct phases the tabulated kernel holds, or 0 when it is evaluated per tap.
    /// </summary>
    /// <remarks>Exposed so a test can assert which of the two paths a given rate takes.</remarks>
    public int TabulatedPhases => _table?.Length ?? 0;

    /// <summary>Adds source samples and appends whatever output they complete to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<float> block, List<float> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (IsIdentity)
        {
            foreach (var sample in block)
            {
                output.Add(sample);
            }

            return;
        }

        // In slices, so that a caller handing over a whole segment does not have all of it held a
        // second time. How the input is divided is not allowed to change the output.
        while (!block.IsEmpty)
        {
            var slice = block[..Math.Min(block.Length, SliceSamples)];
            Append(slice);
            Emit(output, flush: false);
            block = block[slice.Length..];
        }
    }

    /// <summary>Declares the input finished and emits the tail, which needs no future samples.</summary>
    public void Complete(List<float> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _completed = true;
        if (!IsIdentity)
        {
            Emit(output, flush: true);
        }
    }

    private void Append(ReadOnlySpan<float> block)
    {
        if (_historyCount + block.Length > _history.Length)
        {
            Array.Resize(ref _history, Math.Max(_historyCount + block.Length, Math.Max(1024, _history.Length * 2)));
        }

        var arrived = _history.AsSpan(_historyCount, block.Length);
        for (var i = 0; i < block.Length; i++)
        {
            arrived[i] = block[i];
        }

        _historyCount += block.Length;
    }

    /// <summary>
    /// Where output <paramref name="index"/> sits in the input, split into an exact integer and a
    /// fraction below one.
    /// </summary>
    /// <remarks>
    /// <c>n = q*B + p</c>, so the position is <c>q*A + p*A/B</c> — the first term exact, the second
    /// one of <c>B</c> values that depend only on the phase. Without a table it falls back to the
    /// double multiply this class always used.
    /// </remarks>
    private void Centre(long index, out long whole, out double fraction, out int phase)
    {
        if (_table is null)
        {
            var centre = index * _ratio;
            whole = (long)Math.Floor(centre);
            fraction = centre - whole;
            phase = -1;
            return;
        }

        phase = (int)(index % _phases);
        ref readonly var entry = ref _table[phase];
        whole = ((index / _phases) * _numerator) + entry.Whole;
        fraction = entry.Fraction;
    }

    private void Emit(List<float> output, bool flush)
    {
        var lastAvailable = _historyBase + _historyCount - 1;

        if (_table is not null)
        {
            EmitInterleaved(_table, output, lastAvailable);
        }

        while (true)
        {
            Centre(_outputIndex, out var centreWhole, out var centreFraction, out var phase);
            var centre = centreWhole + centreFraction;
            var last = (long)Math.Floor(centre + _taps);

            // Without every tap the sum would be truncated, which is a different filter rather than
            // a slightly worse one — so wait, unless there is nothing more coming.
            if (!flush && last > lastAvailable)
            {
                break;
            }

            // On the last flush the kernel is allowed to run off the end — beyond the signal there
            // is silence, and truncating the sum is what that means — but the output's own centre
            // must still land inside it: at or after the first sample, and before the point one
            // sample past the last, which is where the recording ends. Emitting past that invents
            // audio: the count would depend on the filter's width rather than on the recording's
            // length, and a 48 kHz file would come out 32 samples longer than it is. Stopping at
            // the last sample itself was the opposite mistake, and until 2026-08-22 it was this
            // line's: 8,000 samples at 8 kHz came out as 15,999 at 16 kHz, one short of the second.
            if (flush && centre >= lastAvailable + 1)
            {
                break;
            }

            var first = (long)Math.Ceiling(centre - _taps);
            var from = Math.Max(first, _historyBase);
            var to = Math.Min(last, lastAvailable);

            var sum = 0.0;

            if (_table is not null)
            {
                Overlap(_table[phase], centreWhole, from, to, out var samples, out var taps);
                sum = Accumulate(sum, samples, taps);
            }
            else
            {
                for (var i = from; i <= to; i++)
                {
                    sum += _history[i - _historyBase] * Kernel(centre - i);
                }
            }

            output.Add((float)(sum * _cutoff));
            _outputIndex++;
        }

        Discard();
    }

    /// <summary>
    /// Emits outputs four at a time for as long as all four have every input sample they reach,
    /// leaving the remainder — and the whole of a flush's tail — to <see cref="Emit"/>'s own loop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One output is a chain of additions in which each waits for the one before it, so a processor
    /// that can start several additions a cycle spends most of a serial sum waiting. Consecutive
    /// outputs do not depend on each other at all, and walking four of them in step fills that wait.
    /// </para>
    /// <para>
    /// <b>Every output is still added up in the order it always was</b>, from its earliest input
    /// sample to its latest, so the samples are bit-identical to a serial pass. Splitting one
    /// output's own sum into partial sums would be the more familiar way to vectorise this and
    /// would not be: floating-point addition is not associative, and the last bits would move.
    /// </para>
    /// </remarks>
    private void EmitInterleaved(Phase[] table, List<float> output, long lastAvailable)
    {
        while (true)
        {
            // The window only moves forwards, so if the last of the four has its samples, all do.
            Centre(_outputIndex + Lanes - 1, out var whole3, out var fraction3, out var phase3);
            if ((long)Math.Floor(whole3 + fraction3 + _taps) > lastAvailable)
            {
                return;
            }

            Centre(_outputIndex, out var whole0, out var fraction0, out var phase0);
            Centre(_outputIndex + 1, out var whole1, out var fraction1, out var phase1);
            Centre(_outputIndex + 2, out var whole2, out var fraction2, out var phase2);

            Window(table[phase0], whole0, fraction0, out var samples0, out var taps0);
            Window(table[phase1], whole1, fraction1, out var samples1, out var taps1);
            Window(table[phase2], whole2, fraction2, out var samples2, out var taps2);
            Window(table[phase3], whole3, fraction3, out var samples3, out var taps3);

            // The windows can differ by a tap between phases, and at the very start of a recording
            // by as many as the ratio. What they share is walked together, the rest one by one.
            var shared = AccumulateLanes(
                samples0, taps0, samples1, taps1, samples2, taps2, samples3, taps3,
                out var sum0, out var sum1, out var sum2, out var sum3);

            output.Add((float)(Accumulate(sum0, samples0[shared..], taps0[shared..]) * _cutoff));
            output.Add((float)(Accumulate(sum1, samples1[shared..], taps1[shared..]) * _cutoff));
            output.Add((float)(Accumulate(sum2, samples2[shared..], taps2[shared..]) * _cutoff));
            output.Add((float)(Accumulate(sum3, samples3[shared..], taps3[shared..]) * _cutoff));
            _outputIndex += Lanes;
        }
    }

    /// <summary>The input samples and taps of an output none of whose input is still to come.</summary>
    private void Window(
        in Phase phase, long centreWhole, double centreFraction, out ReadOnlySpan<double> samples, out ReadOnlySpan<double> taps)
    {
        var centre = centreWhole + centreFraction;
        var first = (long)Math.Ceiling(centre - _taps);
        var last = (long)Math.Floor(centre + _taps);
        Overlap(phase, centreWhole, Math.Max(first, _historyBase), last, out samples, out taps);
    }

    /// <summary>
    /// The held samples from <paramref name="from"/> to <paramref name="to"/> that the phase has a
    /// tap for, paired with those taps.
    /// </summary>
    private void Overlap(
        in Phase phase, long centreWhole, long from, long to, out ReadOnlySpan<double> samples, out ReadOnlySpan<double> taps)
    {
        var start = centreWhole - phase.Reach;
        from = Math.Max(from, start);
        to = Math.Min(to, start + phase.Taps.Length - 1);

        var count = (int)Math.Max(0L, to - from + 1);
        if (count == 0)
        {
            samples = default;
            taps = default;
            return;
        }

        samples = _history.AsSpan((int)(from - _historyBase), count);
        taps = phase.Taps.AsSpan((int)(from - start), count);
    }

    /// <summary>
    /// Sums the part four windows have in common, each on its own and in its own order, and returns
    /// how long that part is.
    /// </summary>
    /// <remarks>
    /// <b>A method of its own that calls nothing and is not inlined, and that matters.</b> A running
    /// sum that is still wanted after a call cannot stay in a vector register under the System V
    /// convention, which preserves none of them, so with the loop written inside <see cref="Emit"/>
    /// the JIT stored and reloaded the sum on every tap on Linux.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AccumulateLanes(
        ReadOnlySpan<double> samples0, ReadOnlySpan<double> taps0,
        ReadOnlySpan<double> samples1, ReadOnlySpan<double> taps1,
        ReadOnlySpan<double> samples2, ReadOnlySpan<double> taps2,
        ReadOnlySpan<double> samples3, ReadOnlySpan<double> taps3,
        out double sum0, out double sum1, out double sum2, out double sum3)
    {
        var shared = Math.Min(Math.Min(samples0.Length, samples1.Length), Math.Min(samples2.Length, samples3.Length));

        double a = 0.0, b = 0.0, c = 0.0, d = 0.0;
        for (var i = 0; i < shared; i++)
        {
            a += samples0[i] * taps0[i];
            b += samples1[i] * taps1[i];
            c += samples2[i] * taps2[i];
            d += samples3[i] * taps3[i];
        }

        sum0 = a;
        sum1 = b;
        sum2 = c;
        sum3 = d;
        return shared;
    }

    /// <summary>Carries one output's sum along its window, in order.</summary>
    /// <remarks>Not inlined for the reason given on <see cref="AccumulateLanes"/>.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Accumulate(double sum, ReadOnlySpan<double> samples, ReadOnlySpan<double> taps)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            sum += samples[i] * taps[i];
        }

        return sum;
    }

    /// <summary>A Blackman-windowed sinc, zero outside its support.</summary>
    private double Kernel(double distance)
    {
        if (Math.Abs(distance) >= _taps)
        {
            return 0.0;
        }

        var x = _cutoff * distance;
        var sinc = x == 0.0 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

        var position = 0.5 * (1.0 + distance / _taps);
        var window = 0.42 - 0.5 * Math.Cos(2.0 * Math.PI * position) + 0.08 * Math.Cos(4.0 * Math.PI * position);
        return sinc * window;
    }

    private void Discard()
    {
        if (_completed)
        {
            return;
        }

        Centre(_outputIndex, out var centreWhole, out var centreFraction, out _);
        var lowest = (long)Math.Ceiling(centreWhole + centreFraction - _taps);
        var drop = (int)Math.Min(Math.Max(0L, lowest - _historyBase), _historyCount);
        if (drop <= 0)
        {
            return;
        }

        Array.Copy(_history, drop, _history, 0, _historyCount - drop);
        _historyCount -= drop;
        _historyBase += drop;
    }
}
