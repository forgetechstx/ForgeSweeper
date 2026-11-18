namespace OSCleaner.Core;

public enum RepairOperation { CheckComponentStore, ScanComponentStore, VerifySystemFiles, RestoreComponentStore, RepairSystemFiles }
public enum RepairFinding { Healthy, IssuesFound, Repaired, Unrepairable, RestartRequired, NeedsReview, Failed }

public sealed record RepairCommand(RepairOperation Operation, string Name, string FileName,
    IReadOnlyList<string> Arguments, bool ChangesSystem, string Description)
{
    public string DisplayCommand => FileName + " " + string.Join(" ", Arguments);
}

public sealed record SystemRepairReadiness(bool IsElevated, bool? RestartPending, long? SystemDriveFreeBytes,
    string WindowsVersion, IReadOnlyList<string> Notices, DateTime CheckedUtc);

public sealed record RepairToolResult(RepairOperation Operation, DateTime StartedUtc, DateTime CompletedUtc,
    int? ExitCode, string Output, bool OutputTruncated = false, string? StartError = null);

public sealed record RepairAssessment(RepairFinding Finding, string Summary);
public sealed record RepairDiagnosticResult(RepairToolResult Tool, RepairAssessment Assessment);
public sealed record SystemRepairReport(SystemRepairReadiness Readiness, IReadOnlyList<RepairDiagnosticResult> Results,
    DateTime StartedUtc, DateTime CompletedUtc, bool StoppedEarly = false);
public sealed record SystemRepairPlan(string Id, RepairOperation Operation, RepairDiagnosticResult Evidence,
    DateTime CreatedUtc, DateTime ExpiresUtc);
public sealed record RepairProgress(RepairOperation Operation, string Message);

/// <summary>Injectable boundary used by fixture tests; production launches only catalogued Windows tools.</summary>
public interface ISystemRepairHost
{
    SystemRepairReadiness Inspect();
    Task<RepairToolResult> ExecuteReviewedAsync(RepairOperation operation, Action beforeLaunch, IProgress<RepairProgress>? progress = null)
    {
        beforeLaunch();
        return ExecuteAsync(operation, progress);
    }
    Task<RepairToolResult> ExecuteAsync(RepairOperation operation, IProgress<RepairProgress>? progress = null);
}
