using System.Buffers.Binary;

namespace Parakeet.Audio.Integrity;

/// <summary>What can be checked about one encoded unit of audio without decoding it.</summary>
internal enum UnitRule
{
    /// <summary>Nothing: raw samples, or a codec this does not know. Any bytes are legitimate.</summary>
    None,

    /// <summary>A compressed unit is never all zeros.</summary>
    NotBlank,

    /// <summary>
    /// AAC and ALAC: a unit opens with the type and number of its first element, which an encoder
    /// repeats from one unit to the next, and closes with the end tag 111 and up to seven bits of
    /// padding. The padding is not always zeros, so the tag is looked for rather than located.
    /// </summary>
    Elements,

    /// <summary>MPEG audio: every unit starts with a frame sync.</summary>
    MpegSync,

    /// <summary>AC-3 and E-AC-3: every unit starts with the sync word 0B77.</summary>
    Ac3Sync,
}

/// <summary>Checks the encoded units of one track, in order, where a container's index says they are.</summary>
internal sealed class AccessUnits(MediaBytes file, UnitRule rule)
{
    /// <summary>
    /// Below this a unit of zeros may be real: an Opus pause is a byte or two, and can be zero.
    /// </summary>
    private const int SmallestJudgedBlank = 16;

    /// <summary>Units in a row that have to open alike before that is how the track opens now.</summary>
    private const int Repeats = 4;

    private int _opening = -1;
    private int _latest = -1;
    private int _seen;

    public UnitState Check(long offset, long size)
    {
        if (rule == UnitRule.None || size <= 0 || file.Read(offset, 1) is not [var first])
        {
            return UnitState.Sound;
        }

        if (first == 0 && IsBlank(offset, size))
        {
            return size < SmallestJudgedBlank && rule == UnitRule.NotBlank ? UnitState.Sound : UnitState.Blank;
        }

        var isSound = rule switch
        {
            UnitRule.Elements => OpensAsBefore(first >> 1) & ClosesWithTag(offset, size),
            UnitRule.MpegSync => first == 0xFF && file.Read(offset, 2) is [_, >= 0xE0],
            UnitRule.Ac3Sync => file.Read(offset, 2) is [0x0B, 0x77] or [0x77, 0x0B],
            _ => true,
        };
        return isSound ? UnitState.Sound : UnitState.Broken;
    }

    /// <summary>
    /// Files are joined from differently encoded parts, so the opening may change; overwritten
    /// bytes do not then go on agreeing with one another.
    /// </summary>
    private bool OpensAsBefore(int opening)
    {
        // Three bits of type, four of number. Types four to six carry data, layout and padding
        // rather than audio, and an encoder may slip one in front of any unit.
        if (opening >> 4 is >= 4 and <= 6)
        {
            return true;
        }

        _seen = opening == _latest ? _seen + 1 : 1;
        _latest = opening;
        if (_opening < 0 || _seen >= Repeats)
        {
            _opening = opening;
        }

        return opening == _opening;
    }

    private bool ClosesWithTag(long offset, long size)
    {
        var bits = size == 1 ? file.Read(offset, 1)[0]
            : file.Read(offset + size - 2, 2) is { Length: 2 } last ? BinaryPrimitives.ReadUInt16BigEndian(last) : 0;

        // Three set bits in a row, ending no more than seven from the end.
        return (bits & (bits >> 1) & (bits >> 2) & 0xFF) != 0;
    }

    private bool IsBlank(long offset, long size)
    {
        for (int count; size > 0; offset += count, size -= count)
        {
            count = (int)Math.Min(1024, size);
            if (file.Read(offset, count).ContainsAnyExcept((byte)0))
            {
                return false;
            }
        }

        return true;
    }
}
