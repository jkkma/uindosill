using System.Diagnostics;
using System.Reflection;
using Parakeet.App.Services.Mpv;
using Parakeet.Audio;
using static Parakeet.App.Services.Mpv.MpvNative;

namespace Parakeet.App.Tests;

public sealed class MpvPlaybackTests
{
    [Fact]
    public async Task PlayRestartsDuringAnExactEndSeekAndResumesAfterSeekingBack()
    {
        Assert.SkipUnless(MpvNativeLibrary.IsPresent, "Requires the vendored Windows libmpv.");

        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "recording.wav");
        WavWriter.WriteFile(file, new float[300 * 16_000], 16_000);

        using var player = new MpvMediaPlayer();
        var handle = (IntPtr)typeof(MpvMediaPlayer)
            .GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(player)!;
        Assert.Equal(0, mpv_set_option_string(handle, "ao", "null"));
        Assert.Equal(0, mpv_set_option_string(handle, "demuxer-seekable-cache", "no"));
        await player.OpenAsync(file, TestContext.Current.CancellationToken);

        var middle = player.Duration / 2;
        player.Seek(middle);
        await WaitForAsync(() => !Flag("seeking") && (player.Position - middle).Duration() <= TimeSpan.FromMilliseconds(50),
            "midpoint seek");

        // Decode from the start on an exact seek so the pending state can be observed before Play.
        Assert.Equal(0, mpv_set_option_string(handle, "hr-seek-demuxer-offset", "300"));
        player.Seek(player.Duration);
        var playedWhileSeeking = SpinWait.SpinUntil(() =>
        {
            if (!Flag("seeking") || Flag("eof-reached"))
            {
                return false;
            }

            player.Play();
            return true;
        }, TimeSpan.FromSeconds(1));
        Assert.True(playedWhileSeeking, "Expected to observe seeking before EOF was reached.");
        await WaitForPlaybackAsync(TimeSpan.Zero, "replay during end seek");

        player.Pause();
        player.Seek(player.Duration);
        await WaitForAsync(AtEnd, "settled end seek");
        player.Play();
        await WaitForPlaybackAsync(TimeSpan.Zero, "replay after settled end seek");

        player.Pause();
        player.Seek(player.Duration);
        await WaitForAsync(AtEnd, "end before backward seek");
        player.Seek(middle);
        player.Play();
        await WaitForPlaybackAsync(middle, "resume after backward seek");

        player.Pause();
        player.Seek(player.Duration);
        player.Seek(middle);
        player.Play();
        await WaitForPlaybackAsync(middle, "resume after superseding the end seek");

        player.Seek(player.Duration - TimeSpan.FromSeconds(1));
        await WaitForAsync(AtEnd, "natural end of playback");
        player.Play();
        await WaitForPlaybackAsync(TimeSpan.Zero, "replay after natural end");

        bool Flag(string name) => mpv_get_property_flag(handle, name, FormatFlag, out var flag) >= 0 && flag != 0;

        bool AtEnd() => Flag("eof-reached") && !Flag("seeking");

        Task WaitForPlaybackAsync(TimeSpan start, string step) => WaitForAsync(() =>
        {
            var position = player.Position;
            return player.IsPlaying && position > start + TimeSpan.FromMilliseconds(100)
                && position < start + TimeSpan.FromSeconds(5);
        }, step);

        async Task WaitForAsync(Func<bool> condition, string step)
        {
            var start = Stopwatch.GetTimestamp();
            while (!condition())
            {
                Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5),
                    $"Timed out during {step}. Position {player.Position}, playing {player.IsPlaying}, seeking {Flag("seeking")}, EOF {Flag("eof-reached")}.");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
    }
}
