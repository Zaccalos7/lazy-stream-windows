using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Orbis.Stream.Core.Streaming;

/// <summary>
/// Sleeps until just before a packet is due, then spins for the remaining fraction
/// of a millisecond. Windows uses a high resolution waitable timer when available.
/// </summary>
public sealed class HybridWaiter : IDisposable
{
    private static readonly long OneMillisecond = Stopwatch.Frequency / 1000;
    private static readonly long SpinMargin = Stopwatch.Frequency / 10_000;

    private readonly ISleeper _sleeper;

    /// <summary>How much later than asked the sleeper wakes, in stopwatch ticks.</summary>
    private readonly long _overshoot;

    private HybridWaiter(ISleeper sleeper, long overshoot)
    {
        _sleeper = sleeper;
        _overshoot = Math.Max(0, overshoot);
    }

    /// <summary>How late a park was measured to wake, for the log.</summary>
    public TimeSpan SleepOvershoot => Stopwatch.GetElapsedTime(0, _overshoot);

    /// <summary>Which sleeper parks the thread: the high resolution timer or a plain sleep.</summary>
    public string SleeperName => _sleeper.Name;

    public static long Now => Stopwatch.GetTimestamp();

    /// <summary>Stopwatch ticks of a duration.</summary>
    public static long Ticks(TimeSpan duration) => (long)(duration.TotalSeconds * Stopwatch.Frequency);

    /// <summary>
    /// A waiter for the calling thread: the most precise sleeper this machine has, measured with a
    /// few one millisecond parks. A scheduling stall must not make every packet spin for milliseconds.
    /// </summary>
    public static HybridWaiter Create()
    {
        ISleeper sleeper = HighResolutionTimer.TryCreate() is { } timer ? timer : new PlainSleeper();

        long worst = 0;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var before = Stopwatch.GetTimestamp();
            sleeper.Sleep(OneMillisecond, CancellationToken.None);
            worst = Math.Max(worst, Stopwatch.GetTimestamp() - before - OneMillisecond);
        }

        return new HybridWaiter(sleeper, worst);
    }

    /// <summary>Returns when the stopwatch reaches <paramref name="target"/>, or at once if it is past.</summary>
    public void WaitUntil(long target, CancellationToken cancellationToken)
    {
        var difference = target - Stopwatch.GetTimestamp();
        if (difference <= 0)
        {
            return;
        }

        var park = difference - SpinMargin - Math.Min(_overshoot, OneMillisecond);
        if (park > 0)
        {
            _sleeper.Sleep(park, cancellationToken);
        }

        var spinner = new SpinWait();
        while (Stopwatch.GetTimestamp() < target)
        {
            cancellationToken.ThrowIfCancellationRequested();
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    public void Dispose() => _sleeper.Dispose();

    private interface ISleeper : IDisposable
    {
        string Name { get; }

        void Sleep(long ticks, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A waitable timer created with CREATE_WAITABLE_TIMER_HIGH_RESOLUTION: due times in 100 ns
    /// units, honoured to a fraction of a millisecond whatever the system timer is set to. It is a
    /// wait handle like any other, so a cancellation wakes it as well.
    /// </summary>
    private sealed class HighResolutionTimer : ISleeper
    {
        private const uint CreateWaitableTimerHighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x1F0003;

        private readonly TimerHandle _timer;
        private CancellationToken _lastToken;
        private WaitHandle[]? _handles;

        private HighResolutionTimer(TimerHandle timer) => _timer = timer;

        public string Name => "high resolution timer";

        public static HighResolutionTimer? TryCreate()
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                var handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return null;
                }

                return new HighResolutionTimer(new TimerHandle(handle));
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        public void Sleep(long ticks, CancellationToken cancellationToken)
        {
            // Negative is relative, in 100 ns units.
            var due = -(long)(ticks * (10_000_000d / Stopwatch.Frequency));
            if (due >= 0 || !SetWaitableTimer(_timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                return;
            }

            if (!cancellationToken.CanBeCanceled)
            {
                _timer.WaitOne();
                return;
            }

            if (_handles is null || _lastToken != cancellationToken)
            {
                _handles = [_timer, cancellationToken.WaitHandle];
                _lastToken = cancellationToken;
            }

            if (WaitHandle.WaitAny(_handles) == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public void Dispose() => _timer.Dispose();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            SafeWaitHandle timer,
            ref long dueTime,
            int period,
            IntPtr completionRoutine,
            IntPtr completionArgument,
            [MarshalAs(UnmanagedType.Bool)] bool resume);

        private sealed class TimerHandle : WaitHandle
        {
            public TimerHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
        }
    }

    /// <summary>
    /// A sleep in whole milliseconds. On Linux that is nanosleep and wakes on time; on a Windows
    /// without the high resolution timer the system timer is raised to one millisecond for as long
    /// as the waiter lives, which is what every streaming application does.
    /// </summary>
    private sealed class PlainSleeper : ISleeper
    {
        private readonly TimerResolution _resolution = TimerResolution.Raise();

        public string Name => "sleep";

        public void Sleep(long ticks, CancellationToken cancellationToken)
        {
            var milliseconds = (int)(ticks * 1000 / Stopwatch.Frequency);
            if (milliseconds < 1)
            {
                return;
            }

            if (cancellationToken.CanBeCanceled)
            {
                if (cancellationToken.WaitHandle.WaitOne(milliseconds))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            else
            {
                Thread.Sleep(milliseconds);
            }
        }

        public void Dispose() => _resolution.Dispose();
    }
}

/// <summary>
/// Asks Windows for a one millisecond system timer while a live is paced, and gives it back after.
/// Only the fallback sleeper needs it; elsewhere the timer is already fine and this does nothing.
/// </summary>
public sealed class TimerResolution : IDisposable
{
    private readonly bool _raised;

    private TimerResolution(bool raised) => _raised = raised;

    public static TimerResolution Raise()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new TimerResolution(false);
        }

        try
        {
            return new TimerResolution(TimeBeginPeriod(1) == 0);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return new TimerResolution(false);
        }
    }

    public void Dispose()
    {
        if (_raised)
        {
            TimeEndPeriod(1);
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}
