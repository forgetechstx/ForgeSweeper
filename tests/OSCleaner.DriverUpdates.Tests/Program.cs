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
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException) { checks++; return; }
    throw new InvalidOperationException(message);
}
async Task RejectAsync(Func<Task> action, string message)
{
    try { await action(); }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException or IOException) { checks++; return; }
    throw new InvalidOperationException(message);
}
async Task PreventInstall(DriverFixture fixture, DriverInstallPlan plan)
{
    try
    {
        var result = await fixture.Engine.InstallAsync(plan);
        Check(result.Result.Status != DriverActionStatus.Succeeded, "Blocked operation reported success");
    }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or OperationCanceledException or UnauthorizedAccessException) { checks++; }
    Check(!fixture.Backend.Calls.Contains("Install"), "Blocked operation reached the installer");
}
async Task PreventRollback(DriverFixture fixture, DriverRollbackPlan plan)
{
    try
    {
        var result = await fixture.Engine.RollbackAsync(plan);
        Check(result.Result.Status != DriverActionStatus.Succeeded, "Blocked rollback reported success");
    }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or OperationCanceledException or UnauthorizedAccessException) { checks++; }
    Check(!fixture.Backend.Calls.Contains("Rollback"), "Blocked operation reached rollback");
}
DriverInventory Inventory(DriverDevice[] devices, bool complete = true) => new(devices, [], complete, DateTime.UtcNow);

string SourcePolicyCall(string method, params object[] arguments)
{
    var type = typeof(DriverUpdateEngine).Assembly.GetType("OSCleaner.Core.WindowsDriverSourcePolicy")
        ?? throw new InvalidOperationException("Driver source policy boundary missing");
    try
    {
        return (string)type.GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, arguments)!;
    }
    catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw;
    }
}
Dictionary<string, string> ClearSourcePolicy(bool resolvedKeyPresent = false)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GroupPolicy"] = "absent", ["GroupPolicyAU"] = "absent", ["MdmUpdate"] = "absent",
        ["Resolved"] = resolvedKeyPresent ? "present" : "absent", ["UnknownRouting"] = "absent"
    };
    foreach (var name in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive",
        "SetPolicyDrivenUpdateSourceForDriverUpdates", "SetPolicyDrivenUpdateSourceForFeatureUpdates",
        "SetPolicyDrivenUpdateSourceForQualityUpdates", "SetPolicyDrivenUpdateSourceForOtherUpdates" }) result[name] = "absent";
    return result;
}
string PolicyBlockReason(IReadOnlyDictionary<string, string> state)
{
    try { SourcePolicyCall("Evaluate", state); }
    catch (InvalidOperationException error) { checks++; return error.Message; }
    throw new InvalidOperationException("Unsafe source-policy evidence was accepted");
}

await Test("maintenance overview distinguishes driver check states and hides blocked review counts", async () =>
{
    var fixture = new DriverFixture();
    var scan = await fixture.Engine.ScanAsync();
    var now = scan.CompletedUtc;
    Check(MaintenanceOverview.Drivers(null, now).State == UpdateOverviewState.Unchecked, "Missing scan was reported as checked.");
    Check(MaintenanceOverview.Drivers(scan, now) == new UpdateOverview(UpdateOverviewState.Checked, now, 1, 1),
        "Completed scan did not summarize the reviewed offer.");
    foreach (var incomplete in new[]
    {
        scan with { Inventory = scan.Inventory with { Complete = false } },
        scan with { Search = scan.Search with { Complete = false } }
    })
        Check(MaintenanceOverview.Drivers(incomplete, now) == new UpdateOverview(UpdateOverviewState.Incomplete, now, 1, 0),
            "Incomplete scan implied that driver review is available.");
    foreach (var blocked in new[]
    {
        scan.Search with { SourceVerified = false },
        scan.Search with { SourceBlockReason = "Routing could not be verified." }
    })
        Check(MaintenanceOverview.Drivers(scan with { Search = blocked }, now) ==
            new UpdateOverview(UpdateOverviewState.SourceUnverified, now, 1, 0), "Source block disappeared in the overview.");
    Check(MaintenanceOverview.Drivers(scan, now + DriverUpdateEngine.ReviewLifetime).State == UpdateOverviewState.RefreshRequired,
        "An aged driver check was presented as current.");
});

await Test("unmanaged source requires known-clear deterministic routing evidence", () =>
{
    var state = ClearSourcePolicy();
    var absent = SourcePolicyCall("Evaluate", state);
    Check(absent.Length == 64, "Ordinary unmanaged policy did not produce a source fingerprint");
    Check(absent == SourcePolicyCall("Evaluate", state.Reverse().ToDictionary(p => p.Key, p => p.Value)), "Policy hashing depends on enumeration order");
    var resolved = ClearSourcePolicy(true);
    foreach (var name in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive" }) resolved[name] = "dword:0";
    var explicitClear = SourcePolicyCall("Evaluate", resolved);
    Check(explicitClear.Length == 64 && explicitClear != absent, "Known-clear resolved values were blocked or key/value presence was lost");
    var identity = SourcePolicyCall("BindSource", "same-unmanaged-service", false, absent);
    Check(identity.Length == 64 && identity != SourcePolicyCall("BindSource", "same-unmanaged-service", false, explicitClear), "Source identity did not bind policy evidence");
    Reject(() => SourcePolicyCall("BindSource", "same-service", true, absent), "Managed source was treated as authoritative for drivers");
    Reject(() => SourcePolicyCall("BindSource", "same-service", false, ""), "Source without policy evidence was accepted");
    return Task.CompletedTask;
});

await Test("managed authored and MDM policies stay outside driver installation", () =>
{
    foreach (var key in new[] { "GroupPolicy", "GroupPolicyAU", "MdmUpdate" })
    {
        var state = ClearSourcePolicy(); state[key] = "empty";
        Check(SourcePolicyCall("Evaluate", state).Length == 64, "An inspected empty policy key was treated as managed");
        foreach (var token in new[] { "configured", "unreadable", "invalid" })
        {
            state[key] = token;
            Reject(() => SourcePolicyCall("Evaluate", state), "Configured or unreadable policy accepted: " + key + "/" + token);
        }
    }
    return Task.CompletedTask;
});

await Test("partial unknown and split resolved category policies fail closed", () =>
{
    foreach (var value in new[] { "dword:0", "dword:1", "dword:-1", "dword:2", "invalid", "unreadable" })
    {
        var state = ClearSourcePolicy(true); state["SetPolicyDrivenUpdateSourceForDriverUpdates"] = value;
        Reject(() => SourcePolicyCall("Evaluate", state), "Partial or unknown driver routing accepted: " + value);
    }
    var split = ClearSourcePolicy(true);
    split["UseUpdateClassPolicySource"] = "dword:1";
    split["SetPolicyDrivenUpdateSourceForDriverUpdates"] = "dword:0";
    split["SetPolicyDrivenUpdateSourceForFeatureUpdates"] = "dword:1";
    split["SetPolicyDrivenUpdateSourceForQualityUpdates"] = "dword:1";
    split["SetPolicyDrivenUpdateSourceForOtherUpdates"] = "dword:1";
    Reject(() => SourcePolicyCall("Evaluate", split), "Split routing inferred authority from the default service");
    foreach (var key in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive" })
    {
        var state = ClearSourcePolicy(true); state[key] = "dword:1";
        Reject(() => SourcePolicyCall("Evaluate", state), "Active routing flag accepted: " + key);
        state[key] = "invalid";
        Reject(() => SourcePolicyCall("Evaluate", state), "Malformed routing flag accepted: " + key);
    }
    return Task.CompletedTask;
});

await Test("missing unreadable and unfamiliar policy evidence never becomes absence", () =>
{
    var missing = ClearSourcePolicy(); missing.Remove("MdmUpdate");
    Reject(() => SourcePolicyCall("Evaluate", missing), "Missing policy read was treated as an absent registry key");
    var extra = ClearSourcePolicy(); extra["UnknownEffectiveDriverSource"] = "dword:0";
    Reject(() => SourcePolicyCall("Evaluate", extra), "Unfamiliar evidence schema was accepted");
    var unknown = ClearSourcePolicy(true); unknown["UnknownRouting"] = "present";
    Reject(() => SourcePolicyCall("Evaluate", unknown), "New unknown category route was ignored");
    unknown["UnknownRouting"] = "absent"; unknown["Resolved"] = "unreadable";
    Reject(() => SourcePolicyCall("Evaluate", unknown), "Unreadable resolved policy was treated as absent");
    var inconsistent = ClearSourcePolicy(); inconsistent["IsWUfBDualScanActive"] = "dword:0";
    Reject(() => SourcePolicyCall("Evaluate", inconsistent), "Values on an absent registry key were trusted");
    return Task.CompletedTask;
});

await Test("active routing diagnostics identify the exact field and observed DWORD", () =>
{
    const string policyPath = @"HKLM\SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\PolicyState";
    foreach (var name in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive" })
    {
        var state = ClearSourcePolicy(true); state[name] = "dword:1";
        var reason = PolicyBlockReason(state);
        Check(reason.Contains(name, StringComparison.Ordinal) && reason.Contains(policyPath, StringComparison.OrdinalIgnoreCase),
            "Routing diagnostic omitted the exact registry field: " + reason);
        Check(reason.Contains("REG_DWORD 1 (0x00000001)", StringComparison.Ordinal),
            "Routing diagnostic omitted the observed value: " + reason);
    }
    return Task.CompletedTask;
});

await Test("minus-one category routing stays blocked with unsigned and hexadecimal evidence", () =>
{
    foreach (var name in new[] { "SetPolicyDrivenUpdateSourceForDriverUpdates", "SetPolicyDrivenUpdateSourceForFeatureUpdates",
        "SetPolicyDrivenUpdateSourceForQualityUpdates", "SetPolicyDrivenUpdateSourceForOtherUpdates" })
    {
        var state = ClearSourcePolicy(true); state[name] = "dword:-1";
        var reason = PolicyBlockReason(state);
        Check(reason.Contains(name, StringComparison.Ordinal) && reason.Contains(@"HKLM\SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\PolicyState", StringComparison.OrdinalIgnoreCase),
            "Category diagnostic omitted the exact registry field: " + reason);
        Check(reason.Contains("REG_DWORD 4294967295 (0xFFFFFFFF)", StringComparison.Ordinal),
            "DWORD sentinel was hidden or misreported as a signed policy setting: " + reason);
    }
    return Task.CompletedTask;
});

await Test("wrong-type and unknown routing values remain blocked with their evidence", () =>
{
    foreach (var name in new[] { "IsDeferralIsActive", "SetPolicyDrivenUpdateSourceForDriverUpdates" })
    {
        var state = ClearSourcePolicy(true); state[name] = "invalid:REG_SZ:1";
        var reason = PolicyBlockReason(state);
        Check(reason.Contains(name, StringComparison.Ordinal) && reason.Contains("REG_SZ", StringComparison.Ordinal) && reason.Contains('1'),
            "Wrong-type diagnostic discarded the observed field/type/value: " + reason);
    }
    foreach (var name in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive" })
        foreach (var value in new[] { "dword:-1", "dword:2", "unreadable" })
        {
            var state = ClearSourcePolicy(true); state[name] = value;
            Reject(() => SourcePolicyCall("Evaluate", state), "Unknown routing value was treated as clear: " + name + "/" + value);
        }
    return Task.CompletedTask;
});

await Test("local deferral and sentinel routing are diagnosed together without inferring driver authority", () =>
{
    var state = ClearSourcePolicy(true);
    state["UseUpdateClassPolicySource"] = "dword:0";
    state["IsWUfBConfigured"] = "dword:0";
    state["IsWUfBDualScanActive"] = "dword:0";
    state["IsDeferralIsActive"] = "dword:1";
    foreach (var name in new[] { "SetPolicyDrivenUpdateSourceForDriverUpdates", "SetPolicyDrivenUpdateSourceForFeatureUpdates",
        "SetPolicyDrivenUpdateSourceForQualityUpdates", "SetPolicyDrivenUpdateSourceForOtherUpdates" }) state[name] = "dword:-1";
    var reason = PolicyBlockReason(state);
    Check(reason.Contains("IsDeferralIsActive", StringComparison.Ordinal) && reason.Contains("REG_DWORD 1 (0x00000001)", StringComparison.Ordinal) &&
        reason.Contains("SetPolicyDrivenUpdateSourceForDriverUpdates", StringComparison.Ordinal) && reason.Contains("REG_DWORD 4294967295 (0xFFFFFFFF)", StringComparison.Ordinal),
        "Local policy diagnostic omitted the flag or the driver-category evidence: " + reason);
    return Task.CompletedTask;
});

DriverSearch SearchWithSource(Func<(string Identity, string Description)> inspect, Func<string, string, DriverSearch> search)
{
    var method = typeof(WindowsDriverUpdates).GetMethod("SearchWithSource", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException("Driver source preparation boundary missing");
    try { return (DriverSearch)method.Invoke(null, [inspect, search])!; }
    catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
    { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
}

await Test("initial source-policy blocks allow informational search without granting source authority", () =>
{
    foreach (var error in new Exception[] { new InvalidOperationException("Synthetic unsupported driver routing"),
        new UnauthorizedAccessException("Synthetic denied policy read"), new System.Runtime.InteropServices.COMException("Synthetic source COM failure", unchecked((int)0x80070005)) })
    {
        var inspections = 0; var searches = 0;
        var result = SearchWithSource(() => { inspections++; throw error; }, (identity, description) =>
        {
            searches++;
            Check(identity == "" && !string.IsNullOrWhiteSpace(description), "Informational search received a fabricated identity or omitted its source description");
            return new([FakeDriverBackend.DefaultOffer], [], description, true, DateTime.UtcNow, SourceVerified: true);
        });
        Check(inspections == 1 && searches == 1 && result.Complete && result.Offers.Count == 1 && !result.SourceVerified,
            "Unverified source prevented informational discovery or became verified from the callback's assertion");
        Check(result.Offers[0].SourceIdentity == "" && result.Offers[0].MetadataComplete && result.Offers[0].Title == FakeDriverBackend.DefaultOffer.Title,
            "Informational discovery fabricated source authority or discarded readable package metadata");
        Check(result.Notices.Count == 1 && result.SourceBlockReason.Contains(error.Message, StringComparison.Ordinal) &&
            result.Notices[0].Contains(result.SourceBlockReason, StringComparison.Ordinal), "Source failure was lost or duplicated");
        Check(!result.Notices[0].Contains("source changed", StringComparison.OrdinalIgnoreCase) &&
            !result.Notices[0].Contains("search was incomplete", StringComparison.OrdinalIgnoreCase),
            "Successful informational search was misreported as a changed source or an incomplete query");
        if (error is InvalidOperationException)
            Check(!result.SourceBlockReason.Contains("0x80131509", StringComparison.OrdinalIgnoreCase), "Policy limitation was presented as a native HRESULT failure");
        if (error is System.Runtime.InteropServices.COMException)
            Check(result.SourceBlockReason.Contains("0x80070005", StringComparison.OrdinalIgnoreCase), "Native source failure lost its HRESULT");
    }
    return Task.CompletedTask;
});

await Test("missing source identity or description allows only informational discovery", () =>
{
    foreach (var metadata in new[] { ("", "Configured source"), (" ", "Configured source"), ("identity", ""), ("identity", " ") })
    {
        var searches = 0; var inspections = 0;
        var result = SearchWithSource(() => { inspections++; return metadata; }, (identity, description) =>
        {
            searches++;
            Check(identity == "" && !string.IsNullOrWhiteSpace(description), "Incomplete source metadata was forwarded as trusted identity");
            return new([FakeDriverBackend.DefaultOffer], [], description, true, DateTime.UtcNow);
        });
        Check(searches == 1 && inspections == 1 && result.Complete && !result.SourceVerified && result.Offers.Count == 1 &&
            result.Offers[0].SourceIdentity == "" && result.Notices.Count == 1 && !string.IsNullOrWhiteSpace(result.SourceBlockReason),
            "Incomplete source metadata prevented discovery or granted installation authority");
    }
    return Task.CompletedTask;
});

await Test("stable verified source preserves query results and grants explicit source verification", () =>
{
    var inspections = 0; var searches = 0;
    var expected = new DriverSearch([FakeDriverBackend.DefaultOffer with { SourceIdentity = "source-fingerprint" }], ["Synthetic search notice"],
        "Verified fixture source", true, DateTime.UtcNow);
    var actual = SearchWithSource(() => { inspections++; return ("source-fingerprint", "Verified fixture source"); }, (identity, description) =>
    {
        searches++;
        Check(identity == "source-fingerprint" && description == "Verified fixture source", "Verified source metadata changed before search");
        return expected;
    });
    Check(inspections == 2 && searches == 1 && actual.SourceVerified && actual.SourceBlockReason == "" && actual.Complete &&
        actual.CapturedUtc == expected.CapturedUtc && actual.Source == expected.Source && actual.Offers.SequenceEqual(expected.Offers) &&
        actual.Notices.SequenceEqual(expected.Notices), "Stable source was not verified before/after search or changed readable query results");
    return Task.CompletedTask;
});

await Test("changed or unreadable source after discovery preserves offers without installation authority", () =>
{
    foreach (var state in new[] { "changed", "unreadable", "missing identity", "missing description" })
    {
        var inspections = 0; var searches = 0;
        var result = SearchWithSource(() =>
        {
            inspections++;
            if (inspections == 1) return ("reviewed-source", "Verified fixture source");
            return state switch
            {
                "changed" => ("different-source", "Changed source"),
                "missing identity" => ("", "Unverified source"),
                "missing description" => ("reviewed-source", ""),
                _ => throw new InvalidOperationException("Synthetic source became unreadable")
            };
        }, (identity, description) =>
        {
            searches++;
            return new([FakeDriverBackend.DefaultOffer with { SourceIdentity = identity }], [], description, true, DateTime.UtcNow, SourceVerified: true);
        });
        Check(inspections == 2 && searches == 1 && result.Complete && !result.SourceVerified && result.Offers.Count == 1,
            "Post-search source change lost completed discovery or retained verification: " + state);
        Check(result.Offers[0].SourceIdentity == "" && result.Offers[0].MetadataComplete && !string.IsNullOrWhiteSpace(result.SourceBlockReason),
            "Post-search source change retained an authorization identity or destroyed readable metadata: " + state);
        Check(result.Notices.Count == 1 && result.Notices[0].Contains(result.SourceBlockReason, StringComparison.Ordinal),
            "Post-search source change was duplicated or omitted: " + state);
    }
    return Task.CompletedTask;
});

await Test("initially unverified discovery is never promoted by a later healthy source", () =>
{
    var inspections = 0;
    var result = SearchWithSource(() =>
    {
        inspections++;
        if (inspections == 1) throw new InvalidOperationException("Synthetic initial policy block");
        return ("later-healthy-source", "Later verified source");
    }, (_, description) => new([FakeDriverBackend.DefaultOffer with { SourceIdentity = "later-healthy-source" }], [], description, true, DateTime.UtcNow, SourceVerified: true));
    Check(inspections == 1 && result.Complete && !result.SourceVerified && result.Offers[0].SourceIdentity == "" &&
        result.SourceBlockReason.Contains("Synthetic initial policy block", StringComparison.Ordinal),
        "A later healthy source or callback assertion authorized results whose source was initially unknown");
    return Task.CompletedTask;
});

await Test("native source block cannot be overridden by a spoofed verified search result", () =>
{
    var result = SearchWithSource(() => ("verified-source", "Verified source"), (identity, description) =>
        new([FakeDriverBackend.DefaultOffer with { SourceIdentity = identity }], [], description, true, DateTime.UtcNow,
            "Synthetic native source mismatch", SourceVerified: true));
    Check(result.Complete && !result.SourceVerified && result.Offers.Single().SourceIdentity == "" &&
        result.SourceBlockReason.Contains("Synthetic native source mismatch", StringComparison.Ordinal),
        "Trusted preparation overwrote a native source block or trusted callback verification blindly");
    return Task.CompletedTask;
});

await Test("an offer bound to a different source revokes verification for the whole check", () =>
{
    var result = SearchWithSource(() => ("verified-source", "Verified source"), (identity, description) => new(
        [FakeDriverBackend.DefaultOffer with { SourceIdentity = identity },
         FakeDriverBackend.DefaultOffer with { UpdateId = "87654321-4321-4321-8765-123456789abc", SourceIdentity = "different-source" }],
        [], description, true, DateTime.UtcNow, SourceVerified: true));
    Check(result.Complete && result.Offers.Count == 2 && !result.SourceVerified && !string.IsNullOrWhiteSpace(result.SourceBlockReason),
        "Mixed-source offers retained installation authority or disappeared from informational results");
    Check(result.Offers.All(offer => offer.SourceIdentity == "" && offer.MetadataComplete),
        "Mixed-source results retained an authorization identity or lost readable package metadata");
    return Task.CompletedTask;
});

await Test("informational zero-result and partial checks retain their actual query outcomes", async () =>
{
    foreach (var complete in new[] { true, false })
    {
        var notices = complete ? Array.Empty<string>() : new[] { "Synthetic Windows Update query warning" };
        var result = SearchWithSource(() => throw new InvalidOperationException("Synthetic policy block"), (_, description) =>
            new(complete ? [] : [FakeDriverBackend.DefaultOffer], notices, description, complete, DateTime.UtcNow));
        Check(result.Complete == complete && !result.SourceVerified && result.Offers.Count == (complete ? 0 : 1) &&
            !string.IsNullOrWhiteSpace(result.SourceBlockReason), "Informational mode changed the query outcome or omitted its source restriction");
        Check(notices.All(notice => result.Notices.Contains(notice)) && result.Notices.Count == notices.Length + 1,
            "Informational mode lost a query warning or duplicated its source notice");
        var fixture = new DriverFixture(); fixture.Backend.OnSearch = () => result;
        var scan = await fixture.Engine.ScanAsync();
        Check(scan.Candidates.All(candidate => !candidate.CanInstall), "Informational partial/empty query produced an eligible update");
        Check(!fixture.Backend.Calls.Any(call => call is "Open" or "Download" or "Export" or "Install" or "Rollback"),
            "Informational discovery reached package preparation or mutation");
    }
});

await Test("source verification never promotes malformed package metadata or a partial query", async () =>
{
    foreach (var verified in new[] { true, false })
    {
        var result = SearchWithSource(() => verified ? ("verified-source", "Verified source") : throw new InvalidOperationException("Synthetic policy block"),
            (identity, description) => new([FakeDriverBackend.DefaultOffer with { MetadataComplete = false, SourceIdentity = identity }],
                ["Synthetic partial query"], description, false, DateTime.UtcNow));
        Check(!result.Complete && result.Offers.Count == 1 && !result.Offers[0].MetadataComplete,
            "Source evaluation promoted incomplete search or malformed package metadata");
        var fixture = new DriverFixture(); fixture.Backend.OnSearch = () => result;
        var scan = await fixture.Engine.ScanAsync();
        Check(!scan.Candidates.Single().CanInstall, "A verified source authorized incomplete package metadata or a partial search");
        var offer = scan.Candidates[0].Offer;
        Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Incomplete discovery authorized review");
    }
});

await Test("missing positive source verification blocks complete offers without relying on warning text", async () =>
{
    var fixture = new DriverFixture();
    fixture.Backend.OnSearch = () => new([FakeDriverBackend.DefaultOffer], [], "Fixture source", true, fixture.Clock.UtcNow);
    var scan = await fixture.Engine.ScanAsync();
    Check(scan.Search.Complete && !scan.Search.SourceVerified && scan.Search.SourceBlockReason == "" &&
        !scan.Candidates.Single().CanInstall, "Default or absent positive verification authorized complete offers with a nonempty source identity");
    var offer = scan.Candidates[0].Offer;
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Unverified source authorized review without a warning string");
    Reject(() => fixture.Engine.CreateInstallPlan(scan with { Search = scan.Search with { SourceVerified = true } }, offer.UpdateId, offer.Revision),
        "Copied public verification flag manufactured source authority");
    if (scan.Search.Offers is DriverOffer[] displayedOffers) displayedOffers[0] = offer with { SourceIdentity = "forged-verified-source" };
    if (scan.Candidates is DriverCandidate[] displayedCandidates) displayedCandidates[0] = displayedCandidates[0] with { CanInstall = true, Device = FakeDriverBackend.DefaultDevice };
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Mutating public informational results overrode private source verification");
    Check(!fixture.Backend.Calls.Any(call => call is "Open" or "Download" or "Export" or "Install" or "Rollback"),
        "Unverified review attempts reached a native package action");
});

await Test("explicit source block overrides otherwise complete eligible offers", async () =>
{
    var fixture = new DriverFixture();
    fixture.Backend.OnSearch = () => new([FakeDriverBackend.DefaultOffer], [], "Fixture source", true, fixture.Clock.UtcNow,
        "Synthetic source verification blocked", SourceVerified: true);
    var scan = await fixture.Engine.ScanAsync();
    Check(scan.Search.Complete && scan.Search.SourceBlockReason == "Synthetic source verification blocked" && !scan.Candidates.Single().CanInstall,
        "Contradictory complete-search metadata overrode an explicit source block");
    var offer = scan.Candidates.Single().Offer;
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Source-blocked search authorized an installation plan");
    Reject(() => fixture.Engine.CreateInstallPlan(scan with { Search = scan.Search with { SourceBlockReason = "", SourceVerified = true } }, offer.UpdateId, offer.Revision),
        "Copied public search metadata erased the private source block");
    if (scan.Search.Offers is DriverOffer[] displayedOffers)
        displayedOffers[0] = offer with { SourceIdentity = "fabricated-public-source", MetadataComplete = true };
    if (scan.Candidates is DriverCandidate[] displayedCandidates)
        displayedCandidates[0] = displayedCandidates[0] with { CanInstall = true, Device = FakeDriverBackend.DefaultDevice };
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision),
        "Mutated public offer or candidate data erased the privately retained source block");
    Check(!fixture.Backend.Calls.Any(call => call is "Download" or "Export" or "Install" or "Rollback"), "Source-block regression reached driver mutation");
});

await Test("new driver routing invalidates review with an unchanged default service", async () =>
{
    const string sameDefaultService = "same-GUID-managed-flag-and-URL";
    var state = ClearSourcePolicy();
    var fixture = new DriverFixture();
    fixture.Backend.Offers = [FakeDriverBackend.DefaultOffer with
    {
        SourceIdentity = SourcePolicyCall("BindSource", sameDefaultService, false, SourcePolicyCall("Evaluate", state))
    }];
    var plan = await fixture.InstallPlan();
    state["Resolved"] = "present";
    state["SetPolicyDrivenUpdateSourceForDriverUpdates"] = "dword:1";
    fixture.Backend.OnOpen = expected => expected with
    {
        SourceIdentity = SourcePolicyCall("BindSource", sameDefaultService, false, SourcePolicyCall("Evaluate", state))
    };
    await PreventInstall(fixture, plan);
    Check(!fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Export"), "Changed routing allowed package preparation");
});

await Test("verified service or clear-policy fingerprint changes invalidate installation review", async () =>
{
    foreach (var changeService in new[] { true, false })
    {
        var originalPolicy = SourcePolicyCall("Evaluate", ClearSourcePolicy());
        var changedState = ClearSourcePolicy(true);
        foreach (var name in new[] { "UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive" }) changedState[name] = "dword:0";
        var changedPolicy = SourcePolicyCall("Evaluate", changedState);
        var originalIdentity = SourcePolicyCall("BindSource", "verified-service-one", false, originalPolicy);
        var changedIdentity = SourcePolicyCall("BindSource", changeService ? "verified-service-two" : "verified-service-one", false,
            changeService ? originalPolicy : changedPolicy);
        Check(originalIdentity != changedIdentity && changedIdentity.Length == 64,
            "Changed verified service or clear policy evidence did not produce a different identity");
        var fixture = new DriverFixture();
        fixture.Backend.Offers = [FakeDriverBackend.DefaultOffer with { SourceIdentity = originalIdentity }];
        var plan = await fixture.InstallPlan();
        fixture.Backend.OnOpen = expected => expected with { SourceIdentity = changedIdentity };
        await PreventInstall(fixture, plan);
        Check(!fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Export"),
            "Changed verified source identity allowed package preparation");
    }
});

await Test("inspection and scan do not download export install or rollback", async () =>
{
    var fixture = new DriverFixture(); fixture.Engine.Inspect();
    var inventory = await fixture.Engine.InventoryAsync(); var scan = await fixture.Engine.ScanAsync();
    Check(inventory.Devices.Count == 1 && scan.Candidates.Single().CanInstall, "Eligible fixture was not offered for review");
    Check(!fixture.Backend.Calls.Any(c => c is "Download" or "Export" or "Install" or "Rollback"), "Read-only workflow changed a driver");
});

await Test("protected and unknown device metadata are blocked", () =>
{
    var good = FakeDriverBackend.DefaultDevice;
    var variants = new[]
    {
        good with { ClassGuid = "{4D36E97B-E325-11CE-BFC1-08002BE10318}", ClassName = "SCSIAdapter" },
        good with { ClassGuid = "{4D36E972-E325-11CE-BFC1-08002BE10318}", ClassName = "Net" },
        good with { ClassGuid = "{4D36E968-E325-11CE-BFC1-08002BE10318}", ClassName = "Display" },
        good with { ClassGuid = "{4D36E96B-E325-11CE-BFC1-08002BE10318}", ClassName = "Keyboard" },
        good with { ClassGuid = "{4D36E97D-E325-11CE-BFC1-08002BE10318}", ClassName = "System" },
        good with { ClassGuid = "invalid" }, good with { MetadataComplete = false }, good with { IsStarted = false },
        good with { ServiceStart = 0 }, good with { ServiceStart = 1 }, good with { ServiceStart = 2 }, good with { ServiceStart = null },
        good with { ServiceName = "" }, good with { HasBootFlags = true }, good with { HasBootFlags = null },
        good with { HasFilters = true }, good with { HasFilters = null }, good with { InfName = "usbvideo.inf" },
        good with { InfName = @"..\oem42.inf" }, good with { InfName = "oem42.inf /delete-driver" },
        good with { HardwareIds = [] }, good with { InstanceId = "" }, good with { Version = "" },
        good with { Provider = "" }, good with { DriverDate = "" }
    };
    Check(DriverUpdatePolicy.GetBlockReason(good) is null, "Ordinary eligible peripheral was blocked");
    foreach (var device in variants) Check(DriverUpdatePolicy.GetBlockReason(device) is not null, "Unsafe or incomplete device was eligible: " + device);
    foreach (var inf in new[] { "oem1.inf", "OEM001.INF" }) Check(DriverUpdatePolicy.IsOemInf(inf), "Valid OEM package name rejected");
    foreach (var inf in new[] { "oem1.inf\n", "oem1.inf:stream", "*", @"C:\Windows\INF\oem1.inf", "oem-1.inf", "oem.inf" })
        Check(!DriverUpdatePolicy.IsOemInf(inf), "Unsafe package name accepted: " + inf);
    return Task.CompletedTask;
});

await Test("ambiguous incomplete bundled and interactive offers remain blocked", () =>
{
    var good = FakeDriverBackend.DefaultOffer; var device = FakeDriverBackend.DefaultDevice;
    var variants = new[]
    {
        good with { UpdateId = "bad-id" }, good with { UpdateId = Guid.Empty.ToString("D") },
        good with { UpdateId = "{" + good.UpdateId + "}" }, good with { Revision = -1 }, good with { SourceIdentity = "" },
        good with { Title = "" }, good with { Provider = "" }, good with { DriverDate = "" },
        good with { MetadataComplete = false }, good with { HasBundledUpdates = true }, good with { RequiresInteraction = true },
        good with { Entries = [] }, good with { Entries = [good.Entries[0], good.Entries[0]] },
        good with { Entries = [good.Entries[0] with { HardwareId = "" }] },
        good with { Entries = [good.Entries[0] with { ClassName = "Media" }] },
        good with { EulaAccepted = false, EulaText = "" }
    };
    foreach (var offer in variants) Check(!DriverUpdatePolicy.Evaluate(offer, Inventory([device]), true).CanInstall, "Unsafe offer was eligible: " + offer);
    Check(!DriverUpdatePolicy.Evaluate(good, Inventory([device]), false).CanInstall, "Partial search accepted");
    Check(!DriverUpdatePolicy.Evaluate(good, Inventory([device], false), true).CanInstall, "Partial inventory accepted");
    Check(!DriverUpdatePolicy.Evaluate(good, Inventory([]), true).CanInstall, "Missing target accepted");
    Check(!DriverUpdatePolicy.Evaluate(good, Inventory([device, device with { InstanceId = "SECOND" }]), true).CanInstall, "Multiple matching devices accepted");
    var compatible = good with { Entries = [good.Entries[0] with { HardwareId = device.CompatibleIds[0] }] };
    Check(DriverUpdatePolicy.Evaluate(compatible, Inventory([device]), true).CanInstall, "Unique compatible-ID match was rejected");
    Check(!DriverUpdatePolicy.Evaluate(compatible, Inventory([device, device with { InstanceId = "SECOND", HardwareIds = ["DIFFERENT"] }]), true).CanInstall,
        "Compatible-ID match hid a second target");
    return Task.CompletedTask;
});

await Test("same-device and same-offer checks bind meaningful identity", () =>
{
    var device = FakeDriverBackend.DefaultDevice; var offer = FakeDriverBackend.DefaultOffer;
    Check(DriverUpdatePolicy.SameDevice(device, device with { Name = "Renamed display label" }), "Display label was treated as driver identity");
    foreach (var changed in new[] { device with { InstanceId = "OTHER" }, device with { Version = "2.0" }, device with { InfName = "oem43.inf" },
        device with { ServiceName = "Other" }, device with { HasBootFlags = true }, device with { CompatibleIds = ["OTHER"] } })
        Check(!DriverUpdatePolicy.SameDevice(device, changed), "Device identity change was ignored");
    foreach (var changed in new[] { offer with { Revision = 8 }, offer with { SourceIdentity = "different-source" }, offer with { EulaText = "New terms" },
        offer with { Entries = [offer.Entries[0] with { HardwareId = "OTHER" }] }, offer with { HasBundledUpdates = true } })
        Check(!DriverUpdatePolicy.SameOffer(offer, changed), "Offer identity change was ignored");
    Check(DriverUpdatePolicy.SameOffer(offer, offer with { EulaAccepted = false }), "License acceptance state incorrectly changed package identity");
    return Task.CompletedTask;
});

await Test("forged cross-engine and wrong-revision scans cannot authorize installation", async () =>
{
    var fixture = new DriverFixture(); var scan = await fixture.Engine.ScanAsync(); var offer = scan.Candidates[0].Offer;
    var forged = new DriverScan(scan.Inventory, scan.Search, scan.Candidates, scan.CompletedUtc);
    Reject(() => fixture.Engine.CreateInstallPlan(forged, offer.UpdateId, offer.Revision), "Forged scan accepted");
    Reject(() => new DriverFixture().Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Cross-engine scan accepted");
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision + 1), "Wrong update revision accepted");
    Reject(() => fixture.Engine.CreateInstallPlan(scan, Guid.NewGuid().ToString(), offer.Revision), "Unknown update accepted");
    Check(!fixture.Backend.Calls.Contains("Install"), "Unauthorized installation reached backend");
});

await Test("forged install plans never reach download or installation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    var forged = new DriverInstallPlan(plan.Id, plan.Offer, plan.Device, plan.AcceptLicense, plan.ExpiresUtc);
    await PreventInstall(fixture, forged);
    Check(!fixture.Backend.Calls.Contains("Download"), "Forged plan reached download");
});

await Test("mutating displayed scan candidates cannot manufacture eligibility", async () =>
{
    var fixture = new DriverFixture(); fixture.Backend.Offers = [fixture.Backend.Offers[0] with { HasBundledUpdates = true }];
    var scan = await fixture.Engine.ScanAsync(); var candidate = scan.Candidates[0];
    if (scan.Candidates is DriverCandidate[] array) array[0] = candidate with { CanInstall = true, Offer = candidate.Offer with { HasBundledUpdates = false }, Device = FakeDriverBackend.DefaultDevice };
    else if (scan.Candidates is IList<DriverCandidate> list && !list.IsReadOnly) list[0] = candidate with { CanInstall = true };
    Reject(() => fixture.Engine.CreateInstallPlan(scan, candidate.Offer.UpdateId, candidate.Offer.Revision), "Public candidate values overrode private evidence");
});

await Test("license acceptance requires explicit review and is forwarded exactly", async () =>
{
    var fixture = new DriverFixture(); fixture.Backend.Offers = [fixture.Backend.Offers[0] with { EulaAccepted = false, EulaText = "Synthetic license terms" }];
    var scan = await fixture.Engine.ScanAsync(); var offer = scan.Candidates[0].Offer;
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Unaccepted terms authorized install implicitly");
    Check(fixture.Backend.AcceptedLicense is null, "Scan accepted license terms");
    var plan = fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision, true);
    await fixture.Engine.InstallAsync(plan);
    Check(fixture.Backend.AcceptedLicense == true, "Explicit license acceptance was lost");
});

await Test("reviewed installation follows download export verify install order on one worker", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    var result = await fixture.Engine.InstallAsync(plan);
    var calls = fixture.Backend.Calls.ToList();
    Check(result.Result.Status == DriverActionStatus.Succeeded && result.After?.Version == "2.0.0.0", "Successful fixture installation was not verified");
    Check(calls.IndexOf("Download") < calls.IndexOf("Export") && calls.IndexOf("Export") < calls.IndexOf("Verify") && calls.IndexOf("Verify") < calls.IndexOf("Install"), "Preparation order was unsafe");
    Check(calls.Count(c => c == "Install") == 1 && fixture.Backend.OpenedOffer?.UpdateId == plan.Offer.UpdateId && fixture.Backend.OpenedOffer.Revision == plan.Offer.Revision,
        "Installation was not limited to the reviewed package");
    Check(fixture.Backend.ExportedDevice?.InfName == plan.Device.InfName && result.Backup is not null, "Prior OEM package was not retained in result");
    Check(fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed && fixture.Backend.ThreadOwnershipValid, "Worker failed thread-affine ownership or resource release");
    Check(fixture.Backend.AcceptedLicense == false, "Accepted license was changed unnecessarily");
});

foreach (var state in new[] { "nonadmin", "restart", "restart unknown", "space unknown", "low space" })
{
    await Test("current readiness blocks install: " + state, async () =>
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.Readiness = state switch
        {
            "nonadmin" => fixture.Backend.Readiness with { IsElevated = false },
            "restart" => fixture.Backend.Readiness with { RestartPending = true },
            "restart unknown" => fixture.Backend.Readiness with { RestartPending = null },
            "space unknown" => fixture.Backend.Readiness with { SystemDriveFreeBytes = null },
            _ => fixture.Backend.Readiness with { SystemDriveFreeBytes = 0 }
        };
        await PreventInstall(fixture, plan);
    });
}

foreach (var change in new[] { "revision", "source", "entry", "bundle", "license" })
{
    await Test("fresh package resolution must match review: " + change, async () =>
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.OnOpen = expected => change switch
        {
            "revision" => expected with { Revision = expected.Revision + 1 },
            "source" => expected with { SourceIdentity = "changed-source" },
            "entry" => expected with { Entries = [expected.Entries[0] with { HardwareId = "OTHER" }] },
            "bundle" => expected with { HasBundledUpdates = true },
            _ => expected with { EulaText = "Changed license" }
        };
        await PreventInstall(fixture, plan);
        Check(!fixture.Backend.Calls.Contains("Download"), "Changed package was downloaded without a fresh review");
    });
}

foreach (var step in new[] { "before download", "after download", "after export", "after verify" })
{
    await Test("changed installed driver blocks installation: " + step, async () =>
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        void Change() => fixture.Backend.Devices = [fixture.Backend.Devices[0] with { Version = "9.0.0.0", InfName = "oem99.inf" }];
        switch (step)
        {
            case "before download": Change(); break;
            case "after download": fixture.Backend.OnDownload = Change; break;
            case "after export": fixture.Backend.OnExport = Change; break;
            default: fixture.Backend.OnVerify = Change; break;
        }
        await PreventInstall(fixture, plan);
    });
}

await Test("new matching device appearing during preparation blocks installation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.OnDownload = () => fixture.Backend.Devices = [fixture.Backend.Devices[0], fixture.Backend.Devices[0] with { InstanceId = "SECOND" }];
    await PreventInstall(fixture, plan);
});

await Test("partial inventory appearing during preparation blocks installation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.OnDownload = () => fixture.Backend.InventoryComplete = false;
    await PreventInstall(fixture, plan);
});

await Test("export failures and changed backup bytes never reach installation", async () =>
{
    foreach (var exportError in new[] { true, false })
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        if (exportError) fixture.Backend.ExportException = new IOException("Synthetic export failure"); else fixture.Backend.BackupValid = false;
        await PreventInstall(fixture, plan);
        Check(fixture.Backend.LeaseDisposed && fixture.Backend.SessionDisposed, "Failed preparation retained maintenance ownership");
    }
});

await Test("restart arising after export blocks installation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.OnExport = () => fixture.Backend.Readiness = fixture.Backend.Readiness with { RestartPending = true };
    await PreventInstall(fixture, plan);
});

await Test("maintenance ownership failure prevents all package work", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.LeaseException = new InvalidOperationException("Another maintenance operation owns the lock");
    await PreventInstall(fixture, plan);
    Check(!fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Export"), "Preparation bypassed maintenance ownership");
});

foreach (var status in new[] { DriverActionStatus.Failed, DriverActionStatus.Partial, DriverActionStatus.Cancelled, DriverActionStatus.NeedsReview })
{
    await Test("non-success download blocks installation: " + status, async () =>
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.DownloadResult = new(status, unchecked((int)0x80240022), false, "Synthetic non-success download");
        await PreventInstall(fixture, plan);
        Check(!fixture.Backend.Calls.Contains("Export"), "Failed download continued to export");
    });
}

await Test("install plans expire with fifteen-minute evidence", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromTicks(1));
    await PreventInstall(fixture, plan);
    var current = new DriverFixture(); var scan = await current.Engine.ScanAsync(); current.Clock.Advance(TimeSpan.FromSeconds(-1));
    Reject(() => current.Engine.CreateInstallPlan(scan, scan.Candidates[0].Offer.UpdateId, scan.Candidates[0].Offer.Revision), "Future-dated scan was accepted");
});

await Test("fresh scan invalidates earlier installation plans", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); await fixture.Engine.ScanAsync();
    await PreventInstall(fixture, plan);
});

await Test("installation consumes every prior authorization even on failure", async () =>
{
    var fixture = new DriverFixture(); var scan = await fixture.Engine.ScanAsync(); var offer = scan.Candidates[0].Offer;
    var first = fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision);
    var other = fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision);
    fixture.Backend.InstallResult = new(DriverActionStatus.Failed, 5, false, "Synthetic install failure");
    var result = await fixture.Engine.InstallAsync(first);
    Check(result.Result.Status == DriverActionStatus.Failed, "Failed installation was promoted to success");
    await RejectAsync(() => fixture.Engine.InstallAsync(first), "Consumed plan reused");
    await RejectAsync(() => fixture.Engine.InstallAsync(other), "Second old plan remained valid");
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Old scan remained valid after an attempt");
    Check(fixture.Backend.Calls.Count(c => c == "Install") == 1, "More than one install reached backend");
});

await Test("cancel after download stops before export and install", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); using var stop = new CancellationTokenSource();
    fixture.Backend.OnDownload = stop.Cancel;
    try { await fixture.Engine.InstallAsync(plan, cancellationToken: stop.Token); } catch (OperationCanceledException) { }
    Check(fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Export") && !fixture.Backend.Calls.Contains("Install"), "Cancellation did not stop the next preparation step");
    Check(fixture.Backend.SessionDisposed && fixture.Backend.LeaseDisposed, "Cancelled preparation retained resources");
});

await Test("cancel during installation waits for the Windows operation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    using var entered = new ManualResetEventSlim(); using var finish = new ManualResetEventSlim(); using var stop = new CancellationTokenSource();
    fixture.Backend.OnInstall = () => { entered.Set(); if (!finish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture gate timed out"); };
    var running = fixture.Engine.InstallAsync(plan, cancellationToken: stop.Token);
    Check(entered.Wait(TimeSpan.FromSeconds(5)), "Install did not enter fake backend"); stop.Cancel();
    Check(!running.IsCompleted, "Cancellation abandoned an active installer"); finish.Set();
    var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
    Check(result.Result.Status == DriverActionStatus.Succeeded && fixture.Backend.LeaseDisposed, "Completed installation result was lost after cancellation");
});

await Test("pre-cancelled install launches no package work", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); using var stop = new CancellationTokenSource(); stop.Cancel();
    try { await fixture.Engine.InstallAsync(plan, cancellationToken: stop.Token); } catch (OperationCanceledException) { }
    Check(!fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Install"), "Pre-cancelled plan started work");
});

await Test("concurrent use of one plan cannot install twice", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    using var entered = new ManualResetEventSlim(); using var finish = new ManualResetEventSlim();
    fixture.Backend.OnInstall = () => { entered.Set(); if (!finish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture gate timed out"); };
    var first = fixture.Engine.InstallAsync(plan); Check(entered.Wait(TimeSpan.FromSeconds(5)), "First install never started");
    var second = fixture.Engine.InstallAsync(plan); finish.Set(); await first.WaitAsync(TimeSpan.FromSeconds(5));
    try { await second.WaitAsync(TimeSpan.FromSeconds(5)); } catch (InvalidOperationException) { }
    Check(fixture.Backend.Calls.Count(c => c == "Install") == 1, "Concurrent plan reuse installed twice");
});

await Test("installation preserves reboot requirement and observed device state", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.InstallResult = new(DriverActionStatus.Succeeded, 0, true, "Synthetic restart required");
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.RebootRequired, "Restart requirement was hidden");
    Check(result.Before.Version == "1.0.0.0" && result.After?.Version == "2.0.0.0", "Before/after evidence was not preserved");
});

await Test("unchanged driver after successful installer remains visible for review", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); fixture.Backend.ApplyInstallChange = false;
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.Status == DriverActionStatus.NeedsReview, "Unchanged driver was asserted installed");
    Check(result.After?.Version == result.Before.Version, "Observed unchanged device was lost");
});

await Test("rollback review requires authentic complete fresh inventory", async () =>
{
    var fixture = new DriverFixture(); var inventory = await fixture.Engine.InventoryAsync(); var id = inventory.Devices[0].InstanceId;
    Reject(() => fixture.Engine.CreateRollbackPlan(new(inventory.Devices, inventory.Notices, inventory.Complete, inventory.CapturedUtc), id), "Forged inventory accepted");
    Reject(() => new DriverFixture().Engine.CreateRollbackPlan(inventory, id), "Cross-engine inventory accepted");
    Reject(() => fixture.Engine.CreateRollbackPlan(inventory, "OTHER"), "Unknown rollback device accepted");
    fixture.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromTicks(1));
    Reject(() => fixture.Engine.CreateRollbackPlan(inventory, id), "Expired rollback inventory accepted");
    var partial = new DriverFixture(); partial.Backend.InventoryComplete = false; var partialInventory = await partial.Engine.InventoryAsync();
    Reject(() => partial.Engine.CreateRollbackPlan(partialInventory, id), "Partial rollback inventory accepted");
});

await Test("forged rollback plan cannot reach native rollback", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    await PreventRollback(fixture, new(plan.Id, plan.Device, plan.ExpiresUtc));
});

await Test("rollback uses the exact reviewed device and Windows retained slot", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    var result = await fixture.Engine.RollbackAsync(plan, (nint)12345);
    Check(result.Result.Status == DriverActionStatus.Succeeded && result.After?.Version == "0.5.0.0", "Successful rollback fixture not reported");
    Check(fixture.Backend.RolledBackDevice?.InstanceId == plan.Device.InstanceId && fixture.Backend.RollbackWindow == 12345, "Rollback targeted the wrong device or owner");
    Check(!fixture.Backend.Calls.Contains("Download") && !fixture.Backend.Calls.Contains("Install"), "Rollback attempted package installation");
    Check(fixture.Backend.ThreadOwnershipValid && fixture.Backend.LeaseDisposed, "Rollback lost maintenance ownership");
    await RejectAsync(() => fixture.Engine.RollbackAsync(plan), "Rollback plan was replayed");
});

await Test("changed driver invalidates rollback review", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    fixture.Backend.Devices = [fixture.Backend.Devices[0] with { Version = "9.0.0.0" }];
    await PreventRollback(fixture, plan);
});

await Test("rollback reports no retained backup without claiming recovery", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    fixture.Backend.RollbackResult = new(DriverActionStatus.NotAvailable, 259, false, "Windows has no retained driver for this device");
    var result = await fixture.Engine.RollbackAsync(plan);
    Check(result.Result.Status == DriverActionStatus.NotAvailable && result.After?.Version == result.Before.Version, "No-backup rollback was asserted successful");
});

await Test("rollback preserves restart requirement", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    fixture.Backend.RollbackResult = new(DriverActionStatus.Succeeded, 0, true, "Synthetic rollback needs restart");
    var result = await fixture.Engine.RollbackAsync(plan);
    Check(result.Result.RebootRequired, "Rollback reboot requirement was hidden");
});

await Test("current restart requirement blocks rollback", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    fixture.Backend.Readiness = fixture.Backend.Readiness with { RestartPending = true };
    await PreventRollback(fixture, plan);
});

await Test("cancelling an active rollback waits for completion", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    using var entered = new ManualResetEventSlim(); using var finish = new ManualResetEventSlim(); using var stop = new CancellationTokenSource();
    fixture.Backend.OnRollback = () => { entered.Set(); if (!finish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture gate timed out"); };
    var running = fixture.Engine.RollbackAsync(plan, cancellationToken: stop.Token);
    Check(entered.Wait(TimeSpan.FromSeconds(5)), "Rollback did not start"); stop.Cancel();
    Check(!running.IsCompleted, "Cancellation abandoned active rollback"); finish.Set();
    var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
    Check(result.Result.Status == DriverActionStatus.Succeeded, "Completed rollback result lost after stop request");
});

await Test("cancellation after export stops before installation and preserves the export", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); using var stop = new CancellationTokenSource();
    fixture.Backend.OnExport = stop.Cancel;
    var result = await fixture.Engine.InstallAsync(plan, cancellationToken: stop.Token);
    Check(result.Result.Status == DriverActionStatus.Cancelled && result.Backup is not null, "Cancelled preparation lost the retained backup");
    Check(!fixture.Backend.Calls.Contains("Install") && fixture.Backend.LeaseDisposed, "Cancelled export continued installation or leaked ownership");
});

await Test("private authorization survives public plan nested-array mutation", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    if (plan.Offer.Entries is DriverMatch[] entries) entries[0] = entries[0] with { HardwareId = "INJECTED" };
    if (plan.Device.HardwareIds is string[] ids) ids[0] = "INJECTED";
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.Status == DriverActionStatus.Succeeded, "Public plan mutation corrupted private reviewed evidence");
    Check(fixture.Backend.OpenedOffer?.Entries[0].HardwareId == FakeDriverBackend.DefaultOffer.Entries[0].HardwareId,
        "Mutated visible offer reached the Windows backend");
});

await Test("post-install inventory failure cannot become verified success", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.OnInstall = () => fixture.Backend.OnInventory = () => throw new IOException("Synthetic post-install inventory failure");
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.Status == DriverActionStatus.NeedsReview && result.After is null, "Unknown post-install state was asserted successful");
    Check(result.Backup is not null, "Backup evidence was lost after inventory failure");
});

await Test("partial post-install inventory and a problem device need review", async () =>
{
    foreach (var partial in new[] { true, false })
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.OnInstall = () =>
        {
            if (partial) fixture.Backend.InventoryComplete = false;
            else fixture.Backend.Devices = [fixture.Backend.Devices[0] with { IsStarted = false }];
        };
        var result = await fixture.Engine.InstallAsync(plan);
        Check(result.Result.Status == DriverActionStatus.NeedsReview, "Incomplete or unhealthy post-state was asserted successful");
    }
});

await Test("metadata-only post-install changes do not prove driver replacement", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan(); fixture.Backend.ApplyInstallChange = false;
    fixture.Backend.OnInstall = () => fixture.Backend.Devices = [fixture.Backend.Devices[0] with { HardwareIds = ["Different hardware metadata"], ServiceName = "OtherService" }];
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.Status == DriverActionStatus.NeedsReview, "Changed auxiliary metadata was asserted as a new installed driver");
});

await Test("changed post-install class or device identity requires review", async () =>
{
    foreach (var changeClass in new[] { true, false })
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.OnInstall = () => fixture.Backend.Devices = [changeClass
            ? fixture.Backend.Devices[0] with { ClassGuid = "{4D36E972-E325-11CE-BFC1-08002BE10318}", ClassName = "Net" }
            : fixture.Backend.Devices[0] with { InstanceId = "REPLACEMENT-DEVICE" }];
        var result = await fixture.Engine.InstallAsync(plan);
        Check(result.Result.Status == DriverActionStatus.NeedsReview, "A different device or setup class was asserted as the reviewed driver update");
    }
});

await Test("known problem-state device can roll back but unknown metadata cannot", async () =>
{
    var fixture = new DriverFixture(); fixture.Backend.Devices = [fixture.Backend.Devices[0] with { IsStarted = false }];
    var plan = await fixture.RollbackPlan();
    fixture.Backend.OnRollback = () => fixture.Backend.Devices = [fixture.Backend.Devices[0] with { IsStarted = true }];
    var result = await fixture.Engine.RollbackAsync(plan);
    Check(result.Result.Status == DriverActionStatus.Succeeded && result.After?.IsStarted == true, "Known problem-state device could not use reviewed rollback");
    var unknown = new DriverFixture(); unknown.Backend.Devices = [unknown.Backend.Devices[0] with { IsStarted = false, MetadataComplete = false }];
    var inventory = await unknown.Engine.InventoryAsync();
    Reject(() => unknown.Engine.CreateRollbackPlan(inventory, inventory.Devices[0].InstanceId), "Unknown problem-state device authorized rollback");
});

await Test("successful download with failure HRESULT or reboot cannot authorize installation", async () =>
{
    foreach (var reboot in new[] { false, true })
    {
        var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
        fixture.Backend.DownloadResult = new(DriverActionStatus.Succeeded, reboot ? 0 : -1, reboot, "Contradictory fixture download result");
        await PreventInstall(fixture, plan);
    }
});

await Test("rollback failing HRESULT cannot be promoted by its success status", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan();
    fixture.Backend.RollbackResult = new(DriverActionStatus.Succeeded, -1, false, "Contradictory fixture rollback result");
    var result = await fixture.Engine.RollbackAsync(plan);
    Check(result.Result.Status == DriverActionStatus.Failed && result.Result.HResult == -1, "Rollback failure HRESULT was ignored");
});

await Test("an installer exception reports attempted change and preserves backup", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.InstallPlan();
    fixture.Backend.InstallException = new InvalidOperationException("Synthetic result retrieval failure");
    var result = await fixture.Engine.InstallAsync(plan);
    Check(result.Result.Status == DriverActionStatus.NeedsReview && result.Backup is not null, "Uncertain attempted installation was reported as never started");
    Check(fixture.Backend.Calls.Count(c => c == "Install") == 1 && fixture.Backend.LeaseDisposed && fixture.Backend.SessionDisposed,
        "Failed installer did not release owned resources");
});

await Test("rollback requires verified current-package export", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan(); fixture.Backend.BackupValid = false;
    await PreventRollback(fixture, plan);
    Check(fixture.Backend.Calls.Contains("Export") && fixture.Backend.Calls.Contains("Verify"), "Rollback skipped recovery preparation");
});

await Test("cancel after rollback export stops before native rollback", async () =>
{
    var fixture = new DriverFixture(); var plan = await fixture.RollbackPlan(); using var stop = new CancellationTokenSource();
    fixture.Backend.OnExport = stop.Cancel;
    var result = await fixture.Engine.RollbackAsync(plan, cancellationToken: stop.Token);
    Check(result.Result.Status == DriverActionStatus.Cancelled && result.Backup is not null, "Cancelled rollback lost recovery export evidence");
    Check(!fixture.Backend.Calls.Contains("Rollback"), "Cancelled preparation called native rollback");
});

foreach (var operation in new[] { "install", "rollback" })
foreach (var change in new[] { "cancel", "expire", "clock rewind" })
{
    await Test($"{operation} rechecks {change} immediately before the native call", async () =>
    {
        var fixture = new DriverFixture();
        using var stop = new CancellationTokenSource();
        // Exercise a final backward jump that still lands after the review was created.
        if (change == "clock rewind") fixture.Backend.OnExport = () => fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        fixture.Backend.DuringFinalValidation = () =>
        {
            if (change == "cancel") stop.Cancel();
            else fixture.Clock.Advance(change == "expire" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(-1));
        };
        var result = operation == "install"
            ? (await fixture.Engine.InstallAsync(await fixture.InstallPlan(), cancellationToken: stop.Token)).Result
            : (await fixture.Engine.RollbackAsync(await fixture.RollbackPlan(), cancellationToken: stop.Token)).Result;
        Check(result.Status == (change == "cancel" ? DriverActionStatus.Cancelled : DriverActionStatus.Failed),
            "Final authorization rejection was reported as an attempted change.");
        Check(!fixture.Backend.Calls.Contains("Install") && !fixture.Backend.Calls.Contains("Rollback"),
            "A native change was entered after authorization lapsed.");
    });
}

await Test("Windows Update numeric outcomes require operation and package success", () =>
{
    var method = typeof(WindowsDriverUpdates).GetMethod("AssessCodes", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("WUA numeric assessment boundary missing");
    DriverActionResult Assess(int operation, int hr, int item, int itemHr, bool restart = false, bool install = true) =>
        (DriverActionResult)method.Invoke(null, [operation, hr, item, itemHr, restart, install])!;
    Check(Assess(2, 0, 2, 0).Status == DriverActionStatus.Succeeded, "Complete success was rejected");
    foreach (var tuple in new[] { (2, 0, 3, 0), (3, 0, 2, 0), (3, 0, 3, 0) })
        Check(Assess(tuple.Item1, tuple.Item2, tuple.Item3, tuple.Item4).Status == DriverActionStatus.Partial, "Partial success was promoted to complete success");
    foreach (var tuple in new[] { (4, 0, 2, 0), (2, 0, 4, 0), (2, -1, 2, 0), (2, 0, 2, -1) })
        Check(Assess(tuple.Item1, tuple.Item2, tuple.Item3, tuple.Item4).Status == DriverActionStatus.Failed, "Failing result code or HRESULT was ignored");
    Check(Assess(5, 0, 2, 0).Status == DriverActionStatus.Cancelled && Assess(2, 0, 5, 0).Status == DriverActionStatus.Cancelled, "Cancelled item/operation was trusted");
    Check(Assess(0, 0, 0, 0).Status == DriverActionStatus.NeedsReview && Assess(1, 0, 1, 0).Status == DriverActionStatus.NeedsReview &&
        Assess(99, 0, 2, 0).Status == DriverActionStatus.NeedsReview, "Unknown or unfinished operation was trusted");
    Check(Assess(2, 0, 2, 0, true).RebootRequired, "Installation restart flag was dropped");
    Check(Assess(4, unchecked((int)0x80240022), 4, unchecked((int)0x80070005), true).HResult == unchecked((int)0x80070005),
        "Specific package failure HRESULT was lost");
    return Task.CompletedTask;
});

await Test("generated backup tree is hashed and verifies without native export", () =>
{
    using var fixture = new BackupFixture(); var backup = fixture.Capture();
    Check(backup.InfName == "oem42.inf" && backup.OriginalInf?.Name == BackupFixture.OriginalName && backup.Files.Count == 3,
        "Backup manifest lost the published alias or the original vendor filename");
    Check(backup.Files.All(f => f.Length > 0 && f.Sha256.Length == 64), "Backup lacks hashes or file lengths");
    Check(DriverBackupStore.Verify(backup), "Untouched generated package did not verify");
    Check(File.Exists(Path.Combine(fixture.DirectoryPath, "OSCleaner-driver-backup.json")), "Recovery manifest was not written");
    return Task.CompletedTask;
});

foreach (var mismatch in new[] { "wrong basename", "substituted bytes", "duplicate basename" })
{
    await Test("capture refuses exported INF with " + mismatch, () =>
    {
        using var fixture = new BackupFixture();
        var original = Path.Combine(fixture.DirectoryPath, BackupFixture.OriginalName);
        if (mismatch == "wrong basename") File.Move(original, Path.Combine(fixture.DirectoryPath, "oem42.inf"));
        else if (mismatch == "substituted bytes") File.WriteAllText(original, "Wrong package bytes");
        else File.Copy(original, Path.Combine(fixture.DirectoryPath, "nested", BackupFixture.OriginalName));
        try { fixture.Capture(); }
        catch (IOException)
        {
            Check(!File.Exists(Path.Combine(fixture.DirectoryPath, "OSCleaner-driver-backup.json")), "A rejected package produced a manifest");
            return Task.CompletedTask;
        }
        throw new InvalidOperationException("The wrong recovery INF was accepted.");
    });
}

foreach (var change in new[] { "same-size data", "missing file", "extra file", "manifest" })
{
    await Test("backup verification rejects " + change, () =>
    {
        using var fixture = new BackupFixture(); var backup = fixture.Capture();
        var target = Path.Combine(fixture.DirectoryPath, "fixture.cat");
        switch (change)
        {
            case "same-size data": File.WriteAllBytes(target, new byte[new FileInfo(target).Length]); break;
            case "missing file": File.Delete(target); break;
            case "extra file": File.WriteAllText(Path.Combine(fixture.DirectoryPath, "unexpected.dll"), "extra"); break;
            default: File.WriteAllText(Path.Combine(fixture.DirectoryPath, "OSCleaner-driver-backup.json"), "not a valid manifest"); break;
        }
        Check(!DriverBackupStore.Verify(backup), "Altered backup was accepted: " + change);
        return Task.CompletedTask;
    });
}

await Test("backup metadata rejects traversal duplicate and substituted package records", () =>
{
    using var fixture = new BackupFixture(); var backup = fixture.Capture(); var file = backup.Files[0];
    foreach (var forged in new[]
    {
        backup with { InfName = "oem99.inf" },
        backup with { Files = [file with { RelativePath = @"..\outside.inf" }] },
        backup with { Files = [file with { RelativePath = Path.GetFullPath(Path.Combine(fixture.DirectoryPath, "oem42.inf")) }] },
        backup with { Files = [file, file] },
        backup with { Files = [file with { RelativePath = "fixture.inf:stream" }] },
        backup with { Files = [] }
    }) Check(!DriverBackupStore.Verify(forged), "Forged backup metadata was trusted");
    return Task.CompletedTask;
});

await Test("backup capture rejects a tree without an INF", () =>
{
    using var fixture = new BackupFixture(includeInf: false);
    try { fixture.Capture(); }
    catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException) { checks++; return Task.CompletedTask; }
    throw new InvalidOperationException("Non-driver export tree was accepted");
});

await Test("backup capture rejects hard-linked recovery files", () =>
{
    using var fixture = new BackupFixture();
    var alias = Path.Combine(fixture.DirectoryPath, "alias.cat");
    Check(FixtureFileLinks.CreateHardLink(alias, Path.Combine(fixture.DirectoryPath, "fixture.cat"), 0), "Could not create an owned hard-link fixture");
    try { fixture.Capture(); }
    catch (Exception error) when (error is IOException or InvalidOperationException) { checks++; return Task.CompletedTask; }
    throw new InvalidOperationException("Hard-linked recovery package was accepted");
});

await Test("backup capture refuses junctions and leaves the target untouched", () =>
{
    using var fixture = new BackupFixture(); using var target = new BackupFixture();
    var junction = Path.Combine(fixture.DirectoryPath, "linked-package");
    var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in new[] { "/d", "/c", "mklink", "/J", junction, target.DirectoryPath }) start.ArgumentList.Add(argument);
    using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not create the owned junction fixture");
    process.WaitForExit();
    Check(process.ExitCode == 0, "Owned fixture junction creation failed: " + process.StandardError.ReadToEnd());
    try
    {
        try { fixture.Capture(); }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            Check(File.Exists(Path.Combine(target.DirectoryPath, "fixture.cat")), "Junction target was changed");
            return Task.CompletedTask;
        }
        throw new InvalidOperationException("Linked recovery directory was followed");
    }
    finally
    {
        if (Path.GetDirectoryName(Path.GetFullPath(junction)) != Path.GetFullPath(fixture.DirectoryPath))
            throw new InvalidOperationException("Fixture junction cleanup escaped its directory");
        Directory.Delete(junction); // Remove this owned junction only; never recurse into its target.
    }
});

await Test("backup capture rejects files held open for writing", () =>
{
    using var fixture = new BackupFixture();
    using var writer = new FileStream(Path.Combine(fixture.DirectoryPath, BackupFixture.OriginalName), FileMode.Open, FileAccess.Write, FileShare.Read);
    try { fixture.Capture(); }
    catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
    { checks++; return Task.CompletedTask; }
    throw new InvalidOperationException("Recovery hash accepted a concurrently writable file");
});

await Test("backup capture never overwrites an existing recovery manifest", () =>
{
    using var fixture = new BackupFixture(); var path = Path.Combine(fixture.DirectoryPath, "OSCleaner-driver-backup.json");
    File.WriteAllText(path, "Existing fixture manifest");
    try { fixture.Capture(); }
    catch (Exception error) when (error is IOException or InvalidOperationException)
    {
        Check(File.ReadAllText(path) == "Existing fixture manifest", "Existing recovery manifest was overwritten");
        return Task.CompletedTask;
    }
    throw new InvalidOperationException("Existing manifest was accepted for replacement");
});

(string ServiceName, int? Start, bool? Boot, string? Notice) ServiceMetadata(Guid classGuid,
    Func<string> readName, Func<string, (int Start, bool Boot)> readStartup)
{
    var method = typeof(WindowsDriverDevices).GetMethod("ReadServiceMetadata", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException("Device service classification boundary missing");
    try { return ((string, int?, bool?, string?))method.Invoke(null, [classGuid, readName, readStartup])!; }
    catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
    { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
}

await Test("service-less system devices have one neutral diagnostic and no dependent service read", () =>
{
    var systemClass = Guid.Parse("4d36e97d-e325-11ce-bfc1-08002be10318");
    foreach (var readName in new Func<string>[] { () => "", () => " ", () => throw new System.ComponentModel.Win32Exception(13),
        () => throw new System.ComponentModel.Win32Exception(1168) })
    {
        var startupReads = 0;
        var metadata = ServiceMetadata(systemClass, readName, _ => { startupReads++; throw new IOException("Must not read an absent service"); });
        Check(startupReads == 0 && metadata.Start is null && metadata.Boot is null,
            "Missing service triggered a dependent startup read or gained known-safe startup metadata");
        Check(string.IsNullOrWhiteSpace(metadata.ServiceName) && metadata.Notice?.Contains("normal", StringComparison.OrdinalIgnoreCase) == true,
            "Known absent system-device service was presented as a corrupt setting");
        Check(!metadata.Notice!.Contains("could not be read", StringComparison.OrdinalIgnoreCase),
            "Known absence still produced a dependent read-failure diagnostic");
        var device = FakeDriverBackend.DefaultDevice with { ClassGuid = systemClass.ToString("B"), ClassName = "System",
            ServiceName = metadata.ServiceName, ServiceStart = metadata.Start, HasBootFlags = metadata.Boot, MetadataComplete = metadata.Notice is null };
        Check(DriverUpdatePolicy.GetBlockReason(device) is not null && DriverUpdatePolicy.GetRollbackBlockReason(device) is not null,
            "Service-less system device became eligible for installation or rollback");
    }
    return Task.CompletedTask;
});

await Test("absent peripheral service stays unclassified and ineligible", () =>
{
    var good = FakeDriverBackend.DefaultDevice;
    var startupReads = 0;
    var metadata = ServiceMetadata(Guid.Parse(good.ClassGuid), () => "", _ => { startupReads++; return (3, false); });
    Check(startupReads == 0 && metadata.Notice is not null && metadata.Start is null && metadata.Boot is null,
        "Absent peripheral service was considered complete or safe");
    Check(!metadata.Notice!.Contains("normal", StringComparison.OrdinalIgnoreCase),
        "Peripheral service absence was incorrectly diagnosed as a normal system-device property");
    var device = good with { ServiceName = metadata.ServiceName, ServiceStart = metadata.Start, HasBootFlags = metadata.Boot,
        MetadataComplete = metadata.Notice is null };
    Check(DriverUpdatePolicy.GetBlockReason(device) is not null && DriverUpdatePolicy.GetRollbackBlockReason(device) is not null,
        "Absent peripheral service authorized a driver operation");
    return Task.CompletedTask;
});

await Test("unreadable and malformed service properties remain distinct from known absence", () =>
{
    foreach (var error in new Exception[] { new System.ComponentModel.Win32Exception(5),
        new UnauthorizedAccessException("Synthetic denied service property"), new IOException("Synthetic malformed service property") })
    {
        var startupReads = 0;
        var metadata = ServiceMetadata(Guid.Parse("4d36e97d-e325-11ce-bfc1-08002be10318"), () => throw error,
            _ => { startupReads++; return (3, false); });
        Check(startupReads == 0 && metadata.Start is null && metadata.Boot is null,
            "Failed service-property read triggered a dependent startup lookup");
        Check(metadata.Notice?.Contains(error.Message, StringComparison.Ordinal) == true &&
            !metadata.Notice.Contains("normal", StringComparison.OrdinalIgnoreCase),
            "Service-property failure was misclassified as normal absence or lost its cause");
    }
    return Task.CompletedTask;
});

await Test("service startup failures preserve the known service without a second diagnostic", () =>
{
    var startupReads = 0;
    var metadata = ServiceMetadata(Guid.Parse(FakeDriverBackend.DefaultDevice.ClassGuid), () => "FixtureCam",
        service => { startupReads++; Check(service == "FixtureCam", "Startup lookup used the wrong service"); throw new IOException("Synthetic startup metadata unavailable"); });
    Check(startupReads == 1 && metadata.ServiceName == "FixtureCam" && metadata.Start is null && metadata.Boot is null,
        "Startup failure lost known service identity or produced safe defaults");
    Check(metadata.Notice?.Contains("Synthetic startup metadata unavailable", StringComparison.Ordinal) == true,
        "Startup failure omitted its precise cause");
    Check(metadata.Notice!.Split("Synthetic startup metadata unavailable", StringSplitOptions.None).Length == 2,
        "One startup failure was reported more than once");
    return Task.CompletedTask;
});

await Test("complete service metadata is retained without diagnostic noise", () =>
{
    var nameReads = 0; var startupReads = 0;
    var metadata = ServiceMetadata(Guid.Parse(FakeDriverBackend.DefaultDevice.ClassGuid), () => { nameReads++; return "FixtureCam"; },
        service => { startupReads++; Check(service == "FixtureCam", "Startup lookup used the wrong service"); return (3, false); });
    Check(nameReads == 1 && startupReads == 1 && metadata == ("FixtureCam", 3, false, null),
        "Valid service metadata changed, duplicated reads, or produced a warning");
    return Task.CompletedTask;
});

await Test("repeated device notices are grouped without losing distinct diagnostics", () =>
{
    var method = typeof(WindowsDriverDevices).GetMethod("ConsolidateNotices", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException("Device notice consolidation boundary missing");
    string[] Consolidate(params string[] notices) => (string[])method.Invoke(null, [notices])!;
    const string repeated = "PCI host bridge: No driver service is assigned; this can be normal for a system device.";
    const string unique = "Synthetic camera: Service startup metadata could not be read: access denied.";
    var result = Consolidate(repeated, unique, repeated, repeated);
    Check(result.Length == 2 && result[0].Contains(repeated, StringComparison.Ordinal) && result[0].Contains("(3 devices)", StringComparison.Ordinal) && result[1] == unique,
        "Grouping lost a notice, repetition count, or stable first-occurrence order");
    Check(Consolidate().Length == 0 && Consolidate(unique).SequenceEqual([unique]), "Grouping invented or changed a unique notice");
    Check(Consolidate(repeated, repeated.Replace("PCI host bridge", "Other bridge", StringComparison.Ordinal)).Length == 2,
        "Grouping merged different device descriptions");
    return Task.CompletedTask;
});

await Test("service-less records remain visible and preserve ambiguous-match protection", async () =>
{
    var fixture = new DriverFixture();
    fixture.Backend.Devices = [FakeDriverBackend.DefaultDevice, FakeDriverBackend.DefaultDevice with
    {
        InstanceId = "SECOND-SERVICELESS-DEVICE", Name = "Synthetic service-less device", ServiceName = "",
        ServiceStart = null, HasBootFlags = null, MetadataComplete = false
    }];
    var scan = await fixture.Engine.ScanAsync();
    Check(scan.Inventory.Devices.Count == 2 && scan.Inventory.Devices.Any(device => device.InstanceId == "SECOND-SERVICELESS-DEVICE"),
        "Incomplete service metadata caused a device to disappear from inventory");
    Check(!scan.Candidates.Single().CanInstall, "Dropping a service-less matching record allowed an ambiguous update");
    var offer = scan.Candidates.Single().Offer;
    Reject(() => fixture.Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision), "Ambiguous service-less inventory authorized installation");
    Check(!fixture.Backend.Calls.Any(call => call is "Download" or "Export" or "Install" or "Rollback"), "Read-only regression reached a driver mutation");
});

await Test("native device metadata decoders reject malformed Unicode and MULTI_SZ", () =>
{
    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var decodeString = typeof(WindowsDriverDevices).GetMethod("DecodeString", flags)!;
    var decodeList = typeof(WindowsDriverDevices).GetMethod("DecodeStringList", flags)!;
    byte[] Unicode(string text) => System.Text.Encoding.Unicode.GetBytes(text);
    bool Rejects(System.Reflection.MethodInfo method, params object[] args)
    {
        try { method.Invoke(null, args); return false; }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is IOException or System.Text.DecoderFallbackException) { return true; }
    }
    Check((string)decodeString.Invoke(null, [Unicode("oem42.inf\0"), true])! == "oem42.inf", "Valid INF metadata did not decode");
    Check(Rejects(decodeString, Unicode("unterminated"), true) && Rejects(decodeString, Unicode("\0"), true) &&
        Rejects(decodeString, new byte[] { 1, 0, 2 }, true) && Rejects(decodeString, Unicode("a\0b\0"), true), "Malformed Unicode property was normalized instead of rejected");
    Check(((string[])decodeList.Invoke(null, [Unicode("ID1\0ID2\0\0")])!).SequenceEqual(["ID1", "ID2"]), "Valid MULTI_SZ did not decode");
    Check(((string[])decodeList.Invoke(null, [Unicode("\0\0")])!).Length == 0, "Known empty MULTI_SZ was rejected");
    Check(Rejects(decodeList, Unicode("ID1\0\0TRAILING\0\0")) && Rejects(decodeList, Unicode("ID1\0")) &&
        Rejects(decodeList, Unicode(" \0\0")), "Malformed device ID list was accepted");
    return Task.CompletedTask;
});

await Test("production device inventory performs bounded read-only inspection", () =>
{
    var started = DateTime.UtcNow; var inventory = WindowsDriverDevices.Inventory();
    Check(inventory.Devices.Count <= 16384 && inventory.CapturedUtc >= started && inventory.CapturedUtc <= DateTime.UtcNow,
        "Inventory exceeded its bound or returned an invalid timestamp");
    Check(inventory.Notices is not null && (inventory.Complete || inventory.Notices.Count > 0), "Incomplete inventory omitted its notices");
    Check(inventory.Devices.All(d => d.HardwareIds is not null && d.CompatibleIds is not null), "Inventory returned incomplete collections");
    Console.WriteLine($"INFO Read-only inventory: {inventory.Devices.Count} devices, complete={inventory.Complete}; no update search or driver mutation.");
    return Task.CompletedTask;
});

Console.WriteLine($"Driver updates: {scenarios - failures}/{scenarios} scenarios passed; {checks} assertions. Fake commands, generated backup files and read-only inventory only; no live update scan, export, installation or rollback.");
return failures == 0 ? 0 : 1;
