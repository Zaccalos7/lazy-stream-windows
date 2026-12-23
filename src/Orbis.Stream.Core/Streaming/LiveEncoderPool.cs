using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Orbis.Stream.Core.Streaming;

/// <summary>One pool per playlist streamer. Only the encoder and its preview are shared.
/// Each live keeps its own relay, publisher, bitrate ladder and progress.</summary>
internal sealed class LiveEncoderPool(LivePreviewFrames frames)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Encoder> _available = new(StringComparer.Ordinal);

    // Build at a fixed worker budget so the number of already running channels cannot
    // change compatibility. The real process still uses its own launch-time budget.
    internal static string? Key(IReadOnlyList<string> command, bool preview, IEnumerable<string> sources)
    {
        var parts = command.Take(command.Count - (preview ? 1 : 0)).ToList();
        foreach (var source in sources)
        {
            var file = new FileInfo(source);
            if (!file.Exists) return null;
            parts.Add(FormattableString.Invariant($"{file.Length}/{file.CreationTimeUtc.Ticks}/{file.LastWriteTimeUtc.Ticks}"));
        }
        // NUL cannot occur in an executable argument. The output here is always pipe:1.
        return string.Join('\0', parts);
    }

    internal Lease Acquire(string key, LiveOutput output, int video, bool preview,
        Func<string?, Process> start, ILogger logger)
    {
        lock (_gate)
        {
            SharedFlv.Reader? reader = null;
            if (_available.TryGetValue(key, out var encoder) && !encoder.Process.HasExited
                && !encoder.Outputs.Contains(output))
                reader = encoder.Flv.Subscribe();

            if (reader is null)
            {
                var path = preview ? frames.NewEncoderPath() : null;
                encoder = new Encoder(start(path), path, output, logger, new EncoderMeters());
                _available[key] = encoder;
                reader = encoder.Flv.Subscribe()!;
            }
            else
            {
                logger.LogInformation("Reusing FFmpeg encoder {Pid} for {Platform}", encoder!.Process.Id, output.Profile.Platform);
            }

            encoder!.Outputs.Add(output);
            if (encoder.Preview is { } file) frames.UseEncoderFrame(video, file);
            return new Lease(this, key, encoder, reader, output);
        }
    }

    private async Task ReleaseAsync(string key, Encoder encoder, SharedFlv.Reader reader, LiveOutput output)
    {
        lock (_gate)
        {
            encoder.Outputs.Remove(output);
            if (!encoder.Flv.Remove(reader)) return;
            if (_available.TryGetValue(key, out var current) && current == encoder)
                _available.Remove(key);
        }

        try
        {
            FfmpegStreamingSession.KillQuietly(encoder.Process);
            await encoder.Exit.ConfigureAwait(false);
            await encoder.Error.ConfigureAwait(false);
        }
        finally
        {
            encoder.Process.Dispose();
            if (encoder.Preview is { } path) LivePreviewFrames.Discard(path);
        }
    }

    internal sealed class Encoder(Process process, string? preview, LiveOutput output, ILogger logger, EncoderMeters meters)
    {
        internal EncoderMeters Meters { get; } = meters;
        internal Process Process { get; } = process;
        internal string? Preview { get; } = preview;
        internal SharedFlv Flv { get; } = new(process.StandardOutput.BaseStream);
        internal HashSet<LiveOutput> Outputs { get; } = [];
        internal Task<string> Error { get; } = FfmpegProcessLog.ReadAsync(process.StandardError,
            output.Profile.Diagnostics ? logger : null, output.Profile.Name, "encoder", output.OutputUrl, meters);
        internal Task<int> Exit { get; } = ExitCodeAsync(process);

        private static async Task<int> ExitCodeAsync(Process encoder)
        {
            await encoder.WaitForExitAsync().ConfigureAwait(false);
            return encoder.ExitCode;
        }
    }

    internal sealed class Lease(LiveEncoderPool pool, string key, Encoder encoder, SharedFlv.Reader reader, LiveOutput output)
    {
        private readonly Lazy<Task> _release = new(() => pool.ReleaseAsync(key, encoder, reader, output));
        internal Encoder Owner => encoder;
        internal SharedFlv.Reader Source => reader;
        internal Task ReleaseAsync() => _release.Value;
    }
}
