using System.Runtime.CompilerServices;

namespace OSCleaner.Core;

/// <summary>Separates diagnostic evidence from explicit, single-use repair authorizations.</summary>
public sealed class SystemRepairEngine
{
    private readonly ISystemRepairHost _host;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _gate = new();
    private readonly ConditionalWeakTable<SystemRepairReport, Evidence> _reports = new();
    private readonly ConditionalWeakTable<SystemRepairPlan, Authorization> _plans = new();
    private long _generation;
    public static readonly TimeSpan EvidenceLifetime = TimeSpan.FromMinutes(30);
    public const long MinimumRepairFreeBytes = 2L * 1024 * 1024 * 1024;

    public SystemRepairEngine(ISystemRepairHost? host = null, Func<DateTime>? utcNow = null)
    {
        _host = host ?? new WindowsSystemRepairHost();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public SystemRepairReadiness Inspect() => _host.Inspect();

    public async Task<SystemRepairReport> DiagnoseAsync(IReadOnlyList<RepairOperation> operations,
        IProgress<RepairProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        var requested = operations.Distinct().ToArray();
        if (requested.Length == 0 || requested.Any(o => RepairCatalog.Get(o).ChangesSystem))
            throw new ArgumentException("Select at least one diagnostic check. Repair commands cannot run as diagnostics.", nameof(operations));
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var started = _utcNow();
            var readiness = _host.Inspect();
            if (!readiness.IsElevated) throw new InvalidOperationException("Open the administrator repair workspace to run Windows diagnostics.");
            if (readiness.RestartPending == true) throw new InvalidOperationException("Windows reports a pending restart. Restart Windows yourself, then run diagnostics again.");
            var results = new List<RepairDiagnosticResult>();
            var stopped = false;
            foreach (var operation in requested)
            {
                if (cancellationToken.IsCancellationRequested) { stopped = true; break; }
                var current = _host.Inspect();
                if (!current.IsElevated || current.RestartPending == true) { stopped = true; break; }
                // Cancellation stops the next step. Windows servicing is never killed mid-command.
                var tool = await _host.ExecuteAsync(operation, progress).ConfigureAwait(false);
                if (tool.Operation != operation) throw new InvalidOperationException("The diagnostic result does not match its requested operation.");
                var result = new RepairDiagnosticResult(tool, RepairResultInterpreter.Assess(tool));
                results.Add(result);
                if (result.Assessment.Finding is RepairFinding.Failed or RepairFinding.RestartRequired or RepairFinding.Unrepairable)
                { stopped = results.Count < requested.Length; break; }
            }
            var completed = _utcNow();
            var report = new SystemRepairReport(readiness, results.ToArray(), started, completed, stopped);
            lock (_gate)
            {
                _generation++; // A fresh run supersedes earlier review plans in this instance.
                _reports.Add(report, new(results.ToArray(), completed, _generation));
            }
            return report;
        }
        finally { _operation.Release(); }
    }

    public SystemRepairPlan CreatePlan(SystemRepairReport report, RepairOperation operation)
    {
        ArgumentNullException.ThrowIfNull(report);
        var diagnostic = operation switch
        {
            RepairOperation.RestoreComponentStore => RepairOperation.ScanComponentStore,
            RepairOperation.RepairSystemFiles => RepairOperation.VerifySystemFiles,
            _ => throw new ArgumentException("This action is not a supported repair.", nameof(operation))
        };
        lock (_gate)
        {
            if (!_reports.TryGetValue(report, out var evidence) || evidence.Generation != _generation)
                throw new InvalidOperationException("Run fresh diagnostics before reviewing a repair.");
            AssertFresh(evidence.CompletedUtc);
            var result = evidence.Results.LastOrDefault(r => r.Tool.Operation == diagnostic)
                ?? throw new InvalidOperationException("Run the corresponding full diagnostic check before reviewing this repair.");
            AssertFresh(result.Tool.CompletedUtc);
            if (result.Tool.StartError is not null || result.Tool.ExitCode != 0 || result.Tool.OutputTruncated ||
                string.IsNullOrWhiteSpace(result.Tool.Output) ||
                result.Assessment.Finding is not (RepairFinding.IssuesFound or RepairFinding.NeedsReview))
                throw new InvalidOperationException("This diagnostic does not support a repair. Review its output or run a fresh check.");
            if (evidence.Results.Any(r => r.Assessment.Finding == RepairFinding.Unrepairable))
                throw new InvalidOperationException("Windows reported a component store that cannot be repaired by this workflow. Review Windows recovery options.");
            if (operation == RepairOperation.RepairSystemFiles && evidence.Results.Any(r =>
                r.Tool.Operation == RepairOperation.ScanComponentStore && r.Assessment.Finding == RepairFinding.IssuesFound))
                throw new InvalidOperationException("Review the component-store repair first, then run fresh diagnostics before repairing system files.");
            AssertRepairReady(_host.Inspect());
            var now = _utcNow();
            var plan = new SystemRepairPlan(Guid.NewGuid().ToString("N"), operation, result, now,
                result.Tool.CompletedUtc.Add(EvidenceLifetime));
            _plans.Add(plan, new(operation, result.Tool.CompletedUtc, _generation));
            return plan;
        }
    }

    public async Task<RepairDiagnosticResult> RepairAsync(SystemRepairPlan plan,
        IProgress<RepairProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RepairOperation operation;
            DateTime evidenceUtc;
            lock (_gate)
            {
                if (!_plans.TryGetValue(plan, out var authorization) || authorization.Generation != _generation)
                    throw new InvalidOperationException("This repair review is no longer valid. Run fresh diagnostics and review again.");
                AssertFresh(authorization.EvidenceUtc);
                cancellationToken.ThrowIfCancellationRequested();
                AssertRepairReady(_host.Inspect());
                cancellationToken.ThrowIfCancellationRequested();
                AssertFresh(authorization.EvidenceUtc);
                evidenceUtc = authorization.EvidenceUtc;
                operation = authorization.Operation;
                _plans.Remove(plan);
                _generation++; // All outstanding diagnostics/plans become stale before any repair starts.
            }
            var tool = await _host.ExecuteReviewedAsync(operation, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                AssertFresh(evidenceUtc);
            }, progress).ConfigureAwait(false);
            if (tool.Operation != operation) throw new InvalidOperationException("The repair result could not be verified. Review Windows logs and run diagnostics again.");
            return new(tool, RepairResultInterpreter.Assess(tool));
        }
        finally { _operation.Release(); }
    }

    private void AssertFresh(DateTime completed)
    {
        var age = _utcNow() - completed;
        if (age < TimeSpan.Zero || age > EvidenceLifetime)
            throw new InvalidOperationException("Diagnostic evidence is over 30 minutes old or the clock changed. Run diagnostics again.");
    }

    private static void AssertRepairReady(SystemRepairReadiness readiness)
    {
        if (!readiness.IsElevated) throw new InvalidOperationException("Administrator privileges are required for Windows repairs.");
        if (readiness.RestartPending != false)
            throw new InvalidOperationException("A restart is pending or restart status could not be checked. Resolve that before repairing Windows.");
        if (readiness.SystemDriveFreeBytes is null || readiness.SystemDriveFreeBytes < MinimumRepairFreeBytes)
            throw new InvalidOperationException("At least 2 GiB of known free space on the Windows drive is required by this app's repair policy. Windows may require more.");
    }

    private sealed record Evidence(RepairDiagnosticResult[] Results, DateTime CompletedUtc, long Generation);
    private sealed record Authorization(RepairOperation Operation, DateTime EvidenceUtc, long Generation);
}
