using System.Reflection;
using System.Text;
using OSCleaner.Core;

var scenarios = 0; var checks = 0; var failures = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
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
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException) { checks++; return; }
    throw new InvalidOperationException(message);
}

await Test("fixed catalog contains only intended Windows commands", () =>
{
    var expected = new Dictionary<RepairOperation, (string File, string[] Args, bool Changes)>
    {
        [RepairOperation.CheckComponentStore] = ("DISM.exe", ["/Online", "/Cleanup-Image", "/CheckHealth", "/English", "/NoRestart"], false),
        [RepairOperation.ScanComponentStore] = ("DISM.exe", ["/Online", "/Cleanup-Image", "/ScanHealth", "/English", "/NoRestart"], false),
        [RepairOperation.VerifySystemFiles] = ("sfc.exe", ["/verifyonly"], false),
        [RepairOperation.RestoreComponentStore] = ("DISM.exe", ["/Online", "/Cleanup-Image", "/RestoreHealth", "/English", "/NoRestart"], true),
        [RepairOperation.RepairSystemFiles] = ("sfc.exe", ["/scannow"], true)
    };
    foreach (var pair in expected)
    {
        var command = RepairCatalog.Get(pair.Key);
        Check(command.Operation == pair.Key && command.FileName.Equals(pair.Value.File, StringComparison.OrdinalIgnoreCase), "Wrong fixed executable mapping");
        Check(command.Arguments.SequenceEqual(pair.Value.Args, StringComparer.OrdinalIgnoreCase), "Unexpected command arguments");
        Check(command.ChangesSystem == pair.Value.Changes, "Incorrect mutation classification");
        Check(!command.Arguments.Any(a => a.Contains('&') || a.Contains(';') || a.StartsWith("/Source", StringComparison.OrdinalIgnoreCase)), "Unexpected shell/source input surface");
        if (command.Arguments is IList<string> mutable)
        {
            try { mutable[0] = "/Injected"; throw new Exception("Shared catalog arguments were mutable"); }
            catch (NotSupportedException) { checks++; }
        }
    }
    Reject(() => RepairCatalog.Get((RepairOperation)999), "Unknown operation accepted");
    return Task.CompletedTask;
});

await Test("basic readiness never executes a Windows command", () =>
{
    var fixture = new RepairFixture(); fixture.Host.Readiness = fixture.Host.Readiness with { IsElevated = false };
    var readiness = fixture.Engine.Inspect();
    Check(!readiness.IsElevated && fixture.Host.Calls.Count == 0, "Readiness executed a diagnostic or elevated itself");
    return Task.CompletedTask;
});

await Test("nonadministrator diagnostics are refused", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.Readiness = fixture.Host.Readiness with { IsElevated = false };
    await RejectAsync(() => fixture.Diagnose(RepairOperation.ScanComponentStore), "Nonadmin diagnostic launched");
    Check(fixture.Host.Calls.Count == 0, "Nonadmin host executed a command");
});

await Test("diagnostics cannot run repair operations", async () =>
{
    var fixture = new RepairFixture();
    await RejectAsync(() => fixture.Diagnose(RepairOperation.RestoreComponentStore), "Diagnostic entry point allowed DISM repair");
    await RejectAsync(() => fixture.Diagnose(RepairOperation.RepairSystemFiles), "Diagnostic entry point allowed SFC repair");
    await RejectAsync(() => fixture.Diagnose((RepairOperation)999), "Unknown diagnostic operation accepted");
    Check(fixture.Host.Calls.Count == 0, "Rejected operation reached host");
});

await Test("paired diagnostics authorize only their corresponding repair", async () =>
{
    var fixture = new RepairFixture();
    var scan = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var restore = fixture.Engine.CreatePlan(scan, RepairOperation.RestoreComponentStore);
    Check(restore.Operation == RepairOperation.RestoreComponentStore && restore.Evidence.Tool.Operation == RepairOperation.ScanComponentStore, "DISM evidence pairing incorrect");
    Reject(() => fixture.Engine.CreatePlan(scan, RepairOperation.RepairSystemFiles), "Component scan authorized SFC repair");
    var verify = await fixture.Diagnose(RepairOperation.VerifySystemFiles);
    var sfc = fixture.Engine.CreatePlan(verify, RepairOperation.RepairSystemFiles);
    Check(sfc.Evidence.Tool.Operation == RepairOperation.VerifySystemFiles, "SFC evidence pairing incorrect");
    Reject(() => fixture.Engine.CreatePlan(verify, RepairOperation.RestoreComponentStore), "SFC verification authorized DISM repair");
});

await Test("quick CheckHealth cannot authorize RestoreHealth", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.CheckComponentStore);
    Check(report.Results[0].Assessment.Finding == RepairFinding.IssuesFound, "Fixture should report quick-check corruption");
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Quick flag check authorized repair without scan");
    Check(fixture.Host.Calls.SequenceEqual([RepairOperation.CheckComponentStore]), "Repair unexpectedly launched");
});

await Test("forged and crosssession reports cannot authorize repairs", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var forged = new SystemRepairReport(report.Readiness, report.Results, report.StartedUtc, report.CompletedUtc, report.StoppedEarly);
    Reject(() => fixture.Engine.CreatePlan(forged, RepairOperation.RestoreComponentStore), "Forged report accepted");
    var other = new RepairFixture();
    Reject(() => other.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Another engine accepted this report");
});

await Test("forged plans never reach the host", async () =>
{
    var fixture = new RepairFixture(); var plan = await fixture.RestorePlan();
    var forged = new SystemRepairPlan(plan.Id, plan.Operation, plan.Evidence, plan.CreatedUtc, plan.ExpiresUtc);
    await RejectAsync(() => fixture.Engine.RepairAsync(forged), "Forged plan accepted");
    Check(fixture.Host.Calls.Count == 1, "Forged repair reached host");
});

await Test("mutating visible report cannot manufacture repair evidence", async () =>
{
    var fixture = new RepairFixture();
    fixture.Host.OutputOverrides[RepairOperation.ScanComponentStore] = "No component store corruption detected.";
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var modified = report.Results[0] with
    {
        Assessment = new(RepairFinding.IssuesFound, "Invented issue"),
        Tool = report.Results[0].Tool with { Output = "The component store is repairable." }
    };
    if (report.Results is RepairDiagnosticResult[] array) array[0] = modified;
    else if (report.Results is IList<RepairDiagnosticResult> list && !list.IsReadOnly) list[0] = modified;
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Mutable display values overrode private healthy evidence");
    Check(fixture.Host.Calls.Count == 1, "Mutated report triggered a repair");
});

foreach (var output in new[] { "No component store corruption detected.", "The component store cannot be repaired." })
{
    await Test("healthy or unrepairable evidence blocks repair " + output, async () =>
    {
        var fixture = new RepairFixture(); fixture.Host.OutputOverrides[RepairOperation.ScanComponentStore] = output;
        var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
        Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Ineligible finding authorized repair");
    });
}

await Test("failed diagnostics cannot authorize repair", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.ExitOverrides[RepairOperation.ScanComponentStore] = 5;
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Failed command authorized repair");
});

await Test("completed unknown output allows an explicit review plan", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.OutputOverrides[RepairOperation.ScanComponentStore] = "Localized or unfamiliar terminal result.";
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    Check(report.Results[0].Assessment.Finding == RepairFinding.NeedsReview, "Unknown output was asserted healthy/corrupt");
    var plan = fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    Check(plan.Evidence.Assessment.Finding == RepairFinding.NeedsReview && fixture.Host.Calls.Count == 1, "Manual review plan autoexecuted or lost review requirement");
});

foreach (var state in new[] { "not elevated", "restart required", "restart unknown", "space unknown", "low space" })
{
    await Test("current readiness blocks repair when " + state, async () =>
    {
        var fixture = new RepairFixture(); var plan = await fixture.RestorePlan();
        fixture.Host.Readiness = state switch
        {
            "not elevated" => fixture.Host.Readiness with { IsElevated = false },
            "restart required" => fixture.Host.Readiness with { RestartPending = true },
            "restart unknown" => fixture.Host.Readiness with { RestartPending = null },
            "space unknown" => fixture.Host.Readiness with { SystemDriveFreeBytes = null },
            _ => fixture.Host.Readiness with { SystemDriveFreeBytes = 2L * 1024 * 1024 * 1024 - 1 }
        };
        await RejectAsync(() => fixture.Engine.RepairAsync(plan), "Unsafe current readiness accepted");
        Check(fixture.Host.Calls.Count == 1, "Blocked repair reached the Windows host");
    });
}

await Test("diagnostic evidence expires after thirty minutes", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    fixture.Clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromTicks(1));
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Expired diagnostic accepted");
});

await Test("created plan expires with its original evidence", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    fixture.Clock.Advance(TimeSpan.FromMinutes(29));
    var plan = fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    fixture.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(1));
    await RejectAsync(() => fixture.Engine.RepairAsync(plan), "Plan extended evidence validity past thirty minutes");
    Check(fixture.Host.Calls.Count == 1, "Expired plan reached host");
});

await Test("diagnostic cancellation waits for current step then stops queue", async () =>
{
    var fixture = new RepairFixture();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Host.OnExecute = async operation => { entered.TrySetResult(); await finish.Task; return fixture.Host.Result(operation); };
    using var stop = new CancellationTokenSource();
    var running = fixture.Engine.DiagnoseAsync([RepairOperation.ScanComponentStore, RepairOperation.VerifySystemFiles], cancellationToken: stop.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
    Check(!running.IsCompleted, "Cancelling abandoned an in-flight servicing command");
    finish.SetResult(); var report = await running.WaitAsync(TimeSpan.FromSeconds(5));
    Check(report.StoppedEarly && report.Results.Count == 1, "Cancelled queue did not preserve current completed result");
    Check(fixture.Host.Calls.SequenceEqual([RepairOperation.ScanComponentStore]), "Cancelled queue started another step");
});

await Test("pre-cancelled diagnosis launches nothing", async () =>
{
    var fixture = new RepairFixture(); using var stop = new CancellationTokenSource(); stop.Cancel();
    try { var report = await fixture.Engine.DiagnoseAsync([RepairOperation.ScanComponentStore], cancellationToken: stop.Token); Check(report.StoppedEarly, "Pre-cancelled diagnostic reported a full run"); }
    catch (OperationCanceledException) { checks++; }
    Check(fixture.Host.Calls.Count == 0, "Pre-cancelled diagnostic launched a command");
});

await Test("repair cancellation does not kill the active command", async () =>
{
    var fixture = new RepairFixture(); var plan = await fixture.RestorePlan();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Host.OnExecute = async operation => { entered.TrySetResult(); await finish.Task; return fixture.Host.Result(operation); };
    using var stop = new CancellationTokenSource();
    var running = fixture.Engine.RepairAsync(plan, cancellationToken: stop.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
    Check(!running.IsCompleted, "Cancellation abandoned an active repair");
    finish.SetResult(); var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
    Check(result.Assessment.Finding == RepairFinding.Repaired, "Finished repair result lost after stop request");
});

await Test("repair consumes plan and invalidates all old reports", async () =>
{
    var fixture = new RepairFixture();
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var restore = fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    var other = fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    var result = await fixture.Engine.RepairAsync(restore);
    Check(result.Assessment.Finding == RepairFinding.Repaired, "Synthetic repair did not finish");
    await RejectAsync(() => fixture.Engine.RepairAsync(restore), "Consumed plan accepted twice");
    await RejectAsync(() => fixture.Engine.RepairAsync(other), "Repair left another old plan authorized");
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Repair left old report authorized");
    Check(fixture.Host.Calls.Count == 2, "Stale plans reached host");
});

await Test("failed repair also requires fresh diagnostics", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var plan = fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore);
    fixture.Host.ExitOverrides[RepairOperation.RestoreComponentStore] = 5;
    var result = await fixture.Engine.RepairAsync(plan);
    Check(result.Assessment.Finding == RepairFinding.Failed, "Fixture failed repair classified incorrectly");
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Failure preserved old authorization");
    await RejectAsync(() => fixture.Engine.RepairAsync(plan), "Failed plan reused");
});

await Test("concurrent requests cannot launch two repairs", async () =>
{
    var fixture = new RepairFixture(); var plan = await fixture.RestorePlan();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Host.OnExecute = async operation => { entered.TrySetResult(); await finish.Task; return fixture.Host.Result(operation); };
    var first = fixture.Engine.RepairAsync(plan);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var second = fixture.Engine.RepairAsync(plan);
    finish.SetResult(); await first.WaitAsync(TimeSpan.FromSeconds(5));
    await RejectAsync(() => second.WaitAsync(TimeSpan.FromSeconds(5)), "Concurrent request reused plan");
    Check(fixture.Host.Calls.Count == 2, "Two repairs reached host");
});

await Test("new diagnostic run supersedes older reports and plans", async () =>
{
    var fixture = new RepairFixture(); var old = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    var plan = fixture.Engine.CreatePlan(old, RepairOperation.RestoreComponentStore);
    var current = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    Reject(() => fixture.Engine.CreatePlan(old, RepairOperation.RestoreComponentStore), "Older diagnostic evidence survived a fresh run");
    await RejectAsync(() => fixture.Engine.RepairAsync(plan), "Older plan survived a fresh run");
    Check(fixture.Engine.CreatePlan(current, RepairOperation.RestoreComponentStore).Operation == RepairOperation.RestoreComponentStore,
        "Current run did not authorize its corresponding review");
});

await Test("recent report cannot refresh an old paired scan", async () =>
{
    var fixture = new RepairFixture();
    fixture.Host.OnExecute = operation =>
    {
        if (operation == RepairOperation.VerifySystemFiles) fixture.Clock.Advance(TimeSpan.FromMinutes(31));
        return Task.FromResult(fixture.Host.Result(operation));
    };
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore, RepairOperation.VerifySystemFiles);
    Check(report.CompletedUtc == fixture.Clock.UtcNow, "Fixture report is not recent");
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Report completion extended an older scan's validity");
});

await Test("clock moving backwards invalidates diagnostic evidence", async () =>
{
    var fixture = new RepairFixture(); var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
    fixture.Clock.Advance(TimeSpan.FromSeconds(-1));
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), "Future-dated evidence accepted");
});

await Test("component store corruption must be resolved before system file repair", async () =>
{
    var fixture = new RepairFixture();
    var report = await fixture.Diagnose(RepairOperation.ScanComponentStore, RepairOperation.VerifySystemFiles);
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RepairSystemFiles), "SFC repair bypassed known component-store corruption");
    Check(fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore).Operation == RepairOperation.RestoreComponentStore,
        "Component-store repair was blocked by its own corruption evidence");
    fixture.Host.OutputOverrides[RepairOperation.ScanComponentStore] = "No component store corruption detected.";
    var fresh = await fixture.Diagnose(RepairOperation.ScanComponentStore, RepairOperation.VerifySystemFiles);
    Check(fixture.Engine.CreatePlan(fresh, RepairOperation.RepairSystemFiles).Operation == RepairOperation.RepairSystemFiles,
        "Fresh healthy component-store evidence did not permit SFC review");
});

await Test("unrepairable component store blocks all repairs in the report", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.OutputOverrides[RepairOperation.ScanComponentStore] = "The component store cannot be repaired.";
    var report = await fixture.Diagnose(RepairOperation.VerifySystemFiles, RepairOperation.ScanComponentStore);
    Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RepairSystemFiles), "Earlier SFC issues bypassed a later unrepairable store");
});

await Test("missing or truncated diagnostics cannot authorize manual review repairs", async () =>
{
    foreach (var kind in new[] { "blank", "truncated", "no exit", "start error" })
    {
        var fixture = new RepairFixture();
        fixture.Host.OnExecute = operation => Task.FromResult(kind switch
        {
            "blank" => fixture.Host.Result(operation, "  "),
            "truncated" => fixture.Host.Result(operation, truncated: true),
            "no exit" => fixture.Host.Result(operation, exitCode: null),
            _ => fixture.Host.Result(operation, startError: "Synthetic launch failure")
        });
        var report = await fixture.Diagnose(RepairOperation.ScanComponentStore);
        Reject(() => fixture.Engine.CreatePlan(report, RepairOperation.RestoreComponentStore), kind + " evidence accepted");
    }
});

await Test("pending restart blocks diagnostics before any launch", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.Readiness = fixture.Host.Readiness with { RestartPending = true };
    await RejectAsync(() => fixture.Diagnose(RepairOperation.ScanComponentStore), "Pending restart permitted a diagnostic");
    Check(fixture.Host.Calls.Count == 0, "Pending restart reached host");
});

await Test("minimum free space boundary permits a reviewed repair", async () =>
{
    var fixture = new RepairFixture(); fixture.Host.Readiness = fixture.Host.Readiness with { SystemDriveFreeBytes = 2L * 1024 * 1024 * 1024 };
    var result = await fixture.Engine.RepairAsync(await fixture.RestorePlan());
    Check(result.Assessment.Finding == RepairFinding.Repaired, "Exact policy minimum was rejected");
});

await Test("mismatched diagnostic result cannot create authentic evidence", async () =>
{
    var fixture = new RepairFixture();
    fixture.Host.OnExecute = operation => Task.FromResult(fixture.Host.Result(RepairOperation.RestoreComponentStore));
    await RejectAsync(() => fixture.Diagnose(RepairOperation.ScanComponentStore), "Wrong operation result was trusted");
});

await Test("terminal output corpus distinguishes evidence from command completion", () =>
{
    var fixture = new RepairFixture();
    var cases = new (RepairOperation Operation, string Output, RepairFinding Expected)[]
    {
        (RepairOperation.CheckComponentStore, "No component store corruption detected.", RepairFinding.Healthy),
        (RepairOperation.ScanComponentStore, "The component store is repairable.", RepairFinding.IssuesFound),
        (RepairOperation.ScanComponentStore, "The component store cannot be repaired.", RepairFinding.Unrepairable),
        (RepairOperation.RestoreComponentStore, "The restore operation completed successfully.", RepairFinding.Repaired),
        (RepairOperation.ScanComponentStore, "The restore operation completed successfully.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "The operation completed successfully.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "No component store corruption detected.\r\nThe component store is repairable.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "Example text: No component store corruption detected.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "No component store corruption detected. Additional unexpected text", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "Error: 0x800f081f\r\nThe source files could not be found.", RepairFinding.Failed),
        (RepairOperation.VerifySystemFiles, "Error: 0x800f081f\r\nThe source files could not be found.", RepairFinding.Failed),
        (RepairOperation.VerifySystemFiles, "Error: 0x800f081f\r\nWindows Resource Protection did not find any integrity violations.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "A restart is required to complete the operation.", RepairFinding.RestartRequired),
        (RepairOperation.ScanComponentStore, "La operación se completó correctamente.", RepairFinding.NeedsReview),
        (RepairOperation.ScanComponentStore, "\uFEFF No component store\r\n corruption detected. \r\n", RepairFinding.Healthy),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection did not find any integrity violations.", RepairFinding.Healthy),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection found integrity violations.", RepairFinding.IssuesFound),
        (RepairOperation.RepairSystemFiles, "Windows Resource Protection found corrupt files and successfully repaired them.", RepairFinding.Repaired),
        (RepairOperation.RepairSystemFiles, "Windows Resource Protection found corrupt files but was unable to fix some of them.", RepairFinding.IssuesFound),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection could not perform the requested operation.", RepairFinding.Failed),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection could not start the repair service.", RepairFinding.Failed),
        (RepairOperation.VerifySystemFiles, "There is a system repair pending which requires reboot to complete. Restart Windows and run sfc again.", RepairFinding.RestartRequired),
        (RepairOperation.RepairSystemFiles, "Windows Resource Protection found corrupt files and successfully repaired them.\r\nThe system file repair changes will take effect after the next reboot.", RepairFinding.RestartRequired),
        (RepairOperation.VerifySystemFiles, "The system file repair changes will take effect after the next reboot.", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection found corrupt files and successfully repaired them.", RepairFinding.NeedsReview),
        (RepairOperation.RepairSystemFiles, "Windows Resource Protection found integrity violations.", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection did not find any integrity violations.\r\nWindows Resource Protection found integrity violations.", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Verification 100% complete.", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Protección de recursos de Windows no encontró ninguna infracción de integridad.", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection did not find\r\nany integrity violations.", RepairFinding.Healthy),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection did not find any integrity violations.\0", RepairFinding.NeedsReview),
        (RepairOperation.VerifySystemFiles, "Windows Resource Protection did not find any integrity violations.\uFFFD", RepairFinding.NeedsReview)
    };
    foreach (var item in cases)
    {
        var result = RepairResultInterpreter.Assess(fixture.Host.Result(item.Operation, item.Output));
        Check(result.Finding == item.Expected, $"Unexpected {result.Finding} for {item.Operation}: {item.Output}");
    }
    var quick = RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.CheckComponentStore, "No component store corruption detected."));
    Check(quick.Summary.Contains("full", StringComparison.OrdinalIgnoreCase), "Quick-check summary omits its limited scope");
    return Task.CompletedTask;
});

await Test("exit and capture failures never become healthy from output text", () =>
{
    var fixture = new RepairFixture();
    const string healthy = "No component store corruption detected.";
    foreach (var code in new[] { 1, 5, 740, 1223, 1641, 3017, unchecked((int)0x800f081f) })
        Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, healthy, code)).Finding == RepairFinding.Failed,
            "Nonzero exit was promoted to success: " + code);
    Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, healthy, null)).Finding == RepairFinding.NeedsReview, "Missing exit was trusted");
    Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, healthy, truncated: true)).Finding == RepairFinding.NeedsReview, "Truncated output was trusted");
    Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, "")).Finding == RepairFinding.NeedsReview, "Empty output was trusted");
    Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, "", 3010, truncated: true)).Finding == RepairFinding.RestartRequired, "Explicit restart code lost due to missing text");
    Check(RepairResultInterpreter.Assess(fixture.Host.Result(RepairOperation.ScanComponentStore, healthy, 3010, startError: "Launch error")).Finding == RepairFinding.Failed, "Launch error was overridden by exit data");
    Check(RepairResultInterpreter.Assess(new((RepairOperation)999, fixture.Clock.UtcNow, fixture.Clock.UtcNow, 0, healthy)).Finding == RepairFinding.Failed, "Unknown operation interpreted as trusted");
    return Task.CompletedTask;
});

await Test("Windows output decoding preserves BOMs UTF16 UTF8 and OEM fixtures", () =>
{
    var method = typeof(WindowsSystemRepairHost).GetMethod("DecodeOutput", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new Exception("Decoding test boundary missing");
    string Decode(byte[] bytes, bool sfc = false) => (string)method.Invoke(null, [bytes, sfc, 437])!;
    const string sample = "Windows Resource Protection encontró archivos.\r\n";
    foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
        Check(Decode([.. encoding.GetPreamble(), .. encoding.GetBytes(sample)], true) == sample, "BOM decoding failed for " + encoding.WebName);
    Check(Decode(Encoding.Unicode.GetBytes(sample), true) == sample, "SFC UTF16LE without BOM failed");
    Check(Decode(Encoding.Unicode.GetBytes(sample)) == sample, "NUL pattern UTF16LE detection failed");
    Check(Decode(Encoding.BigEndianUnicode.GetBytes(sample)) == sample, "NUL pattern UTF16BE detection failed");
    Check(Decode(Encoding.UTF8.GetBytes(sample)) == sample, "UTF8 without BOM failed");
    Check(Decode(Encoding.ASCII.GetBytes("Simple ASCII output."), true) == "Simple ASCII output.", "SFC ASCII fallback failed");
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    Check(Decode(Encoding.GetEncoding(437).GetBytes("OEM café")) == "OEM café", "OEM fallback failed");
    Check(Decode([]) == "", "Empty stream decoding failed");
    return Task.CompletedTask;
});

await Test("capture keeps bounded output and drains the complete stream", async () =>
{
    var method = typeof(WindowsSystemRepairHost).GetMethod("CaptureStreamAsync", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new Exception("Capture test boundary missing");
    const int limit = 4 * 1024 * 1024;
    var bytes = new byte[limit + 32769];
    for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
    using var source = new MemoryStream(bytes);
    var task = (Task)method.Invoke(null, [source])!;
    await task.WaitAsync(TimeSpan.FromSeconds(5));
    var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
    var type = result.GetType();
    var captured = (byte[])type.GetProperty("Bytes")!.GetValue(result)!;
    Check(captured.Length == limit && captured.AsSpan().SequenceEqual(bytes.AsSpan(0, limit)), "Capture retained incorrect prefix or exceeded limit");
    Check((bool)type.GetProperty("Truncated")!.GetValue(result)!, "Overflow did not mark truncated output");
    Check(type.GetProperty("Error")!.GetValue(result) is null, "Ordinary bounded capture reported an error");
    Check(source.Position == source.Length, "Capture stopped draining after its retention limit");
});

await Test("capture failures preserve partial bytes and mark output incomplete", async () =>
{
    var method = typeof(WindowsSystemRepairHost).GetMethod("CaptureStreamAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
    using var source = new ThrowAfterReadStream(Encoding.ASCII.GetBytes("Retained prefix"));
    var task = (Task)method.Invoke(null, [source])!;
    await task.WaitAsync(TimeSpan.FromSeconds(5));
    var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
    var type = result.GetType();
    Check(Encoding.ASCII.GetString((byte[])type.GetProperty("Bytes")!.GetValue(result)!) == "Retained prefix", "Partial output was lost");
    Check((bool)type.GetProperty("Truncated")!.GetValue(result)! && type.GetProperty("Error")!.GetValue(result) is string error && error.Contains("Synthetic"), "Capture error was hidden");
});

await Test("progress callback failures cannot interrupt the Windows host", () =>
{
    var method = typeof(WindowsSystemRepairHost).GetMethod("ReportSafely", BindingFlags.NonPublic | BindingFlags.Static)!;
    var progress = new ThrowingProgress();
    method.Invoke(null, [progress, new RepairProgress(RepairOperation.ScanComponentStore, "Fixture")]);
    Check(progress.Calls == 1, "Progress was not attempted exactly once");
    return Task.CompletedTask;
});

await Test("production readiness inspection only reads system metadata", () =>
{
    var before = DateTime.UtcNow;
    var readiness = new WindowsSystemRepairHost().Inspect();
    Check(!string.IsNullOrWhiteSpace(readiness.WindowsVersion), "Windows version unavailable without a notice");
    Check(readiness.CheckedUtc >= before && readiness.CheckedUtc <= DateTime.UtcNow, "Readiness timestamp invalid");
    Check(readiness.SystemDriveFreeBytes is null or >= 0, "Readiness returned negative disk space");
    Check(readiness.Notices is not null && readiness.Notices.Count > 0, "Readiness omitted scope or unknown-state notices");
    return Task.CompletedTask;
});

await Test("review cancellation and expiry at readiness and final launch prevent repairs", async () =>
{
    foreach (var atLaunch in new[] { false, true })
    foreach (var expire in new[] { false, true })
    {
        var fixture = new RepairFixture();
        var plan = await fixture.RestorePlan();
        using var stop = new CancellationTokenSource();
        Action invalidate = () => { if (expire) fixture.Clock.Advance(TimeSpan.FromMinutes(31)); else stop.Cancel(); };
        if (atLaunch) fixture.Host.BeforeLaunch = invalidate; else fixture.Host.BeforeInspect = invalidate;
        await RejectAsync(() => fixture.Engine.RepairAsync(plan, cancellationToken: stop.Token), "Repair launched after authorization ended");
        Check(!fixture.Host.Calls.Contains(RepairOperation.RestoreComponentStore), "Native repair boundary crossed");
    }
});

Console.WriteLine($"System repair: {scenarios - failures}/{scenarios} scenarios passed; {checks} assertions. Fake commands and read-only readiness only; no DISM/SFC commands launched.");
return failures == 0 ? 0 : 1;
