using System.Collections.Concurrent;
using System.Globalization;

namespace Orbis.Stream.Core.Streaming;

/// <summary>Reads FFmpeg progress and named audio probes from the existing stderr pipe.
/// Input indices are stable across publishers, unlike database IDs. Each session maps
/// those indices to its own mixer rows.</summary>
internal sealed class EncoderMeters
{
    private readonly ConcurrentDictionary<int, (double Peak, long At)> _levels = new();
    private long _frames = -1;
    private long _dropped = -1;
    internal long Frames => Interlocked.Read(ref _frames);
    internal long Dropped => Interlocked.Read(ref _dropped);

    internal double? Peak(int index) =>
        _levels.TryGetValue(index, out var value) && Environment.TickCount64 - value.At < 1200 ? value.Peak : null;

    internal bool Accept(string line)
    {
        const string prefix = "[ametadata@orbis";
        const string peak = "lavfi.astats.Overall.Peak_level=";
        var span = line.AsSpan();
        if (span.StartsWith(prefix, StringComparison.Ordinal))
        {
            var end = span.IndexOf(' ');
            var field = span.IndexOf(peak, StringComparison.Ordinal);
            if (end > prefix.Length && field > end && int.TryParse(span[prefix.Length..end], out var index)
                && index is >= 0 and < 1024)
            {
                var raw = span[(field + peak.Length)..];
                if (raw.SequenceEqual("-inf")) _levels[index] = (-100, Environment.TickCount64);
                else if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var db) && double.IsFinite(db))
                    _levels[index] = (db, Environment.TickCount64);
            }
            return true;
        }

        var equals = span.IndexOf('=');
        if (equals <= 0) return false;
        var value = span[(equals + 1)..];
        switch (span[..equals])
        {
            case "frame" when long.TryParse(value, out var frames): Interlocked.Exchange(ref _frames, frames); return true;
            case "drop_frames" when long.TryParse(value, out var dropped): Interlocked.Exchange(ref _dropped, dropped); return true;
            case "fps" or "bitrate" or "total_size" or "out_time_us" or "out_time_ms" or "out_time"
                or "dup_frames" or "speed" or "progress": return true;
            default: return span.StartsWith("stream_", StringComparison.Ordinal);
        }
    }
}
