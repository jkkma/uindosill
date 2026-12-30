namespace Parakeet.App.Services.Tools;

/// <summary>Compares the full recording represented by links without changing their playback URLs.</summary>
internal static class MediaLinkIdentity
{
    public static bool Matches(string left, string right)
    {
        if (TryGetHttpUri(left, out var first) && TryGetHttpUri(right, out var second))
        {
            if (string.Equals(first.AbsoluteUri, second.AbsoluteUri, StringComparison.Ordinal))
            {
                return true;
            }

            return YouTubeVideoId(first) is { } id
                && string.Equals(id, YouTubeVideoId(second), StringComparison.Ordinal);
        }

        return false;
    }

    public static bool TryGetHttpUri(string url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string? YouTubeVideoId(Uri uri)
    {
        // Leave credentials, alternate ports, playlists, clips and other paths as ordinary URLs.
        if (!uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            return null;
        }

        var path = uri.AbsolutePath;
        return uri.IdnHost switch
        {
            "youtu.be" or "www.youtu.be" => ValidateId(path[1..].TrimEnd('/')),
            "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" => path switch
            {
                "/watch" => WatchVideoId(uri.Query),
                _ => VideoIdFromPath(path),
            },
            "youtube-nocookie.com" or "www.youtube-nocookie.com" when path.StartsWith("/embed/", StringComparison.Ordinal) =>
                ValidateId(path[7..].TrimEnd('/')),
            _ => null,
        };
    }

    private static string? VideoIdFromPath(string path)
    {
        var separator = path.IndexOf('/', 1);
        return separator > 0 && path[..separator] is "/embed" or "/v" or "/shorts" or "/live"
            ? ValidateId(path[(separator + 1)..].TrimEnd('/'))
            : null;
    }

    private static string? WatchVideoId(string query)
    {
        string? id = null;
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            var separator = part.IndexOf('=');
            if (separator < 0 || Uri.UnescapeDataString(part[..separator]) != "v")
            {
                continue;
            }

            // An ambiguous or malformed watch URL keeps its own identity.
            if (id is not null || ValidateId(Uri.UnescapeDataString(part[(separator + 1)..])) is not { } candidate)
            {
                return null;
            }

            id = candidate;
        }

        return id;
    }

    private static string? ValidateId(string value) =>
        value.Length == 11 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? value
            : null;
}
