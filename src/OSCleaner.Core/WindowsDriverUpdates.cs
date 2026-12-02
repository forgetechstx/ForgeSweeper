using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OSCleaner.Core;

/// <summary>Windows' existing update agent. All COM objects remain on the caller's MTA worker.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsDriverUpdates
{
    private const string Criteria = "Type='Driver' and IsInstalled=0 and IsHidden=0 and DeploymentAction='Installation'";
    private const string ClientId = "ForgeSweeper.Portable.DriverReview";
    private const int MaximumUpdates = 4096;
    private const int MaximumEntries = 4096;
    private const int FailureHResult = unchecked((int)0x80004005);

    // WUA search is explicit, online, and uses the existing configured source. It never
    // calls DetectNow (which can trigger Automatic Updates), registers a service, or changes policy.
    // https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdatesearcher-search
    public static DriverSearch Search()
    {
        RequireWorker();
        return SearchWithSource(() =>
        {
            var source = ReadSource();
            return (source.Identity, source.Description);
        }, (identity, description) => SearchConfigured(new(identity, description)));
    }

    // ssDefault discovery respects Windows' configured routing even when the effective
    // installation authority cannot be proved. Only matching pre/post source evidence
    // may authorize a later review; unknown-before can never become trusted-after.
    internal static DriverSearch SearchWithSource(Func<(string Identity, string Description)> inspect,
        Func<string, string, DriverSearch> search)
    {
        (string Identity, string Description) source = ("", "Windows-configured default update source (installation source unverified)");
        var blockReason = "";
        try
        {
            source = InspectSource();
        }
        catch (Exception ex) when (Operational(ex))
        {
            blockReason = Reason(ex);
        }

        var result = search(source.Identity, source.Description);
        if (string.IsNullOrEmpty(blockReason))
        {
            try
            {
                if (!string.Equals(source.Identity, InspectSource().Identity, StringComparison.Ordinal))
                    throw new InvalidOperationException("The configured update source changed during this check. Check and review again before installing.");
            }
            catch (Exception ex) when (Operational(ex)) { blockReason = Reason(ex); }
        }
        if (string.IsNullOrEmpty(blockReason)) blockReason = result.SourceBlockReason;
        if (string.IsNullOrEmpty(blockReason) && result.Offers.Any(o => !string.Equals(o.SourceIdentity, source.Identity, StringComparison.Ordinal)))
            blockReason = "A driver offer could not be bound to the verified source. Check again before installing.";

        var verified = string.IsNullOrEmpty(blockReason);
        return result with
        {
            Source = verified ? source.Description : "Windows-configured default update source (installation source unverified)",
            SourceVerified = verified,
            SourceBlockReason = blockReason,
            Offers = verified ? result.Offers : result.Offers.Select(o => o with { SourceIdentity = "" }).ToArray(),
            Notices = verified ? result.Notices : result.Notices.Concat([
                "Driver results are informational; installation in ForgeSweeper is unavailable because the source could not be verified. " + blockReason]).ToArray()
        };

        (string Identity, string Description) InspectSource()
        {
            var snapshot = inspect();
            if (string.IsNullOrWhiteSpace(snapshot.Identity) || string.IsNullOrWhiteSpace(snapshot.Description))
                throw new InvalidOperationException("The configured Windows Update source has incomplete identity metadata.");
            return snapshot;
        }
        static string Reason(Exception ex) => ex is InvalidOperationException ? ex.Message : Describe(ex);
    }

    private static DriverSearch SearchConfigured(SourceSnapshot source)
    {
        var offers = new List<DriverOffer>();
        var notices = new List<string>();
        var complete = false;
        try
        {
            using var owned = new ComScope();
            var session = CreateSession(owned);
            var searcher = CreateSearcher(owned, session);
            var result = owned.Add(Call(searcher, "Search", Criteria));
            var updates = owned.Add(Get(result, "Updates"));
            complete = SuccessfulSearch(result, owned, notices);
            var count = Count(updates, MaximumUpdates);
            for (var i = 0; i < count; i++)
            {
                using var itemScope = new ComScope();
                var update = itemScope.Add(Get(updates, "Item", i));
                offers.Add(ReadOffer(update, source.Identity, notices));
            }
        }
        catch (Exception ex) when (Operational(ex))
        {
            complete = false;
            notices.Add($"Windows Update search was incomplete: {Describe(ex)}");
        }
        if (!complete)
            offers = offers.Select(o => o with { MetadataComplete = false }).ToList();
        return new(offers.AsReadOnly(), notices.AsReadOnly(), source.Description, complete, DateTime.UtcNow);
    }

    /// <summary>Re-resolves one reviewed identity. This method does not accept terms or download.</summary>
    public static IDriverPackageSession Open(DriverOffer expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        RequireWorker();
        if (!Guid.TryParseExact(expected.UpdateId, "D", out var id) || id == Guid.Empty || expected.Revision < 0)
            throw new InvalidOperationException("The reviewed Windows Update identity is invalid. Scan again.");
        if (!expected.MetadataComplete || expected.RequiresInteraction || expected.HasBundledUpdates ||
            expected.Entries.Count != 1 || string.IsNullOrWhiteSpace(expected.SourceIdentity))
            throw new InvalidOperationException("This driver package is not eligible for an unattended reviewed update.");
        var owned = new ComScope();
        try
        {
            EnsureSource(expected.SourceIdentity);
            var session = CreateSession(owned);
            var searcher = CreateSearcher(owned, session);
            // The only interpolated data is a parsed GUID and an invariant, nonnegative integer.
            var exact = $"{Criteria} and UpdateID='{id:D}' and RevisionNumber={expected.Revision.ToString(CultureInfo.InvariantCulture)}";
            var result = owned.Add(Call(searcher, "Search", exact));
            var notices = new List<string>();
            if (!SuccessfulSearch(result, owned, notices))
                throw new InvalidOperationException("The fresh Windows Update search was incomplete. Scan again.");
            var updates = owned.Add(Get(result, "Updates"));
            if (Count(updates, MaximumUpdates) != 1)
                throw new InvalidOperationException("The reviewed update is no longer uniquely available. Scan again.");
            var update = owned.Add(Get(updates, "Item", 0));
            var actual = ReadOffer(update, expected.SourceIdentity, notices);
            if (!actual.MetadataComplete || !DriverUpdatePolicy.SameOffer(expected, actual))
                throw new InvalidOperationException("The update's identity, terms, or applicability changed. Scan and review again.");
            EnsureSource(expected.SourceIdentity);
            return new PackageSession(owned, session, update, actual);
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    private static object CreateSession(ComScope owned)
    {
        var session = owned.Create("Microsoft.Update.Session");
        Put(session, "ClientApplicationID", ClientId);
        return session;
    }

    private static object CreateSearcher(ComScope owned, object session)
    {
        var searcher = owned.Add(Call(session, "CreateUpdateSearcher"));
        Put(searcher, "ServerSelection", 0); // ssDefault respects the configured managed service.
        Put(searcher, "CanAutomaticallyUpgradeService", false);
        Put(searcher, "IncludePotentiallySupersededUpdates", false);
        Put(searcher, "Online", true);
        return searcher;
    }

    private static bool SuccessfulSearch(object result, ComScope owned, List<string> notices)
    {
        var code = Int(Get(result, "ResultCode"), "search result");
        var warnings = owned.Add(Get(result, "Warnings"));
        var warningCount = Count(warnings, MaximumUpdates);
        if (code == 2 && warningCount == 0) return true;
        notices.Add($"Windows Update reported result {code} with {warningCount} warning(s); installation is blocked until a complete scan succeeds.");
        return false;
    }

    private static DriverOffer ReadOffer(object update, string sourceIdentity, List<string> notices)
    {
        var id = "";
        var revision = -1;
        var title = "Unreadable driver offer";
        var provider = "";
        var date = "";
        var entries = new List<DriverMatch>();
        var bundled = true;
        var interaction = true;
        var accepted = false;
        var terms = "";
        var complete = false;
        try
        {
            using var owned = new ComScope();
            var identity = owned.Add(Get(update, "Identity"));
            var rawId = Text(Get(identity, "UpdateID"), "update identity", 128);
            if (!Guid.TryParseExact(rawId, "D", out var guid) || guid == Guid.Empty)
                throw new InvalidOperationException("Windows Update supplied an invalid update identity.");
            id = guid.ToString("D");
            revision = Int(Get(identity, "RevisionNumber"), "update revision");
            if (revision < 0) throw new InvalidOperationException("Windows Update supplied an invalid revision.");
            title = Text(Get(update, "Title"), "title", 32768);
            if (Int(Get(update, "Type"), "update type") != 2 ||
                Bool(Get(update, "IsInstalled"), "installed state") || Bool(Get(update, "IsHidden"), "hidden state") ||
                Int(Get(update, "DeploymentAction"), "deployment action") != 1)
                throw new InvalidOperationException("The result is not an available driver installation.");
            if (Bool(Get(update, "IsBeta"), "beta state"))
                throw new InvalidOperationException("Pre-release driver updates require review outside ForgeSweeper.");

            // Query the documented newer interface. Never fall back to the arbitrary default
            // DriverHardwareID on IWindowsDriverUpdate when the full entries are unavailable.
            // https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iwindowsdriverupdate4-get_windowsdriverupdateentries
            var driver = (IWindowsDriverUpdate4Dispatch)update;
            if (driver.PerUser) throw new InvalidOperationException("Per-user driver updates are not supported.");
            var driverEntries = owned.Add(driver.WindowsDriverUpdateEntries);
            var count = Count(driverEntries, MaximumEntries);
            if (count == 0) throw new InvalidOperationException("The driver has no readable applicability entries.");
            for (var i = 0; i < count; i++)
            {
                using var entryScope = new ComScope();
                var entry = entryScope.Add(Get(driverEntries, "Item", i));
                var hardware = Text(Get(entry, "DriverHardwareID"), "hardware/compatible ID", 4096);
                var className = Text(Get(entry, "DriverClass"), "driver class", 1024);
                var entryProvider = Text(Get(entry, "DriverProvider"), "provider", 4096);
                var model = Text(Get(entry, "DriverModel"), "driver model", 4096);
                var entryDate = Get(entry, "DriverVerDate") is DateTime dt
                    ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : throw new InvalidOperationException("The driver date has an unknown type.");
                if (i == 0) { provider = entryProvider; date = entryDate; }
                entries.Add(new(hardware, className, entryProvider, model));
            }
            var bundles = owned.Add(Get(update, "BundledUpdates"));
            bundled = Count(bundles, MaximumUpdates) != 0;
            var behavior = owned.Add(Get(update, "InstallationBehavior"));
            interaction = Bool(Get(behavior, "CanRequestUserInput"), "interaction requirement") ||
                Bool(Get(update, "CanRequireSource"), "source requirement");
            var rebootBehavior = Int(Get(behavior, "RebootBehavior"), "restart behavior");
            if (rebootBehavior is < 0 or > 2) throw new InvalidOperationException("The update has an unknown restart behavior.");
            accepted = Bool(Get(update, "EulaAccepted"), "license acceptance");
            terms = Text(Get(update, "EulaText"), "license terms", 4 * 1024 * 1024, allowEmpty: true);
            if (!accepted && string.IsNullOrWhiteSpace(terms))
                throw new InvalidOperationException("The unaccepted license terms could not be read.");
            complete = true; // Package metadata and installation-source authorization are separate evidence.
        }
        catch (Exception ex) when (Operational(ex))
        {
            notices.Add($"{title}: metadata unavailable; this offer is blocked. {Describe(ex)}");
        }
        return new(id, revision, title, provider, date, entries.AsReadOnly(), bundled, interaction,
            accepted, terms, complete, sourceIdentity);
    }

    // Searcher.ServiceID only selects a source with ssOthers, so it does not prove ssDefault's
    // identity. The default service is usable only with known-clear unmanaged routing evidence;
    // category or MDM policies can choose a different source without changing that default service.
    // https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nn-wuapi-iupdateservice2
    private static SourceSnapshot ReadSource()
    {
        var policy = WindowsDriverSourcePolicy.Read();
        using var owned = new ComScope();
        var manager = owned.Create("Microsoft.Update.ServiceManager");
        var services = owned.Add(Get(manager, "Services"));
        SourceSnapshot? selected = null;
        var count = Count(services, 256);
        for (var i = 0; i < count; i++)
        {
            using var serviceScope = new ComScope();
            var service = serviceScope.Add(Get(services, "Item", i));
            if (!((IUpdateService2Dispatch)service).IsDefaultAUService) continue;
            if (selected is not null) throw new InvalidOperationException("The configured default update source is ambiguous.");
            var id = Text(Get(service, "ServiceID"), "source identity", 128);
            if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
                throw new InvalidOperationException("The configured update source identity cannot be verified.");
            var managed = Bool(Get(service, "IsManaged"), "managed source flag");
            if (!Bool(Get(service, "IsRegisteredWithAU"), "source registration") ||
                Bool(Get(service, "IsScanPackageService"), "offline source flag"))
                throw new InvalidOperationException("The default update source is not an online registered service.");
            var url = Text(Get(service, "ServiceUrl"), "source URL", 32768, allowEmpty: !managed);
            var name = Text(Get(service, "Name"), "source name", 4096);
            var material = $"ssDefault\n{guid:D}\n{managed}\n{url.Length}:{url}";
            var fingerprint = WindowsDriverSourcePolicy.BindSource(material, managed, policy);
            selected = new(fingerprint, $"Unmanaged default: {name} ({guid:D}); checked routing policy is clear");
        }
        if (selected is null) throw new InvalidOperationException("The configured default update source could not be verified.");
        if (!string.Equals(policy, WindowsDriverSourcePolicy.Read(), StringComparison.Ordinal))
            throw new InvalidOperationException("Windows Update routing changed while the source was being inspected. Check again.");
        return selected;
    }

    private static void EnsureSource(string identity)
    {
        if (string.IsNullOrWhiteSpace(identity) || !string.Equals(ReadSource().Identity, identity, StringComparison.Ordinal))
            throw new InvalidOperationException("The configured update source changed or cannot be verified. Scan and review again.");
    }

    private sealed class PackageSession : IDriverPackageSession
    {
        private readonly ComScope _owned;
        private readonly object _session;
        private readonly object _update;
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private bool _disposed;
        private bool _downloadAttempted;
        private bool _downloadSucceeded;
        private bool _installAttempted;
        public DriverOffer Offer { get; }

        public PackageSession(ComScope owned, object session, object update, DriverOffer offer)
        { _owned = owned; _session = session; _update = update; Offer = offer; }

        public DriverActionResult Download(bool acceptLicense)
        {
            CheckThread();
            if (_downloadAttempted) throw new InvalidOperationException("A package session permits only one download attempt.");
            _downloadAttempted = true;
            try
            {
                ValidateCurrent();
                if (!Bool(Get(_update, "EulaAccepted"), "license acceptance"))
                {
                    if (!acceptLicense)
                        return new(DriverActionStatus.NotAvailable, 0, false, "The reviewed license terms were not accepted. Nothing was downloaded or installed.");
                    // Acceptance is machine-wide. It occurs only in this explicitly authorized stage.
                    // https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iupdate-accepteula
                    Call(_update, "AcceptEula");
                    if (!Bool(Get(_update, "EulaAccepted"), "license acceptance"))
                        throw new InvalidOperationException("Windows Update did not confirm license acceptance.");
                }
                EnsureSource(Offer.SourceIdentity);
                using var owned = new ComScope();
                var updates = SingleUpdate(owned, _update);
                var downloader = owned.Add(Call(_session, "CreateUpdateDownloader"));
                Put(downloader, "Updates", updates);
                Put(downloader, "IsForced", false);
                var result = owned.Add(Call(downloader, "Download"));
                var assessment = AssessResult(result, owned, installation: false);
                EnsureSource(Offer.SourceIdentity);
                _downloadSucceeded = assessment.Status == DriverActionStatus.Succeeded &&
                    Bool(Get(_update, "IsDownloaded"), "downloaded state");
                if (assessment.Status == DriverActionStatus.Succeeded && !_downloadSucceeded)
                    return new(DriverActionStatus.NeedsReview, assessment.HResult, false, "Windows Update returned success, but did not confirm that the entire package was downloaded. Installation is blocked.");
                return assessment;
            }
            catch (Exception ex) when (Operational(ex))
            {
                _downloadSucceeded = false;
                return new(DriverActionStatus.Failed, ErrorCode(ex), false, $"The driver download could not be confirmed. Nothing was installed by ForgeSweeper. {Describe(ex)}");
            }
        }

        public DriverActionResult Install(Action authorizeStart)
        {
            CheckThread();
            if (!_downloadSucceeded || _installAttempted)
                throw new InvalidOperationException("Installation requires one successful download and permits only one attempt.");
            _installAttempted = true;
            var started = false;
            try
            {
                ValidateCurrent();
                if (!Bool(Get(_update, "EulaAccepted"), "license acceptance") ||
                    !Bool(Get(_update, "IsDownloaded"), "downloaded state"))
                    throw new InvalidOperationException("The reviewed package is not fully downloaded and licensed.");
                using var owned = new ComScope();
                var installer = owned.Add(Call(_session, "CreateUpdateInstaller"));
                Put(installer, "Updates", SingleUpdate(owned, _update));
                Put(installer, "AllowSourcePrompts", false);
                Put(installer, "IsForced", false);
                ((IUpdateInstaller2Dispatch)installer).ForceQuiet = true;
                // ForceQuiet is not a license acceptance or restart policy. No application-close
                // or system-restart API is invoked. Unsupported quiet installation fails visibly.
                if (installer is IUpdateInstaller3Dispatch modern) modern.AttemptCloseAppsIfNecessary = false;
                if (Bool(Get(installer, "IsBusy"), "installer busy state"))
                    return new(DriverActionStatus.NotAvailable, 0, false, "Windows Update is busy. Wait for its current operation to finish, then scan again.");
                if (Bool(Get(installer, "RebootRequiredBeforeInstallation"), "pending restart"))
                    return new(DriverActionStatus.NotAvailable, 0, true, "Windows Update requires a restart before installation. Restart Windows yourself, then scan again.");
                EnsureSource(Offer.SourceIdentity);
                authorizeStart();
                started = true;
                // Synchronous on this MTA worker. Never terminate Windows Update mid-install.
                var result = owned.Add(Call(installer, "Install"));
                var assessment = AssessResult(result, owned, installation: true);
                try { EnsureSource(Offer.SourceIdentity); }
                catch (Exception ex) when (Operational(ex))
                { return new(DriverActionStatus.NeedsReview, assessment.HResult, assessment.RebootRequired, $"Installation returned, but the update source changed. Verify device state before further action. {Describe(ex)}"); }
                return assessment;
            }
            catch (Exception ex) when (Operational(ex))
            {
                return new(started ? DriverActionStatus.NeedsReview : DriverActionStatus.Failed, ErrorCode(ex), false,
                    $"{(started ? "Windows Update was invoked; the resulting device state must be checked." : "Installation was not started.")} {Describe(ex)}");
            }
        }

        private void ValidateCurrent()
        {
            EnsureSource(Offer.SourceIdentity);
            var current = ReadOffer(_update, Offer.SourceIdentity, []);
            if (!current.MetadataComplete || !DriverUpdatePolicy.SameOffer(Offer, current))
                throw new InvalidOperationException("The package metadata changed after review. Scan and review again.");
        }

        private void CheckThread()
        {
            RequireWorker();
            if (Environment.CurrentManagedThreadId != _thread)
                throw new InvalidOperationException("The Windows Update package must remain on its original worker thread.");
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        public void Dispose()
        {
            if (_disposed) return;
            CheckThread();
            _owned.Dispose();
            _disposed = true;
        }
    }

    private static object SingleUpdate(ComScope owned, object update)
    {
        var collection = owned.Create("Microsoft.Update.UpdateColl");
        if (Int(Call(collection, "Add", update), "collection index") != 0 || Count(collection, 1) != 1)
            throw new InvalidOperationException("Could not create the exact one-update request.");
        return collection;
    }

    private static DriverActionResult AssessResult(object result, ComScope owned, bool installation)
    {
        var code = Int(Get(result, "ResultCode"), "operation result");
        var hr = Int(Get(result, "HResult"), "operation HRESULT");
        var item = owned.Add(Call(result, "GetUpdateResult", 0));
        var itemCode = Int(Get(item, "ResultCode"), "package result");
        var itemHr = Int(Get(item, "HResult"), "package HRESULT");
        var restart = installation && (Bool(Get(result, "RebootRequired"), "operation restart requirement") |
            Bool(Get(item, "RebootRequired"), "package restart requirement"));
        return AssessCodes(code, hr, itemCode, itemHr, restart, installation);
    }

    // Kept separate from COM acquisition so fixture tests exercise the actual fail-closed mapping.
    internal static DriverActionResult AssessCodes(int code, int hr, int itemCode, int itemHr, bool restart, bool installation)
    {
        var status = code == 2 && itemCode == 2 && hr >= 0 && itemHr >= 0
            ? DriverActionStatus.Succeeded
            : code == 3 || itemCode == 3 ? DriverActionStatus.Partial
            : code == 5 || itemCode == 5 ? DriverActionStatus.Cancelled
            : code == 4 || itemCode == 4 || hr < 0 || itemHr < 0 ? DriverActionStatus.Failed
            : DriverActionStatus.NeedsReview;
        var detail = $"Windows Update {(installation ? "installation" : "download")}: operation result {code}, HRESULT 0x{hr:X8}; package result {itemCode}, HRESULT 0x{itemHr:X8}.";
        if (restart) detail += " Windows reports that a restart is required; ForgeSweeper has not restarted Windows.";
        return new(status, itemHr < 0 ? itemHr : hr, restart, detail);
    }

    private static object Get(object target, string name, params object[] arguments) =>
        Invoke(target, name, BindingFlags.GetProperty, arguments) ?? throw new InvalidOperationException($"Windows Update returned no {name} value.");
    private static object? Call(object target, string name, params object[] arguments) =>
        Invoke(target, name, BindingFlags.InvokeMethod, arguments);
    private static void Put(object target, string name, object value) =>
        Invoke(target, name, BindingFlags.SetProperty, [value]);
    private static object? Invoke(object target, string name, BindingFlags flags, object[] arguments)
    {
        try { return target.GetType().InvokeMember(name, flags, null, target, arguments, CultureInfo.InvariantCulture); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }

    private static int Int(object? value, string name) => value is int number
        ? number : throw new InvalidOperationException($"Windows Update returned an unknown {name} type.");
    private static bool Bool(object? value, string name) => value is bool flag
        ? flag : throw new InvalidOperationException($"Windows Update returned an unknown {name} type.");
    private static string Text(object? value, string name, int limit, bool allowEmpty = false)
    {
        if (value is not string text || text.Length > limit || text.Contains('\0') || (!allowEmpty && string.IsNullOrWhiteSpace(text)))
            throw new InvalidOperationException($"Windows Update returned invalid {name} metadata.");
        return text;
    }
    private static int Count(object collection, int limit)
    {
        var count = Int(Get(collection, "Count"), "collection count");
        return count >= 0 && count <= limit ? count
            : throw new InvalidOperationException("Windows Update returned an unsupported collection size.");
    }
    private static bool Operational(Exception ex) => ex is COMException or InvalidOperationException or
        InvalidCastException or MissingMemberException or NotSupportedException or ArgumentException or UnauthorizedAccessException;
    private static int ErrorCode(Exception ex) => ex.HResult < 0 ? ex.HResult : FailureHResult;
    private static string Describe(Exception ex) => $"{ex.Message} (0x{ErrorCode(ex):X8})";
    private static void RequireWorker()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Update is available only on Windows.");
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
            throw new InvalidOperationException("Windows Update operations require a dedicated MTA worker, not the UI thread.");
    }

    private sealed record SourceSnapshot(string Identity, string Description);
    private sealed class ComScope : IDisposable
    {
        private readonly List<object> _objects = [];
        private readonly int _thread = Environment.CurrentManagedThreadId;
        public object Add(object? value)
        {
            if (value is null || !Marshal.IsComObject(value))
                throw new InvalidOperationException("Windows Update returned an invalid COM object.");
            _objects.Add(value);
            return value;
        }
        public object Create(string progId) => Add(Activator.CreateInstance(
            Type.GetTypeFromProgID(progId, throwOnError: true) ?? throw new InvalidOperationException("The Windows Update API is unavailable.")));
        public void Dispose()
        {
            if (Environment.CurrentManagedThreadId != _thread)
                throw new InvalidOperationException("Windows Update COM objects must be released on their original worker.");
            for (var i = _objects.Count - 1; i >= 0; i--)
            {
                // Each acquired reference is released once. Do not FinalRelease an RCW that can
                // also occur in a result collection or be held by the package session.
                try { Marshal.ReleaseComObject(_objects[i]); }
                catch (InvalidComObjectException) { }
            }
            _objects.Clear();
        }
    }

    // Dispatch-only projections preserve the actual IID and documented DISPIDs, with no guessed
    // vtable layout. Source: Microsoft's Windows SDK wuapi.idl in microsoft/win32metadata.
    [ComImport, Guid("004C6A2B-0C19-4C69-9F5C-A269B2560DB9"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IWindowsDriverUpdate4Dispatch
    {
        [DispId(0x60060001)] object WindowsDriverUpdateEntries { [return: MarshalAs(UnmanagedType.Interface)] get; }
        [DispId(0x60060002)] bool PerUser { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
    }
    [ComImport, Guid("1518B460-6518-4172-940F-C75883B24CEB"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IUpdateService2Dispatch
    {
        [DispId(0x60030001)] bool IsDefaultAUService { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
    }
    [ComImport, Guid("3442D4FE-224D-4CEE-98CF-30E0C4D229E6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IUpdateInstaller2Dispatch
    {
        [DispId(0x60030001)] bool ForceQuiet { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    }
    [ComImport, Guid("16D11C35-099A-48D0-8338-5FAE64047F8E"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IUpdateInstaller3Dispatch
    {
        [DispId(0x60040001)] bool AttemptCloseAppsIfNecessary { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    }
}
