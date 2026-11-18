using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Management.Deployment;
using OSCleaner.Core;
using Windows.System;

namespace OSCleaner.Windows;

/// <summary>Uses the existing registered WinGet out-of-process server. Never registers,
/// repairs, bootstraps, or installs a provider, and never changes its sources or settings.</summary>
public sealed class WindowsSoftwareUpdateBackend : ISoftwareUpdateBackend
{
    private const string SourceId = "Microsoft.Winget.Source_8wekyb3d8bbwe";
    private const int SearchLimit = 4096;

    public SoftwareUpdateReadiness Inspect()
    {
        var state = new WindowsSystemRepairHost().Inspect();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return new(false, false, state.RestartPending, state.SystemDriveFreeBytes, "", "Software updates require Windows 10 version 2004 or later.");
        if (state.IsElevated)
            return new(false, false, state.RestartPending, state.SystemDriveFreeBytes, "", "Open ForgeSweeper normally to use the existing per-user WinGet provider. This integration does not activate WinGet from an elevated app.");
        try
        {
            var manager = CreateManager();
            var source = GetSource(manager);
            _ = ReadSource(source.Info);
            var native = RuntimeInformation.OSArchitecture == Architecture.X64 && RuntimeInformation.ProcessArchitecture == Architecture.X64;
            return new(true, native, state.RestartPending, state.SystemDriveFreeBytes, manager.Version,
                native ? "Existing WinGet is available. An explicit check refreshes the official community catalog; no application installer is downloaded until you approve an update."
                : "Software installation requires native x64 Windows and the x64 portable app.");
        }
        catch (Exception error)
        {
            return new(false, false, state.RestartPending, state.SystemDriveFreeBytes, "",
                "Software updates are unavailable: " + ErrorText(error) + " ForgeSweeper does not install, register, or repair WinGet.");
        }
    }

    public SoftwareUpdateCheck Check(IProgress<SoftwareUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        var offers = new List<SoftwareUpdateOffer>();
        var notices = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, "Refreshing the existing official WinGet catalog. No application installer is downloaded during this check.");
            var context = Connect(refresh: true);
            cancellationToken.ThrowIfCancellationRequested();
            var packages = Find(context.Composite, null, null, SearchLimit);
            foreach (var package in packages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (package.InstalledVersion is null || !package.IsUpdateAvailable) continue;
                try { offers.Add(BuildOffer(context, package).Offer); }
                catch (Exception error)
                {
                    notices.Add($"{package.Id}: update metadata could not be safely resolved: {ErrorText(error)}");
                }
            }
            if (offers.GroupBy(o => o.PackageId, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1))
                throw new InvalidOperationException("Multiple installed packages share an update identity. This check cannot authorize installations.");
            notices.Add("Only uniquely identified installed applications from the existing official community source are eligible. Missing, pinned, unsupported, or ambiguous packages may not appear.");
            notices.Add("WinGet validates the downloaded installer against its catalog hash. This API does not expose the installer URL or hash for binding them into your review.");
            return new(offers, notices, true, DateTime.UtcNow);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            notices.Add("Software update check did not complete: " + ErrorText(error));
            return new(offers, notices, false, DateTime.UtcNow);
        }
    }

    public IDisposable AcquireMaintenance() => new WindowsDriverBackend().AcquireMaintenance();

    public ISoftwareUpdateSession Open(SoftwareUpdateOffer expected)
    {
        var resolved = Resolve(expected.PackageId);
        if (!SoftwareUpdatePolicy.SameOffer(expected, resolved.Offer))
            throw new InvalidOperationException("The installed application, available update, source, installer, or terms changed. Run another check and review the new result.");
        return new Session(this, resolved.Offer);
    }

    public SoftwareInstalledPackage? ReadInstalled(SoftwareUpdateOffer expected)
    {
        var context = Connect(refresh: false);
        var matches = Find(context.Composite, PackageMatchField.Id, expected.PackageId, 2);
        if (matches.Count != 1 || matches[0].InstalledVersion is null) return null;
        var package = matches[0];
        var installed = ReadInstalledPackage(package);
        return ProveIdentity(context, package, installed) ? installed : null;
    }

    private static PackageManager CreateManager()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("Windows 10 version 2004 or later is required.");
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Open ForgeSweeper normally; elevated WinGet activation is not supported by this integration.");
        WinGetMetadata.EnsureAvailable();
        // The pinned NuGet DLL is an activation factory, not an in-process package
        // manager. Its default activation targets the existing registered server.
        var manager = new PackageManager();
        if (!Version.TryParse(manager.Version.TrimStart('v'), out var version) || version < new Version(1, 29))
            throw new InvalidOperationException("The installed WinGet API is older than the supported 1.29 interface.");
        return manager;
    }

    private static PackageCatalogReference GetSource(PackageManager manager)
    {
        var sources = Snapshot(manager.GetPackageCatalogs(), 128).Where(source =>
            string.Equals(source.Info.Id, SourceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source.Info.Name, "winget", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sources.Length != 1)
            throw new InvalidOperationException("A single existing official winget source could not be verified. No sources were added or changed.");
        _ = ReadSource(sources[0].Info);
        return sources[0];
    }

    private static SoftwareSource ReadSource(PackageCatalogInfo source)
    {
        if (!string.Equals(source.Id, SourceId, StringComparison.Ordinal) ||
            !string.Equals(source.Name, "winget", StringComparison.Ordinal) ||
            !string.Equals(source.Type, "Microsoft.PreIndexed.Package", StringComparison.Ordinal) ||
            !string.Equals(source.Argument, "https://cdn.winget.microsoft.com/cache", StringComparison.Ordinal) ||
            source.Origin != PackageCatalogOrigin.Predefined || source.TrustLevel != PackageCatalogTrustLevel.Trusted || source.Explicit)
            throw new InvalidOperationException("The existing source is not the supported default trusted official WinGet catalog. Custom, managed, and replacement sources are not used.");
        return new(source.Id, source.Name, source.Type, source.Argument, source.Origin.ToString(), source.TrustLevel.ToString(), source.Explicit);
    }

    private static void RequireNoSourceAgreements(PackageCatalogReference source)
    {
        source.AcceptSourceAgreements = false;
        source.PackageCatalogBackgroundUpdateInterval = TimeSpan.Zero;
        if (source.SourceAgreements.Count != 0)
            throw new InvalidOperationException("This source requires agreements. ForgeSweeper cannot accept source agreements or change WinGet settings; the update check is blocked.");
        if (source.AuthenticationInfo.AuthenticationType != AuthenticationType.None)
            throw new InvalidOperationException("Sources requiring authentication are not supported.");
    }

    private static Context Connect(bool refresh)
    {
        var manager = CreateManager();
        var source = GetSource(manager);
        var snapshot = ReadSource(source.Info);
        RequireNoSourceAgreements(source);
        if (refresh)
        {
            var result = source.RefreshPackageCatalogAsync().AsTask().GetAwaiter().GetResult();
            if (result.Status != RefreshPackageCatalogStatus.Ok || Failed(result.ExtendedErrorCode))
                throw new InvalidOperationException($"Catalog refresh failed ({result.Status}, {Code(result.ExtendedErrorCode)}).", result.ExtendedErrorCode);
            source = GetSource(manager);
            if (ReadSource(source.Info) != snapshot)
                throw new InvalidOperationException("The update source changed during the catalog refresh.");
            RequireNoSourceAgreements(source);
        }
        var remote = ConnectCatalog(source);
        if (ReadSource(remote.Info) != snapshot)
            throw new InvalidOperationException("The connected catalog differs from the verified source.");
        var options = new CreateCompositePackageCatalogOptions { CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs };
        options.Catalogs.Add(source);
        var composite = ConnectCatalog(manager.CreateCompositePackageCatalog(options));
        var local = ConnectCatalog(manager.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages));
        if (ReadSource(GetSource(manager).Info) != snapshot)
            throw new InvalidOperationException("The configured update source changed while connecting.");
        return new(manager, snapshot, remote, local, composite);
    }

    private static PackageCatalog ConnectCatalog(PackageCatalogReference reference)
    {
        var connected = reference.Connect();
        if (connected.Status != ConnectResultStatus.Ok || Failed(connected.ExtendedErrorCode) || connected.PackageCatalog is null)
            throw new InvalidOperationException($"Catalog connection failed ({connected.Status}, {Code(connected.ExtendedErrorCode)}). No source agreements were accepted.", connected.ExtendedErrorCode);
        return connected.PackageCatalog;
    }

    private static IReadOnlyList<CatalogPackage> Find(PackageCatalog catalog, PackageMatchField? field, string? value, int limit)
    {
        var options = new FindPackagesOptions { ResultLimit = (uint)limit };
        if (field is not null)
            options.Filters.Add(new PackageMatchFilter { Field = field.Value, Option = PackageFieldMatchOption.EqualsCaseInsensitive, Value = value! });
        var found = catalog.FindPackages(options);
        if (found.Status != FindPackagesResultStatus.Ok || Failed(found.ExtendedErrorCode))
            throw new InvalidOperationException($"Package lookup failed ({found.Status}, {Code(found.ExtendedErrorCode)}).", found.ExtendedErrorCode);
        if (found.WasLimitExceeded)
            throw new InvalidOperationException("Package lookup was truncated; unique installed identity cannot be established.");
        return Snapshot(found.Matches).Select(match => match.CatalogPackage).ToArray();
    }

    private static Resolved Resolve(string packageId)
    {
        var context = Connect(refresh: false);
        var matches = Find(context.Composite, PackageMatchField.Id, packageId, 2);
        if (matches.Count != 1 || !string.Equals(matches[0].Id, packageId, StringComparison.Ordinal))
            throw new InvalidOperationException("The reviewed package no longer has exactly one installed match.");
        return BuildOffer(context, matches[0]);
    }

    private static Resolved BuildOffer(Context context, CatalogPackage package)
    {
        // This must be a newly queried composite. IsUpdateAvailable and its default
        // version apply WinGet applicability/pin selection; arbitrary AvailableVersions
        // are not used to choose an update, even if their versions are higher.
        if (package.InstalledVersion is null || !package.IsUpdateAvailable || package.DefaultInstallVersion is null)
            throw new InvalidOperationException("WinGet no longer offers an applicable update for this installed package.");
        var installed = ReadInstalledPackage(package);
        var version = package.DefaultInstallVersion;
        var keys = Snapshot(package.AvailableVersions).Where(key => key.Version == version.Version && key.Channel == version.Channel && key.PackageCatalogId == context.Source.Id).ToArray();
        if (keys.Length != 1 || ReadSource(version.PackageCatalog.Info) != context.Source)
            throw new InvalidOperationException("The exact update version and its official source could not be uniquely bound.");
        var key = keys[0];
        var options = NewOptions(key, installed.Scope, installed.InstallerType);
        if (!version.HasApplicableInstaller(options))
            throw new InvalidOperationException("There is no installer matching the installed package's exact scope and installer type.");
        var installer = version.GetApplicableInstaller(options);
        if (installer is null) throw new InvalidOperationException("WinGet did not expose an applicable installer.");
        var installerSnapshot = ReadInstaller(installer);
        var metadata = version.GetCatalogPackageMetadata();
        var offer = new SoftwareUpdateOffer(package.Id, package.Name, installed, version.Version, version.Channel,
            version.Publisher, context.Source, installerSnapshot, metadata.Description, metadata.License, metadata.LicenseUrl,
            metadata.ReleaseNotesUrl, Snapshot(metadata.Agreements, 100).Select(agreement => new SoftwareAgreement(agreement.Label, agreement.Text, agreement.Url)).ToArray(),
            true, version.CompareToVersion(installed.Version) == CompareResult.Greater, ProveIdentity(context, package, installed), true, "");
        return new(context.Manager, package, key, offer);
    }

    private static SoftwareInstalledPackage ReadInstalledPackage(CatalogPackage package)
    {
        var installed = package.InstalledVersion ?? throw new InvalidOperationException("The application is no longer installed.");
        var type = installed.GetMetadata(PackageVersionMetadataField.InstallerType);
        type = string.Equals(type, "appx", StringComparison.OrdinalIgnoreCase) ? "Msix"
            : Enum.TryParse<PackageInstallerType>(type, true, out var parsedType) ? parsedType.ToString() : "Unknown";
        var scope = installed.GetMetadata(PackageVersionMetadataField.InstalledScope);
        scope = scope.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User"
            : scope.Equals("machine", StringComparison.OrdinalIgnoreCase) || scope.Equals("system", StringComparison.OrdinalIgnoreCase) ? "System" : "Unknown";
        return new(installed.Id, installed.Version, installed.Channel, type, scope,
            installed.GetMetadata(PackageVersionMetadataField.PublisherDisplayName), installed.GetMetadata(PackageVersionMetadataField.InstalledLocation),
            Tokens(installed.ProductCodes), Tokens(installed.PackageFamilyNames));
    }

    private static SoftwareInstaller ReadInstaller(PackageInstallerInfo installer) =>
        new(installer.InstallerType.ToString(), installer.NestedInstallerType.ToString(), installer.Scope.ToString(),
            installer.Architecture.ToString(), installer.Locale, installer.ElevationRequirement.ToString(),
            installer.AuthenticationInfo.AuthenticationType != AuthenticationType.None);

    private static string[] Tokens(IReadOnlyList<string> values)
    {
        var snapshot = Snapshot(values, 128);
        if (snapshot.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl)))
            throw new InvalidOperationException("The installed package identity is malformed or too large to verify.");
        return snapshot.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static T[] Snapshot<T>(IReadOnlyList<T> values, int maximum = SearchLimit)
    {
        // WinGet's out-of-process IVectorView supports indexed access even when
        // the additional generic IIterable interface cannot be marshaled by an
        // unpackaged caller. Do not invoke LINQ/foreach directly on WinRT views.
        var count = values.Count;
        if (count < 0 || count > maximum)
            throw new InvalidOperationException("WinGet returned more metadata than can be safely reviewed.");
        var snapshot = new T[count];
        for (var index = 0; index < count; index++) snapshot[index] = values[index];
        return snapshot;
    }

    private static bool ProveIdentity(Context context, CatalogPackage package, SoftwareInstalledPackage installed)
    {
        var proved = false;
        foreach (var (field, values) in new[] { (PackageMatchField.ProductCode, installed.ProductCodes), (PackageMatchField.PackageFamilyName, installed.PackageFamilyNames) })
        {
            foreach (var value in values)
            {
                var remote = Find(context.Remote, field, value, 2);
                var local = Find(context.Local, field, value, 2);
                // Multiple remote or local matches are ambiguous even when one
                // happens to have the reviewed display name or canonical id.
                if (remote.Count > 1 || local.Count != 1) return false;
                if (local[0].InstalledVersion is null) return false;
                var localInstalled = ReadInstalledPackage(local[0]);
                if (!SoftwareUpdatePolicy.SameInstalled(installed, localInstalled)) return false;
                if (remote.Count == 1)
                {
                    if (!string.Equals(remote[0].Id, package.Id, StringComparison.Ordinal)) return false;
                    proved = true;
                }
            }
        }
        return proved;
    }

    private static InstallOptions NewOptions(PackageVersionId key, string scope, string type)
    {
        if (!Enum.TryParse<PackageInstallScope>(scope, out var parsedScope) || parsedScope is not (PackageInstallScope.User or PackageInstallScope.System))
            throw new InvalidOperationException("The installed scope is unknown; an update cannot be targeted safely.");
        if (!Enum.TryParse<PackageInstallerType>(type, out var parsedType) || parsedType is not
            (PackageInstallerType.Msi or PackageInstallerType.Wix or PackageInstallerType.Exe or PackageInstallerType.Inno or PackageInstallerType.Nullsoft or PackageInstallerType.Burn or PackageInstallerType.Msix))
            throw new InvalidOperationException("This installed package type is not supported for reviewed updates.");
        return new InstallOptions
        {
            PackageVersionId = key, PackageInstallScope = parsedScope, InstallerType = parsedType,
            PackageInstallMode = PackageInstallMode.Silent, SkipDependencies = true,
            AcceptPackageAgreements = false, AllowHashMismatch = false, AllowUpgradeToUnknownVersion = false,
            Force = false, BypassIsStoreClientBlockedPolicyCheck = false
        };
    }

    private sealed class Session(WindowsSoftwareUpdateBackend backend, SoftwareUpdateOffer offer) : ISoftwareUpdateSession
    {
        private bool _disposed;
        private bool _used;
        public SoftwareUpdateOffer Offer { get; } = offer;

        public SoftwareInstallOutcome Upgrade(bool acceptAgreements, DateTime reviewExpiresUtc, CancellationToken cancellationToken, IProgress<SoftwareUpdateProgress>? progress)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_used) throw new InvalidOperationException("This reviewed update session was already used.");
            _used = true;
            if (cancellationToken.IsCancellationRequested)
                return new(SoftwareUpdateStatus.Cancelled, 0, 0, false, "Cancelled before starting installation. No installer was requested.");
            Resolved current;
            InstallOptions options;
            try
            {
                var readiness = backend.Inspect();
                if (!readiness.Available || !readiness.CanInstall || readiness.RestartPending != false ||
                    readiness.SystemDriveFreeBytes is null || readiness.SystemDriveFreeBytes < SoftwareUpdatePolicy.MinimumFreeBytes)
                    throw new InvalidOperationException("Software installation readiness changed. " + readiness.Detail);
                current = Resolve(Offer.PackageId);
                if (!SoftwareUpdatePolicy.SameOffer(Offer, current.Offer))
                    throw new InvalidOperationException("The update changed after review. Check and review it again before installation.");
                var blocked = SoftwareUpdatePolicy.GetBlockReason(current.Offer);
                if (!string.IsNullOrEmpty(blocked)) throw new InvalidOperationException(blocked);
                if (current.Offer.Agreements.Count != 0 && !acceptAgreements)
                    throw new InvalidOperationException("The reviewed package agreements were not accepted.");
                options = NewOptions(current.Key, current.Offer.Installed.Scope, current.Offer.Installer.Type);
                if (!Enum.TryParse<ProcessorArchitecture>(current.Offer.Installer.Architecture, out var architecture) || architecture == ProcessorArchitecture.Unknown)
                    throw new InvalidOperationException("The reviewed installer architecture is unsupported.");
                options.AllowedArchitectures.Clear();
                options.AllowedArchitectures.Add(architecture);
                options.AcceptPackageAgreements = acceptAgreements;
                var finalInstaller = current.Package.DefaultInstallVersion.GetApplicableInstaller(options);
                if (finalInstaller is null || ReadInstaller(finalInstaller) != current.Offer.Installer)
                    throw new InvalidOperationException("The installer selected with the final version, scope, type, and architecture constraints differs from the reviewed installer.");
                Report(progress, "Starting the reviewed update. Once WinGet starts, the operation is allowed to finish.");
            }
            catch (Exception error)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new(SoftwareUpdateStatus.Cancelled, 0, 0, false, "Cancelled before starting installation. No installer was requested.");
                return new(SoftwareUpdateStatus.Failed, error.HResult, 0, false,
                    "Installation was not started because revalidation failed. " + ErrorText(error));
            }
            if (cancellationToken.IsCancellationRequested)
                return new(SoftwareUpdateStatus.Cancelled, 0, 0, false, "Cancelled during revalidation, before starting installation. No installer was requested.");
            if (reviewExpiresUtc.Kind != DateTimeKind.Utc || DateTime.UtcNow >= reviewExpiresUtc)
                return new(SoftwareUpdateStatus.Failed, 0, 0, false, "The installation review expired during revalidation. Installation was not started. Check and review the update again.");
            try
            {
                // There is deliberately no cancellation, timeout, force, custom
                // command line, hash bypass, provider install, or source acceptance.
                var operation = current.Manager.UpgradePackageAsync(current.Package, options);
                var result = operation.AsTask().GetAwaiter().GetResult();
                var hr = result.ExtendedErrorCode?.HResult ?? 0;
                var status = result.Status == InstallResultStatus.Ok && hr >= 0 ? SoftwareUpdateStatus.Succeeded : SoftwareUpdateStatus.Failed;
                return new(status, hr, result.InstallerErrorCode, result.RebootRequired,
                    $"WinGet returned {result.Status} ({Code(result.ExtendedErrorCode)}). The installed version must be checked before success is confirmed.");
            }
            catch (Exception error)
            {
                return new(SoftwareUpdateStatus.NeedsReview, error.HResult, 0, false,
                    "WinGet did not return a complete installation result. The application may have changed; check its installed version before retrying. " + ErrorText(error));
            }
        }

        public void Dispose() => _disposed = true;
    }

    private static bool Failed(Exception? error) => error is not null && error.HResult < 0;
    private static string Code(Exception? error) => $"0x{unchecked((uint)(error?.HResult ?? 0)):X8}";
    private static string ErrorText(Exception error) => $"{error.Message} ({Code(error)})";
    private static void Report(IProgress<SoftwareUpdateProgress>? progress, string message)
    {
        try { progress?.Report(new(message)); } catch { /* Status observers cannot interrupt maintenance. */ }
    }

    private sealed record Context(PackageManager Manager, SoftwareSource Source, PackageCatalog Remote, PackageCatalog Local, PackageCatalog Composite);
    private sealed record Resolved(PackageManager Manager, CatalogPackage Package, PackageVersionId Key, SoftwareUpdateOffer Offer);
}
