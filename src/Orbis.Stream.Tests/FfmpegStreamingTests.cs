using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbis.Stream.Core.Data;
using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.Services;
using Orbis.Stream.Core.Streaming;
using Xunit.Abstractions;

namespace Orbis.Stream.Tests;

/// <summary>
/// Real FFmpeg round trip: a generated clip is streamed by the application exactly like the
/// desktop one does, and the produced FLV plus the final video status are verified. The test is
/// skipped when ffmpeg/ffprobe are not installed, so the suite stays green everywhere.
/// </summary>
public sealed class FfmpegStreamingTests : IAsyncLifetime
{
    private TestHostRunner _host = null!;
    private readonly ITestOutputHelper _output;

    public FfmpegStreamingTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        _host = TestHostRunner.Start(Tool("ffmpeg"), Tool("ffprobe"));
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _host.DisposeAsync().AsTask();

    [Fact]
    public async Task StartLive_StreamsThePlaylistWithFfmpegAndEndsTheVideo()
    {
        var tools = new[] { Tool("ffmpeg"), Tool("ffprobe") };
        if (tools.Any(string.IsNullOrEmpty))
        {
            _output.WriteLine("ffmpeg/ffprobe are not installed: the streaming test is skipped.");
            return;
        }

        var clips = Path.Combine(_host.DataDirectory, "clips");
        var output = Path.Combine(_host.DataDirectory, "output");
        Directory.CreateDirectory(clips);
        Directory.CreateDirectory(output);
        var clip = Path.Combine(clips, "clip.mp4");
        await RunAsync(
            tools[0]!,
            "-y -f lavfi -i testsrc=size=320x240:rate=30 -f lavfi -i sine=frequency=440:sample_rate=44100 "
            + "-t 2 -pix_fmt yuv420p -c:a aac " + Quote(clip));

        var probe = new FfmpegProbe(
            new FfmpegToolLocator(tools[0]!, tools[1]!),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FfmpegProbe>.Instance);
        var media = await probe.ProbeAsync(clip, CancellationToken.None);
        Assert.Equal(320, media.Width);
        Assert.Equal(240, media.Height);
        Assert.Equal(30d, media.FrameRate, 3);
        Assert.True(media.HasAudio, "the generated test clip has no audio track");

        using var started = await _host.Client.PostAsJsonAsync("/live/start-live", new
        {
            // The output url is built exactly like the RTMP one, it is only consumed by ffmpeg.
            streamUrl = new Uri(output).AbsoluteUri.TrimEnd('/'),
            streamKey = "stream.flv",
            videoPath = clips,
            platformStreamName = "channel-ffmpeg",
            channelName = "channel-ffmpeg",
            videoSettingsRecord = new
            {
                id = 1,
                title = "Twitch",
                isDefaultConfiguration = true,
                defaultPlatformConfiguration = "Twitch",
                videoCodec = 27,
                videoCodecName = "libx264",
                pixelFormat = 0,
                videoBitrate = 1_000_000,
                videoFormat = "flv",
                gopSize = 2,
                isVideoAndAudioSettingActive = true,
                audioSettingRecord = new { audioCodec = 86018, audioBitrate = 128_000 }
            }
        });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);

        var status = await WaitForFinalStatusAsync();
        _output.WriteLine($"final status: {status.Status} - {status.Message}");

        Assert.Equal("ENDED", status.Status);
        var produced = new FileInfo(Path.Combine(output, "stream.flv"));
        Assert.True(produced.Exists, "ffmpeg did not produce the FLV file");
        Assert.True(produced.Length > 0, "the produced FLV file is empty");

        // The live history keeps the end message of the last streamed video.
        using var page = await _host.Client.GetAsync("/video/getPage?size=10&sort=pkid,desc");
        var content = await page.Content.ReadFromJsonAsync<JsonElement>();
        var video = content.GetProperty("content").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "clip.mp4");
        Assert.Equal("ENDED", video.GetProperty("liveStatus").GetString());
        Assert.False(video.GetProperty("shouldBeStop").GetBoolean());
    }

    [Fact]
    public async Task SameFileOnTwoChannelsSharesTheProbeAndPublishesIndependentLives()
    {
        if (Tool("ffmpeg") is not { } ffmpeg || Tool("ffprobe") is null) return;
        var clip = Path.Combine(_host.DataDirectory, "shared.mp4");
        await RunAsync(ffmpeg, "-y -f lavfi -i testsrc2=size=320x180:rate=30 -f lavfi -i sine=frequency=440 "
            + "-t 4 -pix_fmt yuv420p -c:a aac " + Quote(clip));

        var probe = _host.Services.GetRequiredService<FfmpegProbe>();
        var reads = await Task.WhenAll(probe.ProbeAsync(clip, default), probe.ProbeAsync(clip, default));
        Assert.Same(reads[0], reads[1]);
        File.SetLastWriteTimeUtc(clip, File.GetLastWriteTimeUtc(clip).AddMinutes(-5));
        Assert.NotSame(reads[0], await probe.ProbeAsync(clip, default));

        var folder = Directory.CreateDirectory(Path.Combine(_host.DataDirectory, "output"));
        foreach (var channel in new[] { "first", "second" })
        {
            using var request = await _host.Client.PostAsJsonAsync("/live/start-live", new
            {
                streamUrl = new Uri(folder.FullName).AbsoluteUri.TrimEnd('/'),
                streamKey = channel + ".flv",
                videoPath = clip,
                platformStreamName = "local",
                channelName = channel,
                videoSettingsRecord = new
                {
                    title = channel, videoCodec = 27, videoCodecName = "libx264",
                    pixelFormat = 0, videoBitrate = 500000, videoFormat = "flv", gopSize = 2,
                    isVideoAndAudioSettingActive = true,
                    audioSettingRecord = new { audioCodec = 86018, audioBitrate = 64000 }
                }
            });
            Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sessions = _host.Services.GetRequiredService<StreamingSessionRegistry>();
        var broadcasts = _host.Services.GetRequiredService<LiveTakeovers>();
        while (sessions.ActiveCount != 2) await Task.Delay(50, timeout.Token);
        Assert.Equal(2, broadcasts.ActiveCount);
        while (broadcasts.ActiveCount != 0) await Task.Delay(50, timeout.Token);

        var rows = _host.Services.GetRequiredService<VideoRepository>().FindByLiveStatus(LiveStatus.Ended);
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].VideoLiveHistoryId, rows[1].VideoLiveHistoryId);
        foreach (var row in rows)
        {
            var output = await probe.ProbeAsync(Path.Combine(folder.FullName, row.ChannelName + ".flv"), timeout.Token);
            Assert.True(output.HasAudio);
            Assert.Equal((320, 180, 30d), (output.Width, output.Height, output.FrameRate));
            Assert.InRange(output.DurationSeconds, 3.8, 4.3);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompatiblePlatformsShareAnEncoderAndCanStopIndependently(bool scene)
    {
        var ffmpeg = Tool("ffmpeg");
        var ffprobe = Tool("ffprobe");
        if (ffmpeg is null || ffprobe is null) return;
        var locator = new FfmpegToolLocator(ffmpeg, ffprobe);
        var clip = Path.Combine(_host.DataDirectory, "shared.mp4");
        await RunAsync(ffmpeg, "-y -f lavfi -i testsrc2=size=320x180:rate=30 -f lavfi -i sine=frequency=440 "
            + "-t 10 -pix_fmt yuv420p -c:v libx264 -preset ultrafast -c:a aac " + Quote(clip));

        var frames = _host.Services.GetRequiredService<LivePreviewFrames>();
        var pool = new LiveEncoderPool(frames);
        var probe = _host.Services.GetRequiredService<FfmpegProbe>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        var media = await probe.ProbeAsync(clip, token);
        var logger = NullLogger.Instance;
        var setting = new VideoSettingEntity
        {
            VideoWidth = 320, VideoHeight = 180, VideoCodecName = "libx264", VideoCodec = 27,
            PixelFormat = 0, VideoBitrate = 500_000, VideoFormat = "flv", GopSize = 2,
            AudioSetting = new AudioSettingEntity { AudioCodec = 86018, AudioBitrate = 64000 }
        };

        LiveOutput Destination(string file, StreamPlatformProfile profile)
        {
            var output = LiveOutput.For(Path.Combine(_host.DataDirectory, file), locator, logger, profile: profile)!;
            output.Encoders = pool;
            return output;
        }

        FfmpegStreamingSession Start(int id, LiveOutput output) => scene
            ? FfmpegStreamingSession.StartComposition(locator, id,
                [new(SourceKind.File, clip, 0, 0, 320, 180, true), new(SourceKind.File, clip, 20, 20, 80, 46, false)],
                output.OutputUrl, setting, 320, 180, 30, logger, duration: TimeSpan.FromSeconds(10),
                previewPath: frames.PathOf(id), output: output, concurrentLives: id)
            : FfmpegStreamingSession.Start(locator, id, clip, output.OutputUrl, setting, media, logger,
                previewPath: frames.PathOf(id), output: output, concurrentLives: id);

        await using var youtube = Destination("youtube.flv", StreamPlatformProfile.YouTube);
        await using var facebook = Destination("facebook.flv", StreamPlatformProfile.Facebook);
        await using var first = Start(1, youtube);
        while (frames.Latest(1) is null || first.ContinuationMilliseconds < 300) await Task.Delay(20, token);
        await using var second = Start(2, facebook);
        Assert.Equal(first.EncoderId, second.EncoderId);
        Assert.NotNull(frames.Latest(2));
        if (scene) await first.HandOverAsync().WaitAsync(token);
        else await first.StopAsync().WaitAsync(token);
        await first.DisposeAsync();
        frames.Forget(1);
        Assert.NotNull(frames.Latest(2));
        Assert.Null(frames.Latest(1));

        setting.VideoBitrate = 750_000;
        await using (var different = Destination("different.flv", StreamPlatformProfile.YouTube))
        await using (var third = Start(3, different))
        {
            Assert.NotEqual(second.EncoderId, third.EncoderId);
            await third.StopAsync();
        }

        Assert.Equal(0, await second.WaitForExitAsync(token));
        await facebook.CompleteAsync(token);
        Assert.True(second.IsOnAir);
        var received = await probe.ProbeAsync(facebook.OutputUrl, token);
        Assert.InRange(received.DurationSeconds, 9.8, 10.3);
        Assert.True(received.HasAudio);
        await second.DisposeAsync();
        Assert.Empty(Directory.GetFiles(Path.Combine(_host.DataDirectory, "preview"), "encoder-*.jpg"));
    }

    private async Task<VideoStatus> WaitForFinalStatusAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            using var page = await _host.Client.GetAsync("/video/getPage?size=10&sort=pkid,desc");
            var content = await page.Content.ReadFromJsonAsync<JsonElement>();
            var item = content.GetProperty("content").EnumerateArray()
                .FirstOrDefault(item => item.GetProperty("name").GetString() == "clip.mp4");

            if (item.ValueKind == JsonValueKind.Object)
            {
                var status = item.GetProperty("liveStatus").GetString();
                if (status is "ENDED" or "ERROR")
                {
                    return new VideoStatus(status!, item.GetProperty("message").GetString());
                }
            }

            await Task.Delay(500);
        }

        return new VideoStatus("TIMEOUT", null);
    }

    private async Task RunAsync(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException($"Unable to start {fileName}");

        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{fileName} {arguments} failed: {error}");
    }

    private static string? Tool(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return name switch
        {
            "ffmpeg" => SearchPath(path, "ffmpeg"),
            "ffprobe" => SearchPath(path, "ffprobe"),
            _ => null
        };
    }

    private static string? SearchPath(string path, string name)
    {
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string Quote(string value) => $"\"{value}\"";

    private sealed record VideoStatus(string Status, string? Message);
}
