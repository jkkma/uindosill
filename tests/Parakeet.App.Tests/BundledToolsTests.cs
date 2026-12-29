using Parakeet.Core.Models;
using Parakeet.App.Services.Tools;

namespace Parakeet.App.Tests;

/// <summary>Where the vendored command-line tools are, and why one of them is kept apart.</summary>
[Collection(nameof(ServiceToolEnvironment))]
public class BundledToolsTests
{
    [Fact]
    public void TheMuxerIsNotVendoredBesideYtDlp()
    {
        // Not tidiness. yt-dlp looks for ffmpeg beside its own executable before it looks at PATH:
        // measured 2026-08-23, the same binary reports "exe versions: none" alone in a directory and
        // "ffmpeg n9.0.1" with ffmpeg next to it, on an identical PATH. So a drop that put the two
        // together would silently change what a download produces — and would retire the check that
        // says both of this application's readers open what yt-dlp writes today.
        //
        // Nothing needs yt-dlp to have a muxer. The one thing that does is FfmpegSubtitleMuxer,
        // which runs it by absolute path. Giving yt-dlp one may well be an improvement; it is a
        // thing to decide and measure, not to inherit from where a file was put.
        var ffmpeg = BundledTools.FfmpegPath;
        var ytDlp = BundledTools.YtDlpPath;
        Assert.SkipWhen(ffmpeg is null || ytDlp is null, "Requires a build with vendored ffmpeg and yt-dlp.");
        Assert.NotNull(ffmpeg);
        Assert.NotNull(ytDlp);

        Assert.NotEqual(
            Path.GetDirectoryName(Path.GetFullPath(ytDlp)),
            Path.GetDirectoryName(Path.GetFullPath(ffmpeg)));

        // And said the other way round, because the assertion above passes if ffmpeg moves
        // somewhere unrelated while a second copy stays beside yt-dlp.
        Assert.False(
            File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ytDlp))!, "ffmpeg.exe")),
            "there is an ffmpeg.exe beside yt-dlp.exe, which changes what a download produces");
    }

    [Fact]
    public void EachToolIsAskedAboutSeparately()
    {
        var root = TestTemp.NewDirectory("uindosill-bundled-tools");
        var variables = new[]
        {
            UserDataPaths.DirectoryEnvironmentVariable,
            BundledTools.DirectoryEnvironmentVariable,
            BundledTools.FfmpegDirectoryEnvironmentVariable,
        };
        var previous = variables.ToDictionary(variable => variable, Environment.GetEnvironmentVariable);
        var downloader = Directory.CreateDirectory(Path.Combine(root, "native", "win-x64", "tools")).FullName;
        var muxer = Directory.CreateDirectory(Path.Combine(root, "muxer-override")).FullName;
        try
        {
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, root);
            Environment.SetEnvironmentVariable(BundledTools.DirectoryEnvironmentVariable, downloader);
            Environment.SetEnvironmentVariable(BundledTools.FfmpegDirectoryEnvironmentVariable, muxer);

            var ffmpeg = Path.Combine(muxer, "ffmpeg.exe");
            File.WriteAllText(ffmpeg, "fixture");
            Assert.Equal(ffmpeg, BundledTools.FindFfmpeg(root));
            Assert.Equal(ffmpeg, BundledTools.FfmpegPath);
            Assert.False(BundledTools.CanFetchUrlsFrom(root));

            var ytDlp = Path.Combine(downloader, "yt-dlp.exe");
            var deno = Path.Combine(downloader, "deno.exe");
            File.WriteAllText(ytDlp, "fixture");
            Assert.False(BundledTools.CanFetchUrlsFrom(root));
            File.WriteAllText(deno, "fixture");
            Assert.True(BundledTools.CanFetchUrlsFrom(root));
            Assert.Equal(ytDlp, BundledTools.YtDlpPath);
            Assert.Equal(deno, BundledTools.DenoPath);

            File.Delete(ffmpeg);
            var misplaced = Path.Combine(downloader, "ffmpeg.exe");
            File.WriteAllText(misplaced, "must stay outside muxer search");
            Assert.Null(BundledTools.FindFfmpeg(root));
            Assert.NotEqual(misplaced, BundledTools.FfmpegPath);
            Assert.True(BundledTools.CanFetchUrlsFrom(root));
            Assert.True(BundledTools.CanFetchUrls);
        }
        finally
        {
            foreach (var (variable, value) in previous)
            {
                Environment.SetEnvironmentVariable(variable, value);
            }
        }
    }
}
