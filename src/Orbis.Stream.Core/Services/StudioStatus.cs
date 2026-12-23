using Orbis.Stream.Core.Streaming;
using Orbis.Stream.Core.SystemInfo;

namespace Orbis.Stream.Core.Services;

/// <summary>One shared CPU sample for all open windows. The active preview selects
/// the channel, otherwise the most recent on-air session supplies delivery data.</summary>
public sealed class StudioStatus(StreamingSessionRegistry sessions, RecordingService recording, ISystemInfoProvider system)
{
    private readonly object _gate = new();
    private long _nextCpu;
    private int _cpu;

    private int Cpu()
    {
        lock (_gate)
        {
            if (Environment.TickCount64 >= _nextCpu)
            {
                _cpu = system.GetCpuPercent();
                _nextCpu = Environment.TickCount64 + 4000;
            }
            return _cpu;
        }
    }

    internal object Read(int? watched)
    {
        var running = sessions.Running;
        var live = watched.HasValue ? running.FirstOrDefault(x => x.VideoPkid == watched)
            : running.FirstOrDefault(x => !x.IsStandby && x.IsPublishing) ?? running.FirstOrDefault();
        var rec = recording.IsRecording ? recording.Snapshot() : null;
        var publishing = live is { IsStandby: false, IsPublishing: true };
        var start = live?.PublishStart ?? 0;
        return new
        {
            cpu = Cpu(),
            active = publishing,
            connected = live?.IsPublishing,
            elapsed = publishing && start > 0 ? Math.Max(0, Environment.TickCount64 - start) : 0,
            rec = rec?.ElapsedMilliseconds,
            fps = publishing ? live?.Output.FrameRate : rec?.FrameRate,
            dropped = live?.Meters.Dropped,
            frames = live?.Meters.Frames,
            bytes = live?.SentBytes,
            start
        };
    }

    internal Dictionary<int, double?> Levels(int? watched)
    {
        Dictionary<int, double?> levels = [];
        if (sessions.Watched(watched) is not { IsPublishing: true } session) return levels;
        for (var index = 0; index < session.MixerInputs.Count; index++)
            if (session.MixerInputs[index].MixerSourceId is { } id) levels[id] = session.Meters.Peak(index);
        return levels;
    }
}
