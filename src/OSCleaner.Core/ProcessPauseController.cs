using System.Diagnostics;

namespace OSCleaner.Core;

public sealed record PausedProcessInfo(int ProcessId, long StartTimeUtcTicks, string Name,
    string ExecutablePath, DateTime PausedUtc, DateTime ResumeAtUtc);

/// <summary>
/// Owns bounded, manual pauses. The sole state-change handle stays in this process:
/// Windows releases that pause if its owner terminates. A dedicated managed thread
/// releases expired pauses even when the desktop UI is blocked.
/// </summary>
public sealed class ProcessPauseController : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, ActivePause> _paused = [];
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread _expiryThread;
    private bool _disposed;

    public static bool IsSupported => WindowsProcessPauseLease.IsSupported;
    public static string? UnavailableReason => WindowsProcessPauseLease.UnavailableReason;
    public static TimeSpan MaximumPauseDuration => TimeSpan.FromHours(1);

    public ProcessPauseController()
    {
        _expiryThread = new Thread(WatchExpirations)
        {
            IsBackground = true,
            Name = "ForgeSweeper pause expiry"
        };
        _expiryThread.Start();
    }

    public PausedProcessInfo Pause(int processId, long expectedStartTimeUtcTicks, TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1) || duration > MaximumPauseDuration)
            throw new ArgumentOutOfRangeException(nameof(duration), "A pause must last between one second and one hour.");
        if (expectedStartTimeUtcTicks <= 0)
            throw new ArgumentException("Refresh the app list before pausing a process.", nameof(expectedStartTimeUtcTicks));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsSupported) throw new PlatformNotSupportedException(UnavailableReason);
            RemoveExpiredOrExited();
            if (_paused.TryGetValue(processId, out var existing))
            {
                if (existing.Info.StartTimeUtcTicks != expectedStartTimeUtcTicks)
                    throw new InvalidOperationException("The selected process has changed. Refresh the list.");
                return existing.Info; // Repeated clicks must never stack suspension counts.
            }
        }
        // Eligibility and the lease acquire enumerate processes and the service control
        // manager; keep those slow calls off the UI's lock.
        var eligibility = ProcessControlPolicy.Inspect(processId, expectedStartTimeUtcTicks);
        if (!eligibility.CanPause)
            throw new InvalidOperationException(eligibility.BlockReason ?? "This process cannot be paused.");

        // The lease independently checks creation time and executable path on the
        // same native process handle that it uses for the state change.
        var lease = WindowsProcessPauseLease.Acquire(processId, expectedStartTimeUtcTicks, eligibility.ExecutablePath);
        var added = false;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_paused.TryGetValue(processId, out var existing))
                {
                    if (existing.Info.StartTimeUtcTicks != expectedStartTimeUtcTicks)
                        throw new InvalidOperationException("The selected process has changed. Refresh the list.");
                    return existing.Info; // Another caller paused it first; release the extra lease in finally.
                }
                var now = DateTime.UtcNow;
                var info = new PausedProcessInfo(processId, expectedStartTimeUtcTicks, eligibility.Name,
                    eligibility.ExecutablePath, now, now + duration);
                _paused.Add(processId, new(info, lease, Stopwatch.GetTimestamp(), duration));
                added = true;
                return info;
            }
        }
        finally
        {
            if (!added) lease.Dispose();
        }
    }

    /// <summary>Only releases the exact process identity paused by this controller.</summary>
    public bool Resume(int processId, long expectedStartTimeUtcTicks)
    {
        lock (_gate)
        {
            if (!_paused.TryGetValue(processId, out var pause) || pause.Info.StartTimeUtcTicks != expectedStartTimeUtcTicks)
                return false;
            pause.Lease.Resume();
            _paused.Remove(processId);
            return true;
        }
    }

    public int ResumeAll()
    {
        lock (_gate)
        {
            var count = _paused.Count;
            foreach (var pause in _paused.Values) pause.Lease.Dispose();
            _paused.Clear();
            return count;
        }
    }

    public IReadOnlyList<PausedProcessInfo> GetPausedProcesses()
    {
        lock (_gate)
        {
            RemoveExpiredOrExited();
            return _paused.Values.Select(p => p.Info).OrderBy(p => p.PausedUtc).ToArray();
        }
    }

    private void WatchExpirations()
    {
        while (!_stop.Wait(TimeSpan.FromMilliseconds(250)))
        {
            lock (_gate)
            {
                if (_disposed) return;
                RemoveExpiredOrExited();
            }
        }
    }

    private void RemoveExpiredOrExited()
    {
        foreach (var pair in _paused.ToArray())
        {
            var pause = pair.Value;
            if (Stopwatch.GetElapsedTime(pause.StartTimestamp) < pause.Duration && !pause.Lease.HasExited) continue;
            pause.Lease.Dispose();
            _paused.Remove(pair.Key);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Set();
            ResumeAll();
        }
        _expiryThread.Join();
        _stop.Dispose();
    }

    private sealed record ActivePause(PausedProcessInfo Info, WindowsProcessPauseLease Lease,
        long StartTimestamp, TimeSpan Duration);
}
