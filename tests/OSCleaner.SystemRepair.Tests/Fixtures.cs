using OSCleaner.Core;

internal sealed class FixtureClock
{
    public DateTime UtcNow { get; set; } = new(2026, 11, 10, 16, 0, 0, DateTimeKind.Utc);
    public void Advance(TimeSpan duration) => UtcNow += duration;
}

internal sealed class FakeRepairHost(FixtureClock clock) : ISystemRepairHost
{
    private readonly object _gate = new();
    private readonly List<RepairOperation> _calls = [];
    public SystemRepairReadiness Readiness { get; set; } = new(true, false, 10L * 1024 * 1024 * 1024,
        "Synthetic Windows fixture", [], clock.UtcNow);
    public Func<RepairOperation, Task<RepairToolResult>>? OnExecute { get; set; }
    public Dictionary<RepairOperation, string> OutputOverrides { get; } = [];
    public Dictionary<RepairOperation, int?> ExitOverrides { get; } = [];
    public IReadOnlyList<RepairOperation> Calls { get { lock (_gate) return _calls.ToArray(); } }
    public Action? BeforeInspect { get; set; }
    public Action? BeforeLaunch { get; set; }
    public SystemRepairReadiness Inspect() { BeforeInspect?.Invoke(); return Readiness with { CheckedUtc = clock.UtcNow }; }
    public Task<RepairToolResult> ExecuteReviewedAsync(RepairOperation operation, Action beforeLaunch, IProgress<RepairProgress>? progress = null)
    {
        BeforeLaunch?.Invoke();
        beforeLaunch();
        return ExecuteAsync(operation, progress);
    }
    public Task<RepairToolResult> ExecuteAsync(RepairOperation operation, IProgress<RepairProgress>? progress = null)
    {
        lock (_gate) _calls.Add(operation);
        progress?.Report(new(operation, "Synthetic fixture output"));
        return OnExecute?.Invoke(operation) ?? Task.FromResult(Result(operation));
    }
    public RepairToolResult Result(RepairOperation operation, string? output = null, int? exitCode = 0,
        bool truncated = false, string? startError = null) => new(operation, clock.UtcNow, clock.UtcNow,
            ExitOverrides.TryGetValue(operation, out var overriddenExit) ? overriddenExit : exitCode,
            output ?? (OutputOverrides.TryGetValue(operation, out var overridden) ? overridden : DefaultOutput(operation)), truncated, startError);
    public static string DefaultOutput(RepairOperation operation) => operation switch
    {
        RepairOperation.CheckComponentStore or RepairOperation.ScanComponentStore => "The component store is repairable.\r\nThe operation completed successfully.",
        RepairOperation.VerifySystemFiles => "Windows Resource Protection found integrity violations.",
        RepairOperation.RestoreComponentStore => "The restore operation completed successfully.\r\nThe operation completed successfully.",
        RepairOperation.RepairSystemFiles => "Windows Resource Protection found corrupt files and successfully repaired them.",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}

internal sealed class RepairFixture
{
    public FixtureClock Clock { get; } = new();
    public FakeRepairHost Host { get; }
    public SystemRepairEngine Engine { get; }
    public RepairFixture()
    {
        Host = new(Clock);
        Engine = new(Host, () => Clock.UtcNow);
    }
    public Task<SystemRepairReport> Diagnose(params RepairOperation[] operations) => Engine.DiagnoseAsync(operations);
    public async Task<SystemRepairPlan> RestorePlan()
    {
        var report = await Diagnose(RepairOperation.ScanComponentStore);
        return Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    }
}

internal sealed class ThrowAfterReadStream(byte[] bytes) : MemoryStream(bytes)
{
    private bool _read;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_read) throw new IOException("Synthetic stream failure");
        _read = true;
        return base.ReadAsync(buffer, cancellationToken);
    }
}

internal sealed class ThrowingProgress : IProgress<RepairProgress>
{
    public int Calls { get; private set; }
    public void Report(RepairProgress value) { Calls++; throw new InvalidOperationException("Synthetic presentation failure"); }
}
