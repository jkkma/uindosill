using System.Text.RegularExpressions;

namespace Parakeet.App.Services;

internal sealed partial class ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly string[] _core;
    private readonly string[] _prerelease;

    private ReleaseVersion(string text, string[] core, string[] prerelease)
    {
        Text = text;
        _core = core;
        _prerelease = prerelease;
    }

    public string Text { get; }
    public bool IsPrerelease => _prerelease.Length > 0;

    [GeneratedRegex(
        @"\A(?<core>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))" +
        @"(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?" +
        @"(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemVerPattern();

    public static ReleaseVersion? Parse(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var match = SemVerPattern().Match(value);
        if (!match.Success)
        {
            return null;
        }

        var pre = match.Groups["pre"];
        var prerelease = pre.Success ? pre.Value.Split('.') : [];
        if (prerelease.Any(part => part.Length > 1 && part[0] == '0' && IsNumeric(part)))
        {
            return null;
        }

        return new ReleaseVersion(value, match.Groups["core"].Value.Split('.'), prerelease);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        for (var i = 0; i < _core.Length; i++)
        {
            var comparison = CompareNumeric(_core[i], other._core[i]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        if (!IsPrerelease || !other.IsPrerelease)
        {
            return other.IsPrerelease.CompareTo(IsPrerelease);
        }

        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            var left = _prerelease[i];
            var right = other._prerelease[i];
            var comparison = (IsNumeric(left), IsNumeric(right)) switch
            {
                (true, true) => CompareNumeric(left, right),
                (true, false) => -1,
                (false, true) => 1,
                (false, false) => string.CompareOrdinal(left, right),
            };
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    private static bool IsNumeric(string value) => !value.AsSpan().ContainsAnyExceptInRange('0', '9');

    private static int CompareNumeric(string left, string right) =>
        left.Length == right.Length ? string.CompareOrdinal(left, right) : left.Length.CompareTo(right.Length);
}
