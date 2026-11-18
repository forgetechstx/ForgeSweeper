using OSCleaner.Core;

internal sealed class FixtureClock
{
    public DateTime UtcNow { get; set; } = new(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);
    public void Advance(TimeSpan duration) => UtcNow += duration;
}

// This backend only changes in-memory records. It never activates WinGet, starts an
// installer, queries a live package catalog, or writes installed software state.
internal sealed class FakeSoftwareBackend(FixtureClock clock) : ISoftwareUpdateBackend
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];
    private int _activeLeases;
    public static readonly SoftwareSource OfficialSource = new(
        "Microsoft.Winget.Source_8wekyb3d8bbwe", "winget", "Microsoft.PreIndexed.Package",
        "https://cdn.winget.microsoft.com/cache", "Predefined", "Trusted", false);
    public static SoftwareUpdateOffer NewOffer() => new("Fixture.Editor", "Fixture Editor",
        new("Fixture.Editor", "1.0.0", "", "Msi", "User", "Fixture Publisher", @"C:\Synthetic\FixtureEditor",
            new[] { "{11111111-2222-3333-4444-555555555555}" }, Array.Empty<string>()),
        "2.0.0", "", "Fixture Publisher", OfficialSource,
        new("Msi", "Unknown", "User", "X64", "en-US", "ElevatesSelf", false),
        "Synthetic package used only by in-memory tests.", "Fixture License", "https://example.invalid/license",
        "https://example.invalid/releases", [], true, true, true, true, "");
    public SoftwareUpdateReadiness Readiness { get; set; } = new(true, true, false,
        10L * 1024 * 1024 * 1024, "1.29-fixture", "In-memory provider; no live operations.");
    public SoftwareUpdateOffer[] Offers { get; set; } = [NewOffer()];
    public string[] Notices { get; set; } = [];
    public bool Complete { get; set; } = true;
    public SoftwareInstalledPackage? Installed { get; set; } = NewOffer().Installed;
    public Func<SoftwareUpdateReadiness>? OnInspect { get; set; }
    public Action<CancellationToken>? OnCheck { get; set; }
    public Action? OnLease { get; set; }
    public Func<SoftwareUpdateOffer, SoftwareUpdateOffer>? OnOpen { get; set; }
    public Func<SoftwareUpdateOffer, SoftwareInstalledPackage?>? OnReadInstalled { get; set; }
    public Action? OnUpgrade { get; set; }
    public Exception? CheckException { get; set; }
    public Exception? LeaseException { get; set; }
    public Exception? OpenException { get; set; }
    public Exception? UpgradeException { get; set; }
    public bool ApplyUpgradeChange { get; set; } = true;
    public SoftwareInstallOutcome UpgradeOutcome { get; set; } = new(SoftwareUpdateStatus.Succeeded, 0, 0, false, "Synthetic upgrade completed.");
    public bool? AcceptedAgreements { get; private set; }
    public DateTime? ForwardedReviewExpiresUtc { get; private set; }
    public CancellationToken UpgradeCancellationToken { get; private set; }
    public SoftwareUpdateOffer? OpenedOffer { get; private set; }
    public int LeaseThread { get; private set; }
    public int MaximumActiveLeases { get; private set; }
    public bool LeaseDisposed { get; private set; }
    public bool SessionDisposed { get; private set; }
    public bool ThreadOwnershipValid { get; private set; } = true;
    public CancellationToken CheckCancellationToken { get; private set; }
    public IReadOnlyList<string> Calls { get { lock (_gate) return _calls.ToArray(); } }
    private void Call(string name)
    {
        lock (_gate)
        {
            _calls.Add(name);
            if (_activeLeases > 0 && name is not ("Inspect" or "Check" or "Lease"))
                ThreadOwnershipValid &= Environment.CurrentManagedThreadId == LeaseThread;
        }
    }
    public SoftwareUpdateReadiness Inspect() { Call("Inspect"); return OnInspect?.Invoke() ?? Readiness; }
    public SoftwareUpdateCheck Check(IProgress<SoftwareUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        Call("Check"); CheckCancellationToken = cancellationToken;
        OnCheck?.Invoke(cancellationToken);
        if (CheckException is not null) throw CheckException;
        progress?.Report(new("Synthetic check"));
        return new(Offers, Notices, Complete, clock.UtcNow);
    }
    public IDisposable AcquireMaintenance()
    {
        Call("Lease");
        if (LeaseException is not null) throw LeaseException;
        lock (_gate)
        {
            _activeLeases++;
            MaximumActiveLeases = Math.Max(MaximumActiveLeases, _activeLeases);
            LeaseThread = Environment.CurrentManagedThreadId;
        }
        OnLease?.Invoke();
        return new ActionDisposable(() =>
        {
            Call("Release");
            lock (_gate) _activeLeases--;
            LeaseDisposed = true;
        });
    }
    public ISoftwareUpdateSession Open(SoftwareUpdateOffer expected)
    {
        Call("Open"); OpenedOffer = expected;
        if (OpenException is not null) throw OpenException;
        return new FakeSession(this, OnOpen?.Invoke(expected) ?? Offers.Single(o => o.PackageId == expected.PackageId));
    }
    public SoftwareInstalledPackage? ReadInstalled(SoftwareUpdateOffer expected)
    {
        Call("ReadInstalled");
        return OnReadInstalled is null ? Installed : OnReadInstalled(expected);
    }
    private sealed class FakeSession(FakeSoftwareBackend backend, SoftwareUpdateOffer offer) : ISoftwareUpdateSession
    {
        public SoftwareUpdateOffer Offer { get; } = offer;
        public SoftwareInstallOutcome Upgrade(bool acceptAgreements, DateTime reviewExpiresUtc,
            CancellationToken cancellationToken, IProgress<SoftwareUpdateProgress>? progress)
        {
            backend.Call("Upgrade"); backend.AcceptedAgreements = acceptAgreements;
            backend.ForwardedReviewExpiresUtc = reviewExpiresUtc; backend.UpgradeCancellationToken = cancellationToken;
            backend.OnUpgrade?.Invoke();
            if (backend.UpgradeException is not null) throw backend.UpgradeException;
            if (backend.ApplyUpgradeChange && backend.UpgradeOutcome.Status == SoftwareUpdateStatus.Succeeded)
                backend.Installed = Offer.Installed with { Version = Offer.AvailableVersion, Channel = Offer.Channel };
            progress?.Report(new("Synthetic upgrade"));
            return backend.UpgradeOutcome;
        }
        public void Dispose() { backend.Call("SessionDispose"); backend.SessionDisposed = true; }
    }
    private sealed class ActionDisposable(Action action) : IDisposable
    {
        private bool _disposed;
        public void Dispose() { if (_disposed) return; _disposed = true; action(); }
    }
}

internal sealed class SoftwareFixture
{
    public FixtureClock Clock { get; } = new();
    public FakeSoftwareBackend Backend { get; }
    public SoftwareUpdateEngine Engine { get; }
    public SoftwareFixture()
    {
        Backend = new(Clock);
        Engine = new(Backend, () => Clock.UtcNow);
    }
    public async Task<SoftwareUpdatePlan> Plan(bool acceptAgreements = false)
    {
        var check = await Engine.CheckAsync();
        return Engine.CreateInstallPlan(check, Backend.Offers.Single().PackageId, acceptAgreements);
    }
}

internal sealed class RecordingProgress : IProgress<SoftwareUpdateProgress>
{
    public List<string> Messages { get; } = [];
    public void Report(SoftwareUpdateProgress value) { lock (Messages) Messages.Add(value.Message); }
}
