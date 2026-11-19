using OSCleaner.Core;

var scenarios = 0; var checks = 0; var failures = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    checks++;
}
async Task Test(string name, Func<Task> action)
{
    scenarios++;
    try { await action(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error); }
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException)
    { checks++; return; }
    throw new InvalidOperationException(message);
}
async Task RejectAsync(Func<Task> action, string message)
{
    try { await action(); }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException or OperationCanceledException)
    { checks++; return; }
    throw new InvalidOperationException(message);
}
async Task PreventInstall(SoftwareFixture fixture, SoftwareUpdatePlan plan, CancellationToken token = default)
{
    var before = fixture.Backend.Calls.Count(c => c == "Upgrade");
    try
    {
        var result = await fixture.Engine.InstallAsync(plan, cancellationToken: token);
        Check(result.Outcome.Status != SoftwareUpdateStatus.Succeeded, "Blocked operation reported success.");
    }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException or OperationCanceledException)
    { checks++; }
    Check(fixture.Backend.Calls.Count(c => c == "Upgrade") == before, "Blocked operation reached Upgrade.");
}
SoftwareUpdateOffer Offer() => FakeSoftwareBackend.NewOffer();
IReadOnlyList<(string Name, Func<SoftwareUpdateOffer, SoftwareUpdateOffer> Change)> OfferChanges() =>
[
    ("package id", o => o with { PackageId = "Fixture.Other" }),
    ("name", o => o with { Name = "Changed app" }),
    ("available version", o => o with { AvailableVersion = "3.0.0" }),
    ("channel", o => o with { Channel = "preview" }),
    ("publisher", o => o with { Publisher = "Another publisher" }),
    ("source id", o => o with { Source = o.Source with { Id = "Another.Source" } }),
    ("source name", o => o with { Source = o.Source with { Name = "other" } }),
    ("source type", o => o with { Source = o.Source with { Type = "Microsoft.Rest" } }),
    ("source URL", o => o with { Source = o.Source with { Argument = "https://example.invalid/catalog" } }),
    ("source origin", o => o with { Source = o.Source with { Origin = "User" } }),
    ("source trust", o => o with { Source = o.Source with { TrustLevel = "None" } }),
    ("explicit source", o => o with { Source = o.Source with { Explicit = true } }),
    ("installer type", o => o with { Installer = o.Installer with { Type = "Exe" } }),
    ("nested installer", o => o with { Installer = o.Installer with { NestedType = "Msi" } }),
    ("installer scope", o => o with { Installer = o.Installer with { Scope = "System" } }),
    ("architecture", o => o with { Installer = o.Installer with { Architecture = "Arm64" } }),
    ("locale", o => o with { Installer = o.Installer with { Locale = "fr-FR" } }),
    ("elevation", o => o with { Installer = o.Installer with { Elevation = "ElevationRequired" } }),
    ("authentication", o => o with { Installer = o.Installer with { RequiresAuthentication = true } }),
    ("description", o => o with { Description = "Changed description" }),
    ("license", o => o with { License = "Changed license" }),
    ("license URL", o => o with { LicenseUrl = "https://example.invalid/new-license" }),
    ("release notes URL", o => o with { ReleaseNotesUrl = "https://example.invalid/new-notes" }),
    ("agreements", o => o with { Agreements = [new("Terms", "New agreement", "")] }),
    ("pin applicability", o => o with { UpdateAvailable = false }),
    ("version comparison", o => o with { IsNewer = false }),
    ("identity evidence", o => o with { IdentityVerified = false }),
    ("metadata completeness", o => o with { MetadataComplete = false }),
    ("block reason", o => o with { BlockReason = "Provider blocked this package" })
];
IReadOnlyList<(string Name, Func<SoftwareInstalledPackage, SoftwareInstalledPackage> Change)> InstalledChanges() =>
[
    ("installed id", p => p with { PackageId = "Different.ARP.Id" }),
    ("installed version", p => p with { Version = "1.5.0" }),
    ("installed channel", p => p with { Channel = "beta" }),
    ("installed type", p => p with { InstallerType = "Exe" }),
    ("installed scope", p => p with { Scope = "System" }),
    ("installed publisher", p => p with { Publisher = "Changed publisher" }),
    ("installed location", p => p with { Location = @"C:\Synthetic\AnotherEditor" }),
    ("product code", p => p with { ProductCodes = ["{66666666-2222-3333-4444-555555555555}"] }),
    ("package family", p => p with { PackageFamilyNames = ["Fixture.Other_123456789abcd"] })
];

await Test("maintenance overview handles fresh, empty, incomplete and expired software checks", async () =>
{
    var fixture = new SoftwareFixture();
    fixture.Backend.Offers = [Offer(), Offer() with { PackageId = "Fixture.Blocked", IdentityVerified = false }];
    var check = await fixture.Engine.CheckAsync();
    var now = check.CheckedUtc;
    Check(MaintenanceOverview.Software(null, now).State == UpdateOverviewState.Unchecked, "Missing check was reported as current.");
    Check(MaintenanceOverview.Software(check, now) == new UpdateOverview(UpdateOverviewState.Checked, now, 2, 1),
        "Blocked package counted as eligible for review.");
    Check(MaintenanceOverview.Software(check with { Offers = [] }, now) ==
        new UpdateOverview(UpdateOverviewState.Checked, now, 0, 0), "Completed empty check lost its timestamp.");
    Check(MaintenanceOverview.Software(check with { Complete = false }, now) ==
        new UpdateOverview(UpdateOverviewState.Incomplete, now, 2, 0), "An incomplete search implied software review is available.");
    foreach (var changedTime in new[] { now.AddSeconds(-1), now + SoftwareUpdateEngine.ReviewLifetime })
        Check(MaintenanceOverview.Software(check, changedTime) == new UpdateOverview(UpdateOverviewState.RefreshRequired, now, 2, 0),
            "Expired evidence or a clock rollback did not require a new check.");
});

await Test("supported source installer architecture and scope policy", () =>
{
    Check(SoftwareUpdatePolicy.GetBlockReason(Offer()) is null, "Baseline offer is not eligible.");
    foreach (var type in new[] { "Msi", "Wix", "Exe", "Inno", "Nullsoft", "Burn", "Msix" })
    foreach (var architecture in new[] { "X64", "X86", "Arm64", "Arm", "Neutral" })
    foreach (var scope in new[] { "User", "System" })
    {
        var offer = Offer();
        offer = offer with { Installer = offer.Installer with { Type = type, Architecture = architecture, Scope = scope },
            Installed = offer.Installed with { InstallerType = type, Scope = scope } };
        Check(SoftwareUpdatePolicy.GetBlockReason(offer) is null, $"Supported installer rejected: {type}/{architecture}/{scope}.");
    }
    return Task.CompletedTask;
});

await Test("publisher continuity is enforced with legal-suffix tolerance", () =>
{
    Check(SoftwareUpdatePolicy.GetBlockReason(Offer() with { Publisher = "Different Vendor" }) is not null,
        "A changed offered publisher was accepted.");
    Check(SoftwareUpdatePolicy.GetBlockReason(Offer() with { Publisher = "Fixture Publisher, Inc." }) is null,
        "A legal-suffix publisher variant was rejected.");
    Check(SoftwareUpdatePolicy.SamePublisher("Example Corp.", "Example Corporation") &&
        !SoftwareUpdatePolicy.SamePublisher("Example", "Example Systems"),
        "Publisher comparison did not normalise suffixes correctly.");
    return Task.CompletedTask;
});

await Test("source trust is bound to every official source identity field", () =>
{
    foreach (var (name, change) in OfferChanges().Where(c => c.Name.Contains("source", StringComparison.OrdinalIgnoreCase)))
        Check(SoftwareUpdatePolicy.GetBlockReason(change(Offer())) is not null, "Untrusted source accepted: " + name);
    var source = FakeSoftwareBackend.OfficialSource;
    foreach (var argument in new[] { source.Argument + "/", "http://cdn.winget.microsoft.com/cache", source.Argument + ".evil.invalid", "" })
        Check(SoftwareUpdatePolicy.GetBlockReason(Offer() with { Source = source with { Argument = argument } }) is not null, "Non-exact source address accepted.");
    return Task.CompletedTask;
});

await Test("incomplete identity unknown versions and unsupported installers are blocked", () =>
{
    var offer = Offer();
    var invalid = new List<SoftwareUpdateOffer>
    {
        offer with { MetadataComplete = false }, offer with { UpdateAvailable = false }, offer with { IsNewer = false },
        offer with { IdentityVerified = false }, offer with { BlockReason = "Incomplete remote catalog" },
        offer with { PackageId = "" }, offer with { Name = "" }, offer with { Publisher = "" },
        offer with { AvailableVersion = "Unknown" }, offer with { AvailableVersion = "N/A" },
        offer with { AvailableVersion = offer.Installed.Version }, offer with { PackageId = "Bad\nId" },
        offer with { Installed = offer.Installed with { Version = "Unknown" } },
        offer with { Installed = offer.Installed with { PackageId = "" } },
        offer with { Installed = offer.Installed with { InstallerType = "Unknown" } },
        offer with { Installed = offer.Installed with { InstallerType = "Portable" } },
        offer with { Installed = offer.Installed with { InstallerType = "Exe" } },
        offer with { Installed = offer.Installed with { ProductCodes = [], PackageFamilyNames = [] } },
        offer with { Installed = offer.Installed with { ProductCodes = [""] } },
        offer with { Installer = offer.Installer with { RequiresAuthentication = true } },
        offer with { Installer = offer.Installer with { NestedType = "Msi" } },
        offer with { Installer = offer.Installer with { Scope = "System" } },
        offer with { Agreements = [new("", "", "")] },
        offer with { Agreements = [new("Terms", new string('a', 1_000_001), "")] }
    };
    invalid.AddRange(new[] { "Unknown", "Portable", "Zip", "Store", "Custom" }.Select(t => offer with { Installer = offer.Installer with { Type = t } }));
    invalid.AddRange(new[] { "Unknown", "", "Any", "ia64" }.Select(a => offer with { Installer = offer.Installer with { Architecture = a } }));
    invalid.AddRange(new[] { "Unknown", "", "Machine" }.Select(s => offer with { Installer = offer.Installer with { Scope = s }, Installed = offer.Installed with { Scope = s } }));
    foreach (var item in invalid) Check(SoftwareUpdatePolicy.GetBlockReason(item) is not null, "Malformed or unsupported offer accepted.");
    return Task.CompletedTask;
});

await Test("installed native ARP id need not equal canonical source package id", async () =>
{
    var fixture = new SoftwareFixture();
    var offer = Offer();
    offer = offer with { Installed = offer.Installed with { PackageId = "{99999999-AAAA-BBBB-CCCC-DDDDDDDDDDDD}" } };
    fixture.Backend.Offers = [offer]; fixture.Backend.Installed = offer.Installed;
    var result = await fixture.Engine.InstallAsync(await fixture.Plan());
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded, "Exact native installed identity was rejected merely because its ARP id differs.");
    Check(result.After?.PackageId == offer.Installed.PackageId, "Native installed id was not preserved.");
});

await Test("same offer binds all reviewed metadata and installed evidence", () =>
{
    var original = Offer();
    Check(SoftwareUpdatePolicy.SameOffer(original, Offer()), "Equivalent independently constructed offer differs.");
    foreach (var (name, change) in OfferChanges())
        Check(!SoftwareUpdatePolicy.SameOffer(original, change(original)), "Unbound reviewed field: " + name);
    foreach (var (name, change) in InstalledChanges())
    {
        Check(!SoftwareUpdatePolicy.SameInstalled(original.Installed, change(original.Installed)), "Unbound installed field: " + name);
        Check(!SoftwareUpdatePolicy.SameOffer(original, original with { Installed = change(original.Installed) }), "Offer omitted installed field: " + name);
    }
    var multiple = original.Installed with { ProductCodes = ["Z", "A"], PackageFamilyNames = ["Y", "B"] };
    Check(SoftwareUpdatePolicy.SameInstalled(multiple, multiple with { ProductCodes = ["A", "Z"], PackageFamilyNames = ["B", "Y"] }), "Identifier ordering caused false identity drift.");
    return Task.CompletedTask;
});

await Test("post verification requires exact version channel scope and stable identity", () =>
{
    var offer = Offer(); var after = offer.Installed with { Version = offer.AvailableVersion };
    Check(SoftwareUpdatePolicy.VerifiedInstalled(offer, after), "Exact new version was not verified.");
    var invalid = new SoftwareInstalledPackage?[] { null, offer.Installed,
        after with { Version = "3.0.0" }, after with { PackageId = "Other.Id" }, after with { Channel = "beta" },
        after with { Scope = "System" }, after with { InstallerType = "Exe" }, after with { InstallerType = "Unknown" },
        after with { ProductCodes = [], PackageFamilyNames = [] },
        after with { ProductCodes = ["Other"] } };
    foreach (var candidate in invalid) Check(!SoftwareUpdatePolicy.VerifiedInstalled(offer, candidate), "Wrong post-install identity/version verified.");
    var msix = offer with { Installed = offer.Installed with { ProductCodes = [], PackageFamilyNames = ["Fixture.Editor_123456789abcd"] } };
    Check(SoftwareUpdatePolicy.VerifiedInstalled(msix, msix.Installed with { Version = msix.AvailableVersion }), "Stable MSIX PFN was not verified.");
    return Task.CompletedTask;
});

await Test("inspection and check are read-only at the backend contract", async () =>
{
    var fixture = new SoftwareFixture(); var progress = new RecordingProgress();
    Check(fixture.Engine.Inspect().Available, "Available fake provider was hidden.");
    var result = await fixture.Engine.CheckAsync(progress);
    Check(result.Complete && result.Offers.Count == 1, "Complete check was not returned.");
    Check(fixture.Backend.Calls.All(c => c is "Inspect" or "Check"), "Read-only operation acquired installation resources.");
    Check(fixture.Backend.AcceptedAgreements is null, "Check accepted agreements.");
    Check(progress.Messages.Count != 0, "Check progress was not reported.");
});

await Test("unavailable provider prevents catalog checks without bootstrapping", async () =>
{
    var fixture = new SoftwareFixture();
    fixture.Backend.Readiness = fixture.Backend.Readiness with { Available = false, CanInstall = false, Detail = "WinGet unavailable" };
    await RejectAsync(() => fixture.Engine.CheckAsync(), "Unavailable provider was queried.");
    Check(!fixture.Backend.Calls.Contains("Check") && !fixture.Backend.Calls.Contains("Lease"), "Unavailable check used the provider.");
});

await Test("incomplete duplicate and missing package checks cannot authorize", async () =>
{
    var fixture = new SoftwareFixture(); fixture.Backend.Complete = false;
    var incomplete = await fixture.Engine.CheckAsync();
    Reject(() => fixture.Engine.CreateInstallPlan(incomplete, Offer().PackageId), "Incomplete check authorized installation.");
    fixture.Backend.Complete = true; fixture.Backend.Offers = [Offer(), Offer()];
    var duplicate = await fixture.Engine.CheckAsync();
    Reject(() => fixture.Engine.CreateInstallPlan(duplicate, Offer().PackageId), "Ambiguous package authorized installation.");
    fixture.Backend.Offers = [Offer()]; var complete = await fixture.Engine.CheckAsync();
    Reject(() => fixture.Engine.CreateInstallPlan(complete, "Missing.Package"), "Missing package authorized installation.");
    Check(!fixture.Backend.Calls.Contains("Upgrade"), "Invalid review invoked Upgrade.");
});

await Test("case-insensitive package selection rejects aliases and retains native identity", async () =>
{
    var fixture = new SoftwareFixture();
    fixture.Backend.Offers = [Offer(), Offer() with { PackageId = "fixture.editor" }];
    var ambiguous = await fixture.Engine.CheckAsync();
    foreach (var id in new[] { "Fixture.Editor", "fixture.editor", "FIXTURE.EDITOR" })
        Reject(() => fixture.Engine.CreateInstallPlan(ambiguous, id), "Case-variant aliases bypassed unique identity selection.");
    fixture.Backend.Offers = [Offer()];
    var unique = await fixture.Engine.CheckAsync();
    var plan = fixture.Engine.CreateInstallPlan(unique, "FIXTURE.EDITOR");
    Check(plan.Offer.PackageId == "Fixture.Editor", "Case-insensitive selection rewrote native package identity.");
    Check((await fixture.Engine.InstallAsync(plan)).Outcome.Status == SoftwareUpdateStatus.Succeeded, "Unique case-insensitive package selection failed.");
    Check(fixture.Backend.OpenedOffer!.PackageId == "Fixture.Editor", "Selected casing leaked into native package resolution.");
});

await Test("forged copied and foreign checks and plans do not authorize", async () =>
{
    var fixture = new SoftwareFixture(); var check = await fixture.Engine.CheckAsync();
    Reject(() => fixture.Engine.CreateInstallPlan(check with { }, Offer().PackageId), "Copied check gained provenance.");
    Reject(() => fixture.Engine.CreateInstallPlan(new([Offer()], [], true, fixture.Clock.UtcNow), Offer().PackageId), "Forged check gained provenance.");
    var other = new SoftwareFixture();
    Reject(() => other.Engine.CreateInstallPlan(check, Offer().PackageId), "Foreign check gained provenance.");
    var plan = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
    await PreventInstall(fixture, plan with { });
    await PreventInstall(fixture, plan with { AcceptAgreements = true, ExpiresUtc = DateTime.MaxValue });
    await PreventInstall(other, plan);
    var actual = await fixture.Engine.InstallAsync(plan);
    Check(actual.Outcome.Status == SoftwareUpdateStatus.Succeeded, "Rejected copies consumed authentic authorization.");
});

await Test("public check and plan collection mutation cannot rewrite private authorization", async () =>
{
    var fixture = new SoftwareFixture(); var original = Offer();
    fixture.Backend.Offers = [original with { Agreements = [new("License", "Original terms", "")] }];
    var check = await fixture.Engine.CheckAsync();
    ((string[])check.Offers[0].Installed.ProductCodes)[0] = "Forged.Product";
    ((SoftwareAgreement[])check.Offers[0].Agreements)[0] = new("License", "Forged terms", "");
    ((SoftwareUpdateOffer[])check.Offers)[0] = Offer() with { AvailableVersion = "99.0.0" };
    var plan = fixture.Engine.CreateInstallPlan(check, original.PackageId, true);
    Check(plan.Offer.AvailableVersion == original.AvailableVersion, "Public check rewrote the private version.");
    Check(plan.Offer.Agreements[0].Text == "Original terms", "Public check rewrote the private terms.");
    ((string[])plan.Offer.Installed.ProductCodes)[0] = "Forged.Plan.Product";
    ((SoftwareAgreement[])plan.Offer.Agreements)[0] = new("License", "Forged plan terms", "");
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded, "Public mutations prevented the original valid authorization from being used.");
    Check(fixture.Backend.OpenedOffer!.Installed.ProductCodes[0] == original.Installed.ProductCodes[0], "Mutated public identity reached the backend.");
    Check(fixture.Backend.OpenedOffer.Agreements[0].Text == "Original terms", "Mutated public terms reached the backend.");
});

await Test("backend collection mutation cannot rewrite captured review evidence", async () =>
{
    var fixture = new SoftwareFixture(); var source = Offer(); fixture.Backend.Offers = [source];
    var check = await fixture.Engine.CheckAsync();
    ((string[])source.Installed.ProductCodes)[0] = "Changed.Backend.Product";
    var plan = fixture.Engine.CreateInstallPlan(check, source.PackageId);
    Check(plan.Offer.Installed.ProductCodes[0] != "Changed.Backend.Product", "Backend array aliased private evidence.");
    await PreventInstall(fixture, plan);
});

await Test("explicit agreement consent is required and forwarded exactly", async () =>
{
    var fixture = new SoftwareFixture();
    fixture.Backend.Offers = [Offer() with { Agreements = [new("Terms", "Read these synthetic terms.", "")] }];
    var check = await fixture.Engine.CheckAsync();
    Reject(() => fixture.Engine.CreateInstallPlan(check, Offer().PackageId), "Missing agreement consent authorized installation.");
    var plan = fixture.Engine.CreateInstallPlan(check, Offer().PackageId, true);
    Check(fixture.Backend.AcceptedAgreements is null, "Review itself accepted provider agreements.");
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded && fixture.Backend.AcceptedAgreements == true, "Explicit agreement consent was not forwarded.");
    var noTerms = new SoftwareFixture(); await noTerms.Engine.InstallAsync(await noTerms.Plan());
    Check(noTerms.Backend.AcceptedAgreements == false, "Agreement acceptance was enabled implicitly.");
});

await Test("15 minute boundary and backwards clock expire review evidence", async () =>
{
    foreach (var elapsed in new[] { TimeSpan.FromMinutes(15), TimeSpan.FromDays(1), TimeSpan.FromTicks(-1) })
    {
        var fixture = new SoftwareFixture(); var check = await fixture.Engine.CheckAsync();
        var plan = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
        fixture.Clock.Advance(elapsed);
        Reject(() => fixture.Engine.CreateInstallPlan(check, Offer().PackageId), "Expired check created another plan.");
        await PreventInstall(fixture, plan);
    }
    var valid = new SoftwareFixture(); var validPlan = await valid.Plan();
    valid.Clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromTicks(1));
    Check((await valid.Engine.InstallAsync(validPlan)).Outcome.Status == SoftwareUpdateStatus.Succeeded, "Review expired before the documented boundary.");
});

await Test("expiry during fresh resolution stops before installer", async () =>
{
    var fixture = new SoftwareFixture(); var plan = await fixture.Plan();
    fixture.Backend.OnOpen = expected => { fixture.Clock.Advance(TimeSpan.FromMinutes(15)); return expected; };
    await PreventInstall(fixture, plan);
    Check(fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed, "Expiry leaked the session or maintenance lease.");
});

await Test("new successful failed and incomplete checks invalidate older reviews", async () =>
{
    foreach (var mode in new[] { "complete", "incomplete", "failed", "unavailable" })
    {
        var fixture = new SoftwareFixture(); var old = await fixture.Engine.CheckAsync();
        var plan = fixture.Engine.CreateInstallPlan(old, Offer().PackageId);
        if (mode == "incomplete") fixture.Backend.Complete = false;
        if (mode == "failed") fixture.Backend.CheckException = new IOException("Synthetic catalog failure");
        if (mode == "unavailable") fixture.Backend.Readiness = fixture.Backend.Readiness with { Available = false };
        if (mode is "failed" or "unavailable") await RejectAsync(() => fixture.Engine.CheckAsync(), "Synthetic check failure was ignored.");
        else await fixture.Engine.CheckAsync();
        Reject(() => fixture.Engine.CreateInstallPlan(old, Offer().PackageId), "Older check survived a new " + mode + " check.");
        await PreventInstall(fixture, plan);
    }
});

await Test("readiness blocks review and is refreshed before installation", async () =>
{
    var ready = new SoftwareFixture().Backend.Readiness;
    var blocked = new[] { ready with { Available = false }, ready with { CanInstall = false },
        ready with { RestartPending = true }, ready with { RestartPending = null },
        ready with { SystemDriveFreeBytes = null }, ready with { SystemDriveFreeBytes = SoftwareUpdatePolicy.MinimumFreeBytes - 1 } };
    foreach (var state in blocked)
    {
        var fixture = new SoftwareFixture(); var check = await fixture.Engine.CheckAsync();
        fixture.Backend.Readiness = state;
        Reject(() => fixture.Engine.CreateInstallPlan(check, Offer().PackageId), "Unsafe readiness authorized review.");
        fixture.Backend.Readiness = ready; var plan = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
        fixture.Backend.Readiness = state; await PreventInstall(fixture, plan);
    }
    var boundary = new SoftwareFixture(); boundary.Backend.Readiness = ready with { SystemDriveFreeBytes = SoftwareUpdatePolicy.MinimumFreeBytes };
    Check((await boundary.Engine.InstallAsync(await boundary.Plan())).Outcome.Status == SoftwareUpdateStatus.Succeeded, "Exactly 2 GiB should meet the threshold.");
});

await Test("readiness changing during fresh resolution stops the installer", async () =>
{
    var fixture = new SoftwareFixture(); var plan = await fixture.Plan();
    fixture.Backend.OnOpen = expected => { fixture.Backend.Readiness = fixture.Backend.Readiness with { RestartPending = true }; return expected; };
    await PreventInstall(fixture, plan);
});

await Test("fresh source version pin installer agreement and installed metadata drift block", async () =>
{
    foreach (var (name, change) in OfferChanges())
    {
        var fixture = new SoftwareFixture(); var plan = await fixture.Plan(); fixture.Backend.OnOpen = change;
        await PreventInstall(fixture, plan);
        Check(fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed, "Drift cleanup failed: " + name);
    }
    foreach (var (name, change) in InstalledChanges())
    {
        var fixture = new SoftwareFixture(); var plan = await fixture.Plan();
        fixture.Backend.OnOpen = expected => expected with { Installed = change(expected.Installed) };
        await PreventInstall(fixture, plan);
        Check(fixture.Backend.SessionDisposed, "Inventory drift leaked session: " + name);
    }
});

await Test("successful update verifies inventory and disposes on one maintenance thread", async () =>
{
    var fixture = new SoftwareFixture(); var progress = new RecordingProgress(); var plan = await fixture.Plan();
    fixture.Backend.OnUpgrade = () => fixture.Clock.Advance(TimeSpan.FromSeconds(20));
    var result = await fixture.Engine.InstallAsync(plan, progress);
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded, "Synthetic valid update failed.");
    Check(result.Before.Version == "1.0.0" && result.After?.Version == "2.0.0", "Before/after evidence missing.");
    Check(result.CompletedUtc - result.StartedUtc == TimeSpan.FromSeconds(20), "Operation timestamps are not captured.");
    Check(fixture.Backend.Calls.Count(c => c == "Upgrade") == 1, "Update was not exactly once.");
    Check(fixture.Backend.ForwardedReviewExpiresUtc == plan.ExpiresUtc, "The original review deadline was not forwarded unchanged to the final native boundary.");
    Check(fixture.Backend.Calls.ToList().IndexOf("ReadInstalled") > fixture.Backend.Calls.ToList().IndexOf("Upgrade"), "Success was not based on post-install inventory.");
    Check(fixture.Backend.LeaseDisposed && fixture.Backend.SessionDisposed && fixture.Backend.ThreadOwnershipValid, "Native worker ownership or disposal failed.");
    Check(progress.Messages.Count != 0, "Install progress missing.");
    await PreventInstall(fixture, plan);
});

await Test("installer failure cancellation not available and review outcomes stay truthful", async () =>
{
    foreach (var status in new[] { SoftwareUpdateStatus.Failed, SoftwareUpdateStatus.Cancelled, SoftwareUpdateStatus.NotAvailable, SoftwareUpdateStatus.NeedsReview })
    {
        var fixture = new SoftwareFixture(); fixture.Backend.UpgradeOutcome = new(status, -123, 42, true, "Synthetic result");
        var result = await fixture.Engine.InstallAsync(await fixture.Plan());
        Check(result.Outcome.Status == status && result.Outcome.HResult == -123 && result.Outcome.InstallerErrorCode == 42,
            "Provider failure details were lost or normalized to success.");
        Check(result.Outcome.RebootRequired, "Restart requirement was lost.");
        Check(fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed, "Failure leaked resources.");
    }
});

await Test("claimed success with HRESULT or installer error cannot report success", async () =>
{
    foreach (var outcome in new[] { new SoftwareInstallOutcome(SoftwareUpdateStatus.Succeeded, unchecked((int)0x80004005), 0, false, "Bad HRESULT"),
        new SoftwareInstallOutcome(SoftwareUpdateStatus.Succeeded, 0, 1603, true, "Installer failure") })
    {
        var fixture = new SoftwareFixture(); fixture.Backend.UpgradeOutcome = outcome;
        var result = await fixture.Engine.InstallAsync(await fixture.Plan());
        Check(result.Outcome.Status == SoftwareUpdateStatus.Failed, "Contradictory success was trusted.");
        Check(result.Outcome.HResult == outcome.HResult && result.Outcome.InstallerErrorCode == outcome.InstallerErrorCode && result.Outcome.RebootRequired == outcome.RebootRequired,
            "Diagnostic result fields were discarded.");
    }
});

await Test("unverified no-op missing wrong and unreadable post-install state need review", async () =>
{
    var original = Offer(); var after = original.Installed with { Version = original.AvailableVersion };
    var invalid = new SoftwareInstalledPackage?[] { null, original.Installed, after with { Version = "3.0.0" },
        after with { PackageId = "Different.Id" }, after with { Scope = "System" }, after with { Channel = "beta" },
        after with { ProductCodes = ["Other"] }, after with { InstallerType = "Exe" }, after with { InstallerType = "Unknown" } };
    foreach (var state in invalid)
    {
        var fixture = new SoftwareFixture(); fixture.Backend.OnReadInstalled = _ => state;
        var result = await fixture.Engine.InstallAsync(await fixture.Plan());
        Check(result.Outcome.Status == SoftwareUpdateStatus.NeedsReview, "Unverified installation reported success.");
    }
    var unreadable = new SoftwareFixture(); unreadable.Backend.OnReadInstalled = _ => throw new IOException("Synthetic unreadable inventory");
    Check((await unreadable.Engine.InstallAsync(await unreadable.Plan())).Outcome.Status == SoftwareUpdateStatus.NeedsReview, "Unreadable inventory reported success.");
});

await Test("verified success retains restart requirement without starting another operation", async () =>
{
    var fixture = new SoftwareFixture(); fixture.Backend.UpgradeOutcome = fixture.Backend.UpgradeOutcome with { RebootRequired = true };
    var result = await fixture.Engine.InstallAsync(await fixture.Plan());
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded && result.Outcome.RebootRequired, "Verified restart-required result was lost.");
    Check(fixture.Backend.Calls.Count(c => c == "Upgrade") == 1, "Restart status triggered another installation.");
});

await Test("lease and open failures never reach installer and consume the review", async () =>
{
    foreach (var stage in new[] { "Lease", "Open" })
    {
        var fixture = new SoftwareFixture(); var plan = await fixture.Plan();
        if (stage == "Lease") fixture.Backend.LeaseException = new IOException("Synthetic busy maintenance");
        else fixture.Backend.OpenException = new IOException("Synthetic resolver failure");
        await PreventInstall(fixture, plan);
        fixture.Backend.LeaseException = null; fixture.Backend.OpenException = null;
        await PreventInstall(fixture, plan);
        if (stage == "Open") Check(fixture.Backend.LeaseDisposed, "Open failure leaked maintenance ownership.");
    }
});

await Test("exceptions after installer entry require review and never retry", async () =>
{
    foreach (var error in new Exception[] { new IOException("Synthetic installer crash"), new OperationCanceledException("Synthetic native cancellation") })
    {
        var fixture = new SoftwareFixture(); var plan = await fixture.Plan(); fixture.Backend.UpgradeException = error;
        var result = await fixture.Engine.InstallAsync(plan);
        Check(result.Outcome.Status == SoftwareUpdateStatus.NeedsReview, "Post-entry exception claimed no install occurred.");
        Check(fixture.Backend.LeaseDisposed && fixture.Backend.SessionDisposed, "Native exception leaked resources.");
        fixture.Backend.UpgradeException = null;
        await PreventInstall(fixture, plan);
    }
});

await Test("pre-cancelled check and install never reach provider work", async () =>
{
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    var checkFixture = new SoftwareFixture();
    await RejectAsync(() => checkFixture.Engine.CheckAsync(cancellationToken: cancelled.Token), "Pre-cancelled check was run.");
    Check(checkFixture.Backend.Calls.Count == 0, "Pre-cancelled check called provider.");
    var fixture = new SoftwareFixture(); var plan = await fixture.Plan();
    await PreventInstall(fixture, plan, cancelled.Token);
    Check(!fixture.Backend.Calls.Contains("Lease"), "Pre-cancelled installation acquired maintenance.");
});

await Test("check cancellation is propagated and cannot produce trusted evidence", async () =>
{
    var fixture = new SoftwareFixture(); using var cancel = new CancellationTokenSource();
    fixture.Backend.OnCheck = token => cancel.Cancel();
    await RejectAsync(() => fixture.Engine.CheckAsync(cancellationToken: cancel.Token), "Cancelled check produced evidence.");
    Check(fixture.Backend.CheckCancellationToken == cancel.Token, "Check cancellation was not forwarded.");
    Check(!fixture.Backend.Calls.Contains("Upgrade"), "Check cancellation invoked an installer.");
});

await Test("cancellation at lease or resolution boundaries prevents installer entry", async () =>
{
    foreach (var stage in new[] { "Lease", "Open" })
    {
        var fixture = new SoftwareFixture(); var plan = await fixture.Plan(); using var cancel = new CancellationTokenSource();
        if (stage == "Lease") fixture.Backend.OnLease = cancel.Cancel;
        else fixture.Backend.OnOpen = expected => { cancel.Cancel(); return expected; };
        var result = await fixture.Engine.InstallAsync(plan, cancellationToken: cancel.Token);
        Check(result.Outcome.Status == SoftwareUpdateStatus.Cancelled, "Pre-install cancellation was not reported.");
        Check(!fixture.Backend.Calls.Contains("Upgrade") && fixture.Backend.LeaseDisposed, "Cancelled preparation entered installer or leaked maintenance.");
        if (stage == "Open") Check(fixture.Backend.SessionDisposed, "Cancelled resolution leaked native session.");
    }
});

await Test("cancellation after native entry waits for outcome and still verifies", async () =>
{
    var fixture = new SoftwareFixture(); var plan = await fixture.Plan(); using var cancel = new CancellationTokenSource();
    fixture.Backend.OnUpgrade = cancel.Cancel;
    var result = await fixture.Engine.InstallAsync(plan, cancellationToken: cancel.Token);
    Check(result.Outcome.Status == SoftwareUpdateStatus.Succeeded && result.After?.Version == "2.0.0", "Cancellation hid a completed native installation.");
    Check(fixture.Backend.UpgradeCancellationToken == cancel.Token, "Final native preparation did not receive the cancellation token.");
    Check(fixture.Backend.Calls.Contains("ReadInstalled") && fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed, "Post-entry cancellation skipped verification or cleanup.");
});

await Test("parallel use of one or sibling plans can invoke only one installer", async () =>
{
    foreach (var samePlan in new[] { true, false })
    {
        var fixture = new SoftwareFixture(); var check = await fixture.Engine.CheckAsync();
        var first = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
        var second = samePlan ? first : fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        fixture.Backend.OnUpgrade = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture installer release timed out."); };
        var firstTask = fixture.Engine.InstallAsync(first);
        try
        {
            Check(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), "First synthetic installer did not enter.");
            var secondTask = fixture.Engine.InstallAsync(second);
            release.Set();
            Check((await firstTask.WaitAsync(TimeSpan.FromSeconds(10))).Outcome.Status == SoftwareUpdateStatus.Succeeded, "First authorized update failed.");
            await RejectAsync(() => secondTask.WaitAsync(TimeSpan.FromSeconds(10)), "Concurrent reuse was accepted.");
            Check(fixture.Backend.Calls.Count(c => c == "Upgrade") == 1 && fixture.Backend.MaximumActiveLeases == 1, "Concurrent authorization invoked more than one installer.");
        }
        finally { release.Set(); await firstTask; }
    }
});

await Test("cancelled operation waiting behind active installer does not consume native ownership", async () =>
{
    var fixture = new SoftwareFixture(); var check = await fixture.Engine.CheckAsync();
    var first = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
    var second = fixture.Engine.CreateInstallPlan(check, Offer().PackageId);
    using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var cancel = new CancellationTokenSource();
    fixture.Backend.OnUpgrade = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
    var firstTask = fixture.Engine.InstallAsync(first);
    try
    {
        Check(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), "Synthetic installer did not enter.");
        var waiting = fixture.Engine.InstallAsync(second, cancellationToken: cancel.Token); cancel.Cancel();
        await RejectAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)), "Waiting cancellation was ignored.");
        Check(fixture.Backend.Calls.Count(c => c == "Lease") == 1 && fixture.Backend.Calls.Count(c => c == "Upgrade") == 1, "Waiting cancellation entered native maintenance.");
    }
    finally { release.Set(); await firstTask; }
});

await Test("async review preparation yields while readiness is blocked and rechecks expiry", async () =>
{
    var fixture = new SoftwareFixture();
    var check = await fixture.Engine.CheckAsync();
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    fixture.Backend.OnInspect = () => { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new Exception("Review test timed out"); return fixture.Backend.Readiness; };
    var pending = fixture.Engine.CreateInstallPlanAsync(check, check.Offers[0].PackageId);
    try
    {
        Check(entered.Wait(TimeSpan.FromSeconds(3)) && !pending.IsCompleted, "Review blocked caller or failed to await readiness");
        fixture.Clock.Advance(TimeSpan.FromMinutes(16));
    }
    finally { release.Set(); }
    await RejectAsync(async () => { await pending; }, "Expired review was authorized after slow readiness");
    Check(!fixture.Backend.Calls.Contains("Upgrade"), "Preparation invoked installer");
});

Console.WriteLine($"Software update tests: {scenarios - failures}/{scenarios} scenarios, {checks} checks passed. No live provider or installers were invoked.");
return failures == 0 ? 0 : 1;
