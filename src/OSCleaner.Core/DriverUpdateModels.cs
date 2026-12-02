namespace OSCleaner.Core;

public sealed record DriverDevice(string InstanceId, string Name, string ClassName, string ClassGuid,
    IReadOnlyList<string> HardwareIds, IReadOnlyList<string> CompatibleIds,
    string InfName, string Version, string Provider, string DriverDate, string ServiceName,
    int? ServiceStart, bool? HasBootFlags, bool? HasFilters, bool IsStarted, bool MetadataComplete);

public sealed record DriverInventory(IReadOnlyList<DriverDevice> Devices, IReadOnlyList<string> Notices,
    bool Complete, DateTime CapturedUtc);

public sealed record DriverMatch(string HardwareId, string ClassName, string Provider, string Model);
public sealed record DriverOffer(string UpdateId, int Revision, string Title, string Provider,
    string DriverDate, IReadOnlyList<DriverMatch> Entries, bool HasBundledUpdates,
    bool RequiresInteraction, bool EulaAccepted, string EulaText, bool MetadataComplete, string SourceIdentity = "");
public sealed record DriverSearch(IReadOnlyList<DriverOffer> Offers, IReadOnlyList<string> Notices,
    string Source, bool Complete, DateTime CapturedUtc, string SourceBlockReason = "", bool SourceVerified = false);
public sealed record DriverCandidate(DriverOffer Offer, DriverDevice? Device, bool CanInstall, string Reason);
public sealed record DriverScan(DriverInventory Inventory, DriverSearch Search,
    IReadOnlyList<DriverCandidate> Candidates, DateTime CompletedUtc);
public sealed record DriverInstallPlan(string Id, DriverOffer Offer, DriverDevice Device,
    bool AcceptLicense, DateTime ExpiresUtc);
public sealed record DriverRollbackPlan(string Id, DriverDevice Device, DateTime ExpiresUtc);

public enum DriverActionStatus { Succeeded, Failed, Partial, NotAvailable, Cancelled, NeedsReview }
public sealed record DriverActionResult(DriverActionStatus Status, int HResult, bool RebootRequired, string Detail);
public sealed record DriverBackupFile(string RelativePath, long Length, string Sha256);
public sealed record DriverInfIdentity(string Name, string Sha256);
public sealed record DriverBackup(string DirectoryPath, string InfName, IReadOnlyList<DriverBackupFile> Files, DateTime CreatedUtc)
{
    // Omit the property for pre-0.13.1 backups so their original manifest bytes still verify.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DriverInfIdentity? OriginalInf { get; init; }
}
public sealed record DriverInstallResult(DriverOffer Offer, DriverDevice Before, DriverDevice? After,
    DriverBackup? Backup, DriverActionResult Result, DateTime StartedUtc, DateTime CompletedUtc);
public sealed record DriverRollbackResult(DriverDevice Before, DriverDevice? After,
    DriverActionResult Result, DateTime StartedUtc, DateTime CompletedUtc, DriverBackup? Backup = null);
public sealed record DriverProgress(string Message);

/// <summary>One freshly resolved Windows Update package, owned by a single worker thread.</summary>
public interface IDriverPackageSession : IDisposable
{
    DriverOffer Offer { get; }
    DriverActionResult Download(bool acceptLicense);
    DriverActionResult Install(Action authorizeStart);
}

/// <summary>Fixture boundary. Production uses only Windows inventory, Windows Update and native rollback.</summary>
public interface IDriverUpdateBackend
{
    SystemRepairReadiness Inspect();
    DriverInventory Inventory();
    DriverSearch Search();
    IDisposable AcquireMaintenance();
    IDriverPackageSession OpenUpdate(DriverOffer expected);
    DriverBackup Export(DriverDevice expected, string backupRoot);
    bool VerifyBackup(DriverBackup backup);
    DriverActionResult Rollback(DriverDevice expected, nint parentWindow, Action authorizeStart);
}
