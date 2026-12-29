using System.Globalization;

namespace Parakeet.Core.Models;

/// <summary>
/// A byte count as a person reads it — <c>1.34 GiB</c>, <c>452.64 MiB</c>.
/// </summary>
/// <remarks>Shared output uses invariant formatting and binary units, matching how Windows Explorer counts bytes.</remarks>
public static class ByteSize
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB"];

    /// <summary>The count in the largest unit that leaves it at or above one.</summary>
    public static string Describe(long value)
    {
        double size = value;
        var unit = 0;

        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{size:0.##} {Units[unit]}");
    }
}
