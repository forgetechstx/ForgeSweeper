using System.ComponentModel;
using System.Diagnostics;

namespace OSCleaner.Core;

/// <summary>
/// A point-in-time view of process working sets. WorkingSetBytes sums readable
/// process working sets (shared pages can be counted more than once); it is not
/// the machine's total physical-memory consumption.
/// </summary>
public sealed record ResourceSnapshot(DateTime CapturedUtc, long WorkingSetBytes,
    IReadOnlyList<ProcessUsage> Processes);

public sealed record ProcessUsage(int Id, string Name, long MemoryBytes,
    bool CanControl, string? BlockReason, long StartTimeUtcTicks = 0,
    double? CpuPercent = null, string ExecutablePath = "");

/// <summary>
/// Read-only resource monitoring. Process control is handled separately; an
/// eligibility result here is an observation, not an authorization to pause a
/// later process with the same PID. The controller must revalidate identity.
/// </summary>
public sealed class ResourceMonitor : IDisposable
{
    private readonly object gate = new();
    private Dictionary<ProcessIdentity, CpuSample> previousSamples = [];
    private bool disposed;

    /// <summary>
    /// Returns up to 50 readable processes, ordered by measured CPU use then
    /// memory. CPU is normalized across logical processors, in the range 0–100;
    /// the first observation of a process has no CPU estimate. Call off the UI
    /// thread because process enumeration and policy checks may briefly block.
    /// </summary>
    public ResourceSnapshot GetSnapshot() => GetSnapshot(null);

    /// <summary>
    /// Includes readable processes with the supplied PIDs in addition to the
    /// first 50, keeping paused processes visible when their CPU usage drops.
    /// Their creation times are still sampled and validated independently.
    /// </summary>
    public ResourceSnapshot GetSnapshot(IEnumerable<int>? includedProcessIds)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var pinnedIds = includedProcessIds?.ToHashSet() ?? [];
            var processes = new List<ProcessUsage>();
            var currentSamples = new Dictionary<ProcessIdentity, CpuSample>();
            long totalBytes = 0;
            var capturedUtc = DateTime.UtcNow;

            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        var id = process.Id;
                        var name = process.ProcessName;
                        var workingSet = Math.Max(0, process.WorkingSet64);
                        totalBytes += workingSet;
                        long startedUtcTicks = 0;
                        double? cpuPercent = null;
                        try
                        {
                            startedUtcTicks = process.StartTime.ToUniversalTime().Ticks;
                            var cpuTicks = process.TotalProcessorTime.Ticks;
                            var measuredAt = Stopwatch.GetTimestamp();
                            var identity = new ProcessIdentity(id, startedUtcTicks);
                            var sample = new CpuSample(cpuTicks, measuredAt);
                            currentSamples[identity] = sample;
                            if (previousSamples.TryGetValue(identity, out var previous))
                                cpuPercent = CalculateCpuPercent(previous, sample, Environment.ProcessorCount);
                        }
                        catch (Exception ex) when (IsProcessReadFailure(ex))
                        {
                            // Keep readable memory information even if CPU or
                            // identity access is denied. Such a row stays blocked
                            // unless policy can verify the sampled identity.
                        }
                        processes.Add(new(id, name, workingSet, false,
                            "Process identity has not been verified.", startedUtcTicks, cpuPercent));
                    }
                    catch (Exception ex) when (IsProcessReadFailure(ex))
                    {
                        // Process lifetime/access races are normal in a monitor.
                    }
                }
            }
            // Drop exited process identities so PID reuse can never inherit a
            // previous process's CPU counters, and the cache remains bounded.
            previousSamples = currentSamples;

            var ordered = processes.OrderByDescending(p => p.CpuPercent ?? 0)
                .ThenByDescending(p => p.MemoryBytes)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Id).ToArray();
            var inspect = ProcessControlPolicy.MonitorInspector();
            var visible = ordered.Take(50).Concat(ordered.Skip(50).Where(p => pinnedIds.Contains(p.Id)))
                .Select(p => ApplyPolicy(p, inspect)).ToArray();
            return new(capturedUtc, totalBytes, visible);
        }
    }

    private static ProcessUsage ApplyPolicy(ProcessUsage process, Func<int, long?, ProcessControlEligibility> inspect)
    {
        if (process.StartTimeUtcTicks == 0) return process;
        try
        {
            var eligibility = inspect(process.Id, process.StartTimeUtcTicks);
            // Some protected identities (self and core Windows PIDs) are
            // rejected before opening a process handle. Preserve that reason
            // without interpreting a deliberately absent timestamp as PID reuse.
            if (!eligibility.CanPause && eligibility.StartTimeUtcTicks == 0)
                return process with { BlockReason = eligibility.BlockReason ?? "This process is protected." };
            if (eligibility.StartTimeUtcTicks != process.StartTimeUtcTicks)
                return process with { BlockReason = "The process changed or exited. Refresh the monitor." };
            return process with
            {
                CanControl = eligibility.CanPause,
                BlockReason = eligibility.BlockReason,
                ExecutablePath = eligibility.ExecutablePath
            };
        }
        catch (Exception ex) when (IsProcessReadFailure(ex))
        {
            return process with { BlockReason = "Process access could not be verified. Refresh the monitor." };
        }
    }

    private static double? CalculateCpuPercent(CpuSample previous, CpuSample current, int processorCount)
    {
        var elapsedCounterTicks = current.MeasuredAt - previous.MeasuredAt;
        var cpuTicks = current.CpuTicks - previous.CpuTicks;
        if (elapsedCounterTicks <= 0 || cpuTicks < 0 || processorCount <= 0) return null;
        var elapsedSeconds = (double)elapsedCounterTicks / Stopwatch.Frequency;
        var cpuSeconds = (double)cpuTicks / TimeSpan.TicksPerSecond;
        return Math.Clamp(100 * cpuSeconds / elapsedSeconds / processorCount, 0, 100);
    }

    private static bool IsProcessReadFailure(Exception ex) => ex is Win32Exception or InvalidOperationException
        or NotSupportedException or UnauthorizedAccessException or ArgumentException or IOException;

    public void Dispose()
    {
        lock (gate) { disposed = true; previousSamples.Clear(); }
    }

    private readonly record struct ProcessIdentity(int Id, long StartTimeUtcTicks);
    private readonly record struct CpuSample(long CpuTicks, long MeasuredAt);
}
