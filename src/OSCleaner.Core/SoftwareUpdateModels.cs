namespace OSCleaner.Core;

public sealed record SoftwareUpdateReadiness(bool Available, bool CanInstall, bool? RestartPending,
    long? SystemDriveFreeBytes, string ProviderVersion, string Detail);
public sealed record SoftwareSource(string Id, string Name, string Type, string Argument,
    string Origin, string TrustLevel, bool Explicit);
public sealed record SoftwareInstalledPackage(string PackageId, string Version, string Channel,
    string InstallerType, string Scope, string Publisher, string Location,
    IReadOnlyList<string> ProductCodes, IReadOnlyList<string> PackageFamilyNames);
public sealed record SoftwareInstaller(string Type, string NestedType, string Scope,
    string Architecture, string Locale, string Elevation, bool RequiresAuthentication);
public sealed record SoftwareAgreement(string Label, string Text, string Url);
public sealed record SoftwareUpdateOffer(string PackageId, string Name, SoftwareInstalledPackage Installed,
    string AvailableVersion, string Channel, string Publisher, SoftwareSource Source,
    SoftwareInstaller Installer, string Description, string License, string LicenseUrl,
    string ReleaseNotesUrl, IReadOnlyList<SoftwareAgreement> Agreements,
    bool UpdateAvailable, bool IsNewer, bool IdentityVerified, bool MetadataComplete, string BlockReason);
public sealed record SoftwareUpdateCheck(IReadOnlyList<SoftwareUpdateOffer> Offers,
    IReadOnlyList<string> Notices, bool Complete, DateTime CheckedUtc);
public sealed record SoftwareUpdatePlan(string Id, SoftwareUpdateOffer Offer, bool AcceptAgreements, DateTime ExpiresUtc);
public enum SoftwareUpdateStatus { Succeeded, Failed, NeedsReview, Cancelled, NotAvailable }
public sealed record SoftwareInstallOutcome(SoftwareUpdateStatus Status, int HResult,
    uint InstallerErrorCode, bool RebootRequired, string Detail);
public sealed record SoftwareUpdateResult(SoftwareUpdateOffer Offer, SoftwareInstalledPackage Before,
    SoftwareInstalledPackage? After, SoftwareInstallOutcome Outcome, DateTime StartedUtc, DateTime CompletedUtc);
public sealed record SoftwareUpdateProgress(string Message);

/// <summary>A fresh exact package resolution on the maintenance worker. Upgrade must recheck
/// fresh pin-aware applicability and reviewed metadata immediately before invoking WinGet.</summary>
public interface ISoftwareUpdateSession : IDisposable
{
    SoftwareUpdateOffer Offer { get; }
    SoftwareInstallOutcome Upgrade(bool acceptAgreements, DateTime reviewExpiresUtc,
        CancellationToken cancellationToken, IProgress<SoftwareUpdateProgress>? progress);
}

/// <summary>No provider bootstrap or source registration. Check never accepts agreements or installs packages.</summary>
public interface ISoftwareUpdateBackend
{
    SoftwareUpdateReadiness Inspect();
    SoftwareUpdateCheck Check(IProgress<SoftwareUpdateProgress>? progress, CancellationToken cancellationToken);
    IDisposable AcquireMaintenance();
    ISoftwareUpdateSession Open(SoftwareUpdateOffer expected);
    SoftwareInstalledPackage? ReadInstalled(SoftwareUpdateOffer expected);
}
