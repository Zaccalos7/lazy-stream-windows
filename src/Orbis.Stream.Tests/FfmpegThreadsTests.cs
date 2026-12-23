using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.Streaming;

namespace Orbis.Stream.Tests;

public sealed class FfmpegThreadsTests
{
    private static readonly MediaOutput Hd = new(1920, 1080, 30);

    [Fact]
    public void WorkerLimitsScaleWithBroadcastsSourcesAndOutputSize()
    {
        var single = FfmpegThreads.For(12, 1, 1, Hd);
        var parallel = FfmpegThreads.For(12, 3, 1, Hd);
        Assert.True(parallel.Filters < single.Filters);
        Assert.True(parallel.Decoder < single.Decoder);
        Assert.True(parallel.Encoder < single.Encoder);
        Assert.True(FfmpegThreads.For(12, 1, 2, Hd).Decoder < single.Decoder);
        Assert.True(FfmpegThreads.For(12, 1, 1, Hd with { FrameRate = 60 }).Encoder > single.Encoder);
        Assert.Equal(new FfmpegThreads(1, 1, 1), FfmpegThreads.For(1, 4, 3, Hd));
    }

    [Theory]
    [InlineData("libx264", "threads=3", false)]
    [InlineData("libx264", "sliced-threads=1", true)]
    [InlineData("h264_nvenc", null, false)]
    public void OnlyAutomaticX264EncodesReceiveAnOutputLimit(string codec, string? parameters, bool automatic)
    {
        var setting = new VideoSettingEntity { VideoCodecName = codec, VideoCodec = 27 };
        if (parameters is not null)
        {
            setting.VideoSettingsOptions.Add(new VideoSettingsOptionEntity { Key = "x264-params", Value = parameters });
        }
        var command = FfmpegCommandBuilder.Build(new FfmpegStreamRequest("in.mp4", "out.flv",
            new MediaProbeResult(1920, 1080, 30, false, 0, 10), setting), concurrentLives: 3);
        var output = command.SkipWhile(arg => arg != "-map").ToList();
        Assert.Equal(automatic, output.Contains("-threads:v"));
        if (parameters is not null) Assert.Contains(parameters, output);
    }

    [Fact]
    public void EachSourceGetsItsOwnDecoderLimitAndTheEncoderKeepsTheUsersChoice()
    {
        var setting = new VideoSettingEntity
        {
            VideoCodecName = "libx264", VideoCodec = 27, PixelFormat = 0, VideoBitrate = 4_000_000,
            VideoSettingsOptions = [new VideoSettingsOptionEntity { Key = "threads", Value = "7" }]
        };
        var command = FfmpegCommandBuilder.BuildComposition(new FfmpegCompositionRequest(
            [new(SourceKind.File, "a.mp4", 0, 0, 960, 540, false),
             new(SourceKind.File, "b.mp4", 960, 0, 960, 540, false),
             new(SourceKind.Overlay, "logo.png", 0, 0, 100, 100, false)],
            "out.flv", setting, 1920, 1080, 30, PreviewPath: "preview.jpg"), concurrentLives: 2);
        var limits = FfmpegThreads.For(Environment.ProcessorCount, 2, 2, Hd);
        var text = string.Join(' ', command);
        Assert.Contains($"-filter_threads {limits.Filters} -filter_complex_threads {limits.Filters}", text);
        Assert.Contains($"-threads:v {limits.Decoder} -thread_queue_size 512 -i a.mp4", text);
        Assert.Contains($"-threads:v {limits.Decoder} -thread_queue_size 512 -i b.mp4", text);
        Assert.Contains("-threads:v 1 -thread_queue_size 512 -i logo.png", text);
        Assert.Equal(3, command.Count(arg => arg == "-threads:v"));
        Assert.Contains("-threads 7", text);
        Assert.Contains("-threads 1 -f image2", text);
        Assert.Contains("-b:v 4000000", text);
        Assert.Contains("-r 30", text);
    }
}
