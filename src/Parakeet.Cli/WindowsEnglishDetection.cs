using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Parakeet.Cli;

/// <summary>Conservative, offline detection for the standalone command's byte-preserving path.</summary>
internal static unsafe partial class WindowsEnglishDetection
{
    // The service returns ordered guesses without scores. Require enough prose for a guess and
    // agreement across sentences and their longer clauses, since a dominant language can hide
    // a language switch inside a single sentence.
    private const int MinimumLetters = 24;
    private const int MinimumWords = 4;
    private const int MaximumSentenceLength = 8192;

    internal static bool IsEnglish(IReadOnlyList<string> lines, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var languageDetection = new Guid("cf7e00b1-909b-4d95-a8f4-611f7c377702");
        var options = new MappingEnumOptions { Size = (nuint)sizeof(MappingEnumOptions), Guid = &languageDetection };
        nint services;
        uint serviceCount;
        try
        {
            if (MappingGetServices(&options, out services, out serviceCount) < 0 || services == 0)
            {
                return false;
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }

        try
        {
            if (serviceCount != 1)
            {
                return false;
            }

            var hasProse = false;
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (line.Contains('\0') || line.Contains('\uFFFD'))
                {
                    return false;
                }

                var offset = 0;
                foreach (var boundary in SentenceEnd().EnumerateMatches(line))
                {
                    var end = boundary.Index + boundary.Length;
                    if (!CheckSentence(services, line.AsSpan(offset, end - offset), ref hasProse))
                    {
                        return false;
                    }

                    offset = end;
                }

                if (!CheckSentence(services, line.AsSpan(offset), ref hasProse))
                {
                    return false;
                }
            }

            return hasProse;
        }
        finally
        {
            _ = MappingFreeServices(services);
        }
    }

    private static bool CheckSentence(nint service, ReadOnlySpan<char> sentence, ref bool hasProse)
    {
        if (!CheckPart(service, sentence, allowShort: false, ref hasProse))
        {
            return false;
        }

        var offset = 0;
        foreach (var boundary in ClauseEnd().EnumerateMatches(sentence))
        {
            if (!CheckPart(service, sentence[offset..boundary.Index], allowShort: true, ref hasProse))
            {
                return false;
            }

            offset = boundary.Index + boundary.Length;
        }

        return offset == 0 || CheckPart(service, sentence[offset..], allowShort: true, ref hasProse);
    }

    private static bool CheckPart(nint service, ReadOnlySpan<char> sentence, bool allowShort, ref bool hasProse)
    {
        sentence = sentence.Trim();
        var letters = 0;
        var words = 0;
        var inWord = false;
        foreach (var rune in sentence.EnumerateRunes())
        {
            var isLetter = Rune.IsLetter(rune);
            if (isLetter)
            {
                // Decline mixed scripts even if the language service ranks English first.
                if (rune.Value > 0x024F)
                {
                    return false;
                }

                letters++;
                if (!inWord)
                {
                    words++;
                }
            }

            inWord = isLetter;
        }

        if (letters == 0)
        {
            return true;
        }

        hasProse = true;
        if (letters < MinimumLetters || words < MinimumWords)
        {
            // A short clause on its own may be a number, a name or part of an enumeration.
            return allowShort;
        }

        if (sentence.Length > MaximumSentenceLength)
        {
            return false;
        }

        var normalized = sentence.ToString().Normalize(NormalizationForm.FormC);
        var bag = new MappingPropertyBag { Size = (nuint)sizeof(MappingPropertyBag) };
        if (MappingRecognizeText(service, normalized, (uint)normalized.Length, 0, 0, &bag) < 0)
        {
            return false;
        }

        try
        {
            // ELS returns one range with a null-delimited list of BCP-47 language tags.
            return bag.RangeCount == 1 && bag.Ranges != null && bag.Ranges->Data != null &&
                bag.Ranges->DataSize >= 3 * sizeof(char) &&
                new ReadOnlySpan<char>(bag.Ranges->Data, 3).SequenceEqual("en\0");
        }
        finally
        {
            _ = MappingFreePropertyBag(&bag);
        }
    }

    // A stop inside a word or number is not a sentence boundary.
    [GeneratedRegex("[.!?…]+[\"')\\]’”]*(?=\\s|$)|[。！？]")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex("[,:;](?=\\s)|[–—]")]
    private static partial Regex ClauseEnd();

    [StructLayout(LayoutKind.Sequential)]
    private struct MappingEnumOptions
    {
        public nuint Size;
        public nint Category, InputLanguage, OutputLanguage, InputScript, OutputScript, InputType, OutputType;
        public Guid* Guid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappingPropertyBag
    {
        public nuint Size;
        public MappingDataRange* Ranges;
        public uint RangeCount;
        public nint ServiceData;
        public uint ServiceDataSize;
        public nint CallerData;
        public uint CallerDataSize;
        public nint Context;
    }

    // Only the prefix through DataSize is used for the language service's single range.
    [StructLayout(LayoutKind.Sequential)]
    private struct MappingDataRange
    {
        public uint StartIndex, EndIndex;
        public nint Description;
        public uint DescriptionLength;
        public char* Data;
        public uint DataSize;
    }

    [LibraryImport("elscore.dll")]
    private static partial int MappingGetServices(MappingEnumOptions* options, out nint services, out uint count);

    [LibraryImport("elscore.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MappingRecognizeText(
        nint service, string text, uint length, uint startIndex, nint options, MappingPropertyBag* bag);

    [LibraryImport("elscore.dll")]
    private static partial int MappingFreePropertyBag(MappingPropertyBag* bag);

    [LibraryImport("elscore.dll")]
    private static partial int MappingFreeServices(nint services);
}
