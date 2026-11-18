using System.Runtime.CompilerServices;

namespace OSCleaner.Core;

/// <summary>Manual checks and single-use reviews. Native calls remain on one worker thread so
/// maintenance ownership spans fresh validation, installation and verification.</summary>
public sealed class SoftwareUpdateEngine
{
    public static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(15);
    private readonly ISoftwareUpdateBackend _backend;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _gate = new();
    private long _generation;
    private readonly ConditionalWeakTable<SoftwareUpdateCheck, Evidence> _checks = new();
    private readonly ConditionalWeakTable<SoftwareUpdatePlan, Authorization> _plans = new();

    public SoftwareUpdateEngine(ISoftwareUpdateBackend backend, Func<DateTime>? utcNow = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public SoftwareUpdateReadiness Inspect() => _backend.Inspect();

    public Task<SoftwareUpdateCheck> CheckAsync(IProgress<SoftwareUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default) => Work(() =>
    {
        lock (_gate) _generation++;
        var ready = _backend.Inspect();
        if (!ready.Available) throw new InvalidOperationException(ready.Detail);
        Report(progress, "Checking installed apps against the existing WinGet catalog. No installers or agreements are accepted.");
        var check = Freeze(_backend.Check(progress, cancellationToken)) with { CheckedUtc = _utcNow() };
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _checks.Add(check, new(Freeze(check), _generation));
        return check;
    }, cancellationToken);

    public Task<SoftwareUpdatePlan> CreateInstallPlanAsync(SoftwareUpdateCheck check, string packageId, bool acceptAgreements = false) =>
        Task.Run(() => CreateInstallPlan(check, packageId, acceptAgreements));

    public SoftwareUpdatePlan CreateInstallPlan(SoftwareUpdateCheck check, string packageId, bool acceptAgreements = false)
    {
        lock (_gate)
        {
            if (!_checks.TryGetValue(check, out var evidence) || evidence.Generation != _generation || !evidence.Check.Complete)
                throw new InvalidOperationException("Run a complete update check before reviewing an installation.");
            AssertFresh(evidence.Check.CheckedUtc);
            var matches = evidence.Check.Offers.Where(o => string.Equals(o.PackageId, packageId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("The selected package was missing or ambiguous in this check.");
            var offer = matches[0];
            AssertOffer(offer);
            if (offer.Agreements.Count != 0 && !acceptAgreements)
                throw new InvalidOperationException("Read and explicitly accept the displayed package agreements before installing.");
            AssertReady();
            AssertFresh(evidence.Check.CheckedUtc);
            var plan = new SoftwareUpdatePlan(Guid.NewGuid().ToString("N"), SoftwareUpdatePolicy.Freeze(offer), acceptAgreements,
                evidence.Check.CheckedUtc.Add(ReviewLifetime));
            _plans.Add(plan, new(SoftwareUpdatePolicy.Freeze(offer), acceptAgreements, evidence.Check.CheckedUtc, _generation));
            return plan;
        }
    }

    public Task<SoftwareUpdateResult> InstallAsync(SoftwareUpdatePlan plan, IProgress<SoftwareUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default) => Work(() =>
    {
        Authorization authorization;
        lock (_gate)
        {
            if (!_plans.TryGetValue(plan, out authorization!) || authorization.Generation != _generation)
                throw new InvalidOperationException("This review is stale or already used. Check and review the update again.");
            AssertFresh(authorization.CreatedUtc);
            cancellationToken.ThrowIfCancellationRequested();
            _plans.Remove(plan); _generation++;
        }
        var started = _utcNow();
        var entered = false;
        SoftwareInstalledPackage? after = null;
        SoftwareInstallOutcome outcome;
        try
        {
            using var maintenance = _backend.AcquireMaintenance();
            AssertReady(); AssertOffer(authorization.Offer);
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, "Rechecking the installed application, source, pinned version and reviewed installer metadata…");
            using var session = _backend.Open(authorization.Offer);
            AssertOffer(session.Offer);
            if (!SoftwareUpdatePolicy.SameOffer(authorization.Offer, session.Offer))
                throw new InvalidOperationException("The application, update, source, agreement or installer metadata changed. Check and review again.");
            AssertFresh(authorization.CreatedUtc); AssertReady();
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, "Updating the single reviewed app. Allow the vendor installer to finish; it may request administrator access.");
            entered = true;
            outcome = session.Upgrade(authorization.AcceptAgreements, authorization.CreatedUtc.Add(ReviewLifetime),
                cancellationToken, progress); // The backend checks cancellation only before invoking the installer.
            try { after = _backend.ReadInstalled(authorization.Offer); }
            catch { /* An unreadable post-install state must never be reported as verified success. */ }
            if (outcome.Status == SoftwareUpdateStatus.Succeeded && (outcome.HResult < 0 || outcome.InstallerErrorCode != 0))
                outcome = outcome with { Status = SoftwareUpdateStatus.Failed, Detail = "The provider reported an error. " + outcome.Detail };
            if (outcome.Status == SoftwareUpdateStatus.Succeeded && !SoftwareUpdatePolicy.VerifiedInstalled(authorization.Offer, after))
                outcome = outcome with { Status = SoftwareUpdateStatus.NeedsReview,
                    Detail = outcome.Detail + " The exact reviewed version and installed identity could not be verified. Restart if requested, then check again." };
        }
        catch (OperationCanceledException) when (!entered)
        { outcome = new(SoftwareUpdateStatus.Cancelled, 0, 0, false, "Stopped before invoking the installer."); }
        catch (Exception ex)
        { outcome = new(entered ? SoftwareUpdateStatus.NeedsReview : SoftwareUpdateStatus.Failed, ex.HResult, 0, false,
            (entered ? "An update was attempted; review its final state. " : "Installation was not started. ") + ex.Message); }
        return new SoftwareUpdateResult(SoftwareUpdatePolicy.Freeze(authorization.Offer), SoftwareUpdatePolicy.Freeze(authorization.Offer.Installed),
            after is null ? null : SoftwareUpdatePolicy.Freeze(after), outcome, started, _utcNow());
    }, cancellationToken);

    private void AssertReady()
    {
        var state = _backend.Inspect();
        if (!state.Available || !state.CanInstall) throw new InvalidOperationException(state.Detail);
        if (state.RestartPending != false) throw new InvalidOperationException("Restart is pending or unknown. Resolve it before updating apps.");
        if (state.SystemDriveFreeBytes is null or < SoftwareUpdatePolicy.MinimumFreeBytes)
            throw new InvalidOperationException("At least 2 GiB of known Windows-drive free space is required before updating apps.");
    }
    private static void AssertOffer(SoftwareUpdateOffer offer)
    { if (SoftwareUpdatePolicy.GetBlockReason(offer) is { } reason) throw new InvalidOperationException(reason); }
    private void AssertFresh(DateTime created)
    {
        var now = _utcNow();
        if (now < created || now - created >= ReviewLifetime) throw new InvalidOperationException("The 15-minute update review expired. Check again.");
    }
    private Task<T> Work<T>(Func<T> action, CancellationToken token) => Task.Run(() =>
    {
        _operation.Wait(token);
        try { token.ThrowIfCancellationRequested(); return action(); }
        finally { _operation.Release(); }
    }, token);
    private static SoftwareUpdateCheck Freeze(SoftwareUpdateCheck value) => value with
    { Offers = value.Offers.Select(SoftwareUpdatePolicy.Freeze).ToArray(), Notices = value.Notices.ToArray() };
    private static void Report(IProgress<SoftwareUpdateProgress>? progress, string message)
    { try { progress?.Report(new(message)); } catch { /* Observer failures cannot interrupt maintenance. */ } }
    private sealed record Evidence(SoftwareUpdateCheck Check, long Generation);
    private sealed record Authorization(SoftwareUpdateOffer Offer, bool AcceptAgreements, DateTime CreatedUtc, long Generation);
}
