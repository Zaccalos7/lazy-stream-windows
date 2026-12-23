using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Orbis.Stream.Core.Domain;

namespace Orbis.Stream.Core.Streaming;

/// <summary>Container/stream information of an input file, as returned by ffprobe.</summary>
public sealed record MediaProbeResult(
    int Width,
    int Height,
    double FrameRate,
    bool HasAudio,
    int AudioChannels,
    double DurationSeconds,
    /// <summary>The pixel format of the video stream (yuv420p10le, ...); null when unknown.</summary>
    string? PixelFormat = null,
    /// <summary>The transfer characteristic of the video stream (smpte2084 is HDR10); null when untagged.</summary>
    string? ColorTransfer = null,
    /// <summary>What ffprobe read the file as (png_pipe, gif, matroska,webm, ...); null when unknown.</summary>
    string? Format = null,
    /// <summary>The codec of the video stream (vp9, h264, png, ...); null when unknown.</summary>
    string? VideoCodec = null,
    /// <summary>How many pictures the video stream has, when the container says it (a GIF does); 0 when unknown.</summary>
    int Frames = 0,
    /// <summary>
    /// Whether a WebM says its pictures carry an alpha channel. It is a tag of the container: the
    /// native vp8 and vp9 decoders read past it, which is why the decoder has to be chosen for it.
    /// </summary>
    bool AlphaMode = false);

/// <summary>
/// What an encoder is asked to produce: the source as it is, unless the setting overrides the
/// resolution or the frame rate. The transcode is built on it and the preview shows it next to
/// the source, so the two are computed in one place only.
/// </summary>
public sealed record MediaOutput(int Width, int Height, double FrameRate);

/// <summary>Port of the <c>FFmpegFrameGrabber</c> probing performed before every stream.</summary>
public sealed class FfmpegProbe : IDisposable
{
    // A folder scan, the encoder and other channels can all ask about the same
    // clip. Cache only metadata, bounded even for very large playlists.
    private readonly MemoryCache _files = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly FfmpegToolLocator _locator;
    private readonly ILogger<FfmpegProbe> _logger;

    public FfmpegProbe(FfmpegToolLocator locator, ILogger<FfmpegProbe> logger)
    {
        _locator = locator;
        _logger = logger;
    }

    public async Task<MediaProbeResult> ProbeAsync(string inputPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = Path.IsPathFullyQualified(inputPath) ? new FileInfo(inputPath) : null;
        if (file is not { Exists: true })
        {
            return await ReadProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        }

        var key = (file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        Lazy<Task<MediaProbeResult>> probe;
        lock (_files)
        {
            probe = _files.GetOrCreate(key, entry =>
            {
                entry.SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(2));
                return new Lazy<Task<MediaProbeResult>>(() => ReadProbeAsync(file.FullName, CancellationToken.None));
            })!;
        }

        // A caller can stop waiting without cancelling another live's probe.
        try
        {
            return await probe.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (probe.Value.IsFaulted)
        {
            lock (_files)
            {
                if (ReferenceEquals(_files.Get(key), probe)) _files.Remove(key);
            }
            throw;
        }
    }

    public void Dispose() => _files.Dispose();

    private async Task<MediaProbeResult> ReadProbeAsync(string inputPath, CancellationToken cancellationToken)
    {
        string[] arguments = ["-v", "error", "-print_format", "json", "-show_streams", "-show_format", inputPath];

        var output = await _locator
            .RunCapturedAsync(_locator.FfprobePath, arguments, cancellationToken)
            .ConfigureAwait(false);

        return Parse(output, inputPath);
    }

    public MediaProbeResult Parse(string ffprobeJson, string inputPath)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(ffprobeJson) ? "{}" : ffprobeJson);
        var root = document.RootElement;

        var width = 0;
        var height = 0;
        var frameRate = 0d;
        var hasAudio = false;
        var audioChannels = 0;
        var duration = 0d;
        string? pixelFormat = null;
        string? colorTransfer = null;
        string? videoCodec = null;
        var frames = 0;
        var alphaMode = false;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var codecType = stream.TryGetProperty("codec_type", out var codecTypeValue)
                    ? codecTypeValue.GetString()
                    : null;

                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                {
                    width = stream.TryGetProperty("width", out var widthValue) ? widthValue.GetInt32() : width;
                    height = stream.TryGetProperty("height", out var heightValue) ? heightValue.GetInt32() : height;
                    // avg_frame_rate is the one JavaCV exposed, but it can be 0/0 for variable
                    // frame rate files: fall back to the nominal rate in that case.
                    var average = stream.TryGetProperty("avg_frame_rate", out var frameRateValue)
                        ? ParseRatio(frameRateValue.GetString())
                        : 0;
                    var nominal = stream.TryGetProperty("r_frame_rate", out var rFrameRateValue)
                        ? ParseRatio(rFrameRateValue.GetString())
                        : 0;
                    frameRate = average > 0 ? average : nominal;
                    pixelFormat = stream.TryGetProperty("pix_fmt", out var pixelFormatValue) ? pixelFormatValue.GetString() : pixelFormat;
                    colorTransfer = stream.TryGetProperty("color_transfer", out var transferValue) ? transferValue.GetString() : colorTransfer;
                    videoCodec = stream.TryGetProperty("codec_name", out var codecValue) ? codecValue.GetString() : videoCodec;
                    frames = stream.TryGetProperty("nb_frames", out var framesValue) ? CountOf(framesValue) : frames;
                    alphaMode |= HasAlphaTag(stream);
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    hasAudio = true;
                    audioChannels = stream.TryGetProperty("channels", out var channelsValue) ? channelsValue.GetInt32() : audioChannels;
                }
            }
        }

        string? formatName = null;
        if (root.TryGetProperty("format", out var format))
        {
            formatName = format.TryGetProperty("format_name", out var formatNameValue) ? formatNameValue.GetString() : null;
            if (format.TryGetProperty("duration", out var durationValue)
                && double.TryParse(durationValue.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration))
            {
                duration = parsedDuration;
            }
        }

        if (width <= 0 || height <= 0)
        {
            _logger.LogWarning(
                "No video stream detected in {Input} (width={Width}, height={Height})", inputPath, width, height);
        }

        return new MediaProbeResult(
            width, height, frameRate <= 0 ? 25 : frameRate, hasAudio, audioChannels, duration, pixelFormat, colorTransfer,
            formatName, videoCodec, frames, alphaMode);
    }

    /// <summary>ffprobe writes its counts as strings; a number is read just the same.</summary>
    private static int CountOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
        _ => 0
    };

    /// <summary>The <c>alpha_mode</c> tag of a Matroska video track, in whatever case the muxer wrote it.</summary>
    private static bool HasAlphaTag(JsonElement stream)
    {
        if (!stream.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var tag in tags.EnumerateObject())
        {
            if (string.Equals(tag.Name, "alpha_mode", StringComparison.OrdinalIgnoreCase))
            {
                return tag.Value.ValueKind == JsonValueKind.String && tag.Value.GetString() == "1";
            }
        }

        return false;
    }

    private static double ParseRatio(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var parts = value.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            && denominator != 0)
        {
            return numerator / denominator;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) ? single : 0;
    }
}

/// <summary>Resolves ffmpeg/ffprobe, mirroring the FFmpegFrameGrabber/Recorder of the Java version
/// (which used the JavaCV bundled binaries) through the executables configured for the app.</summary>
public sealed class FfmpegToolLocator
{
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegToolLocator(string ffmpegPath, string ffprobePath)
    {
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath;
    }

    public string FfmpegPath => _ffmpegPath;

    public string FfprobePath => _ffprobePath;

    /// <summary>
    /// One <see cref="ProcessStartInfo.ArgumentList"/> entry per argument: .NET escapes each one for
    /// the OS, so paths with spaces, quotes or a trailing backslash reach ffmpeg unchanged.
    /// </summary>
    public ProcessStartInfo CreateStartInfo(string fileName, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        return startInfo;
    }

    public async Task<string> RunCapturedAsync(string fileName, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(fileName, arguments) };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(fileName)} exited with code {process.ExitCode}: {stderr.Trim()}");
        }

        return stdout;
    }
}
