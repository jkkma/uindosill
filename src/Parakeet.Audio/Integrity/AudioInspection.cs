using System.Globalization;
using Parakeet.Core.Formatting;

namespace Parakeet.Audio.Integrity;

/// <summary>A stretch of the recording whose bytes are present but are not the audio that was written there.</summary>
internal readonly record struct DamagedSpan(TimeSpan Start, TimeSpan Length);

/// <summary>What a file's own structure says about the audio in it, read without decoding.</summary>
/// <remarks>
/// A decoder conceals damage. Handed a file that stops early it reports an ordinary end of stream,
/// and handed a hole it emits silence or skips ahead. The container knows better: it lists what it
/// should hold. This is that second opinion, and it is deliberately one-sided — anything it cannot
/// establish is left unsaid, because a stream of unknown length, a variable-bitrate file and a
/// silent recording are all sound files.
/// </remarks>
internal sealed record AudioInspection
{
    /// <summary>
    /// Losses shorter than this are not reported. It is a few frames: less than a word, and about
    /// what encoder padding and a rounded header duration add up to in a sound file.
    /// </summary>
    internal static readonly TimeSpan Material = TimeSpan.FromMilliseconds(250);

    /// <summary>Length of the whole audio track as the file describes it, when it does.</summary>
    public TimeSpan? Declared { get; init; }

    /// <summary>Length of the part the file holds, damaged stretches included, when that is known.</summary>
    public TimeSpan? Held { get; init; }

    /// <summary>The file ends before its own structure says it should.</summary>
    public bool Incomplete { get; init; }

    /// <summary>False only when the structure is readable and lists no audio track.</summary>
    public bool HasAudio { get; init; } = true;

    /// <summary>The index or the frames a decoder needs are missing or make no sense.</summary>
    public bool Unreadable { get; init; }

    /// <summary>
    /// The container carries no length of its own, so <see cref="Held"/> — null included — is a
    /// better answer than a decoder's guess from the first frame's bitrate.
    /// </summary>
    public bool IsFrameStream { get; init; }

    public IReadOnlyList<DamagedSpan> Damaged { get; init; } = [];

    /// <summary>Whether the structure alone shows something is wrong with the file.</summary>
    public bool IsDamaged => Incomplete || Unreadable || Damaged.Count > 0;

    /// <summary>
    /// What is wrong with a recording that has been decoded to its end, as sentences for the user,
    /// or null when nothing is.
    /// </summary>
    /// <param name="file">The inspection, or null when the container has no inspector.</param>
    /// <param name="decoded">How much audio the decoder produced.</param>
    /// <param name="decoderError">Why the decoder stopped, when it failed rather than finished.</param>
    public static string? Describe(AudioInspection? file, TimeSpan decoded, string? decoderError = null)
    {
        var sentences = new List<string>();

        if (file is { Incomplete: true })
        {
            if (file is { Declared: { } whole, Held: { } held })
            {
                // What was missing from the start, or what could be made of the rest if that is less:
                // decoders tend to give up on the last block of a file that ends inside it.
                var missing = whole - (decoded < held ? decoded : held);
                if (missing >= TimeSpan.FromMinutes(1))
                {
                    sentences.Add($"The file is incomplete: it holds {Clock(whole - missing)} of a {Clock(whole)} recording.");
                }
                else if (whole - held >= Material)
                {
                    sentences.Add($"The file is incomplete: the last {Amount(missing)} of its audio is missing.");
                }
            }
            else
            {
                sentences.Add($"The file is incomplete: it ends partway through its audio, after {Clock(decoded)}.");
            }
        }

        var damaged = file?.Damaged.Aggregate(TimeSpan.Zero, (sum, span) => sum + span.Length) ?? TimeSpan.Zero;
        if (damaged >= Material)
        {
            var places = file!.Damaged.Count;
            var from = Clock(file.Damaged[0].Start);
            sentences.Add(places == 1
                ? $"The file is damaged: about {Amount(damaged)} of its audio, from {from}, could not be read."
                : $"The file is damaged: about {Amount(damaged)} of its audio could not be read, in {places} places from {from}.");
        }

        // What the decoder left out of the part the file does hold. Up to the length of the damage
        // it is the damage, skipped rather than filled with silence, which moves everything after
        // it. Past that the decoder gave up.
        var skipped = file?.Held is { } present ? present - decoded : TimeSpan.Zero;
        var tolerance = TimeSpan.FromSeconds(Math.Max(1, decoded.TotalSeconds / 100));
        if (skipped > damaged + tolerance && file is not { Incomplete: true })
        {
            sentences.Add($"Decoding stopped at {Clock(decoded)} of {Clock(file!.Held!.Value)}.");
        }
        else if (damaged >= Material && skipped >= TimeSpan.FromSeconds(1))
        {
            sentences.Add($"Times after that may be up to {Amount(skipped)} early.");
        }

        if (sentences.Count == 0 && decoderError is not null)
        {
            sentences.Add($"Decoding stopped at {Clock(decoded)}: {decoderError}");
        }

        return sentences.Count == 0 ? null : string.Join(' ', sentences);
    }

    /// <summary>A length from a count of units and their rate, clamped so that a nonsensical header cannot overflow it.</summary>
    internal static TimeSpan Time(double units, double unitsPerSecond) =>
        unitsPerSecond > 0 && units > 0
            ? TimeSpan.FromTicks((long)Math.Round(Math.Min(units / unitsPerSecond, 1e9) * TimeSpan.TicksPerSecond))
            : TimeSpan.Zero;

    private static string Amount(TimeSpan value) => value < TimeSpan.FromMinutes(1)
        ? string.Create(CultureInfo.InvariantCulture, $"{value.TotalSeconds:0.0} s")
        : Clock(value);

    /// <summary>
    /// Whole seconds, rounded down as everywhere else in the product, but not from a hair below: a
    /// file cut at the minute ends a few milliseconds short of it.
    /// </summary>
    private static string Clock(TimeSpan value) => Timecode.ToClock(value + TimeSpan.FromMilliseconds(50));
}
