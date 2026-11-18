using System.Diagnostics;
using OSCleaner.Core;

if (!WindowsProcessPauseLease.IsSupported)
{
    Console.WriteLine("SKIP native pause tests: " + WindowsProcessPauseLease.UnavailableReason);
    // The runner treats exit code 2 as a legitimate platform skip, not a pass.
    return 2;
}

var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
var fixtureExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
    "OSCleaner.ProcessFixture", "bin", configuration, "net10.0", "PauseTestWorker.exe"));
var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var fixtureFolder = Path.Combine(repoRoot, "artifacts", "pause-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixtureFolder);
var children = new List<Process>();
var checks = 0;
try
{
    foreach (var name in new[] { "ForgeSweeper", "forgesweeper.Helper", "OSCleaner", "oscleaner.Helper", "explorer" })
        Assert(ProcessControlPolicy.IsProtectedProcessName(name), "protected current, legacy and OS name: " + name);
    Assert(!ProcessControlPolicy.IsProtectedProcessName("PauseTestWorker"), "ordinary fixture name remains eligible for remaining policy checks");
    var heartbeat = Path.Combine(fixtureFolder, "heartbeat.bin");
    var target = Spawn("heartbeat", heartbeat);
    Until(() => File.Exists(heartbeat) && new FileInfo(heartbeat).Length == 8, "fixture starts");
    var ticks = target.StartTime.ToUniversalTime().Ticks;
    var eligibility = ProcessControlPolicy.Inspect(target.Id, ticks);
    if (OperatingSystem.IsWindows())
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            Assert(!eligibility.CanPause && eligibility.BlockReason == "Administrator-elevated applications are protected.", "elevated fixture remains protected");
            using var elevatedController = new ProcessPauseController();
            MustReject(() => elevatedController.Pause(target.Id, ticks, TimeSpan.FromMinutes(1)), "controller refuses elevated fixture");
            Console.WriteLine("SKIP non-elevated native pause scenarios: this runner is elevated. Elevated rejection checks passed; run the complete harness as a standard user.");
            return 2;
        }
    }
    Assert(eligibility.CanPause, "ordinary same-user fixture eligible: " + eligibility.BlockReason);
    Assert(eligibility.StartTimeUtcTicks == ticks, "policy preserves exact process creation identity");
    Assert(!ProcessControlPolicy.Inspect(target.Id, ticks + 1).CanPause, "policy rejects stale creation identity");
    Assert(!ProcessControlPolicy.Inspect(Environment.ProcessId).CanPause, "policy blocks controller process");
    Assert(!ProcessControlPolicy.Inspect(4).CanPause, "policy blocks System PID");
    Assert(!ProcessControlPolicy.Inspect(-1).CanPause, "policy blocks invalid PID");
    Assert(!ProcessControlPolicy.Inspect(int.MaxValue).CanPause, "policy blocks missing process");

    MustReject(() => WindowsProcessPauseLease.Acquire(target.Id, ticks + 1, fixtureExe).Dispose(), "native layer rejects stale process creation time");
    MustReject(() => WindowsProcessPauseLease.Acquire(target.Id, ticks, fixtureExe + ".wrong").Dispose(), "native layer rejects stale executable identity");
    MustReject(() => WindowsProcessPauseLease.Acquire(Environment.ProcessId, ticks, fixtureExe).Dispose(), "native layer rejects self");
    var before = ReadHeartbeat(heartbeat);
    Until(() => ReadHeartbeat(heartbeat) > before, "rejected requests leave fixture running");

    using (var lease = WindowsProcessPauseLease.Acquire(target.Id, ticks, fixtureExe))
    {
        Assert(!lease.HasExited, "live target identified through held handle");
        before = ReadHeartbeat(heartbeat); Thread.Sleep(250);
        Assert(ReadHeartbeat(heartbeat) == before, "native pause stops heartbeat");
        lease.Resume(); lease.Resume(); lease.Dispose();
        Until(() => ReadHeartbeat(heartbeat) > before, "resume is repeatable and restores execution");
    }

    using (var first = WindowsProcessPauseLease.Acquire(target.Id, ticks, fixtureExe))
    using (var second = WindowsProcessPauseLease.Acquire(target.Id, ticks, fixtureExe))
    {
        before = ReadHeartbeat(heartbeat); first.Dispose(); Thread.Sleep(250);
        Assert(ReadHeartbeat(heartbeat) == before, "one owner cannot undo another owner's freeze");
        second.Dispose();
        Until(() => ReadHeartbeat(heartbeat) > before, "final owner releases final freeze");
    }

    var ready = Path.Combine(fixtureFolder, "holder.ready");
    using (var holder = Spawn("hold", target.Id.ToString(), ticks.ToString(), fixtureExe, ready))
    {
        Until(() => File.Exists(ready) || holder.HasExited, "crash-test holder responds");
        Assert(File.Exists(ready) && !holder.HasExited, "crash-test holder owns active pause");
        before = ReadHeartbeat(heartbeat); Thread.Sleep(250);
        Assert(ReadHeartbeat(heartbeat) == before, "out-of-process holder actually freezes fixture");
        holder.Kill(); holder.WaitForExit(5000);
        Until(() => ReadHeartbeat(heartbeat) > before, "Windows resumes fixture after forced holder termination");
        Assert(!target.HasExited, "target survives holder termination");
    }

    using (var controller = new ProcessPauseController())
    {
        MustReject(() => controller.Pause(target.Id, ticks + 1, TimeSpan.FromSeconds(5)), "controller rejects stale identity");
        MustReject(() => controller.Pause(Environment.ProcessId, Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, TimeSpan.FromSeconds(5)), "controller rejects self");
        MustReject(() => controller.Pause(target.Id, ticks, TimeSpan.FromHours(2)), "controller rejects unbounded duration");
        var initial = controller.Pause(target.Id, ticks, TimeSpan.FromSeconds(10));
        var repeated = controller.Pause(target.Id, ticks, TimeSpan.FromSeconds(20));
        Assert(initial == repeated && controller.GetPausedProcesses().Count == 1, "repeated pause does not stack or extend deadline");
        before = ReadHeartbeat(heartbeat); Thread.Sleep(250);
        Assert(ReadHeartbeat(heartbeat) == before, "controller pause is active");
        Assert(!controller.Resume(target.Id, ticks + 1), "wrong resume identity is rejected");
        Thread.Sleep(150); Assert(ReadHeartbeat(heartbeat) == before, "wrong resume does not alter pause");
        Assert(controller.Resume(target.Id, ticks), "exact resume succeeds");
        Until(() => ReadHeartbeat(heartbeat) > before, "one controller resume fully releases duplicate request");
        Assert(!controller.Resume(target.Id, ticks), "repeated resume is harmless");

        controller.Pause(target.Id, ticks, TimeSpan.FromSeconds(1));
        before = ReadHeartbeat(heartbeat);
        // No UI pump and no controller polling: its dedicated expiry thread must act.
        Until(() => ReadHeartbeat(heartbeat) > before, "pause expires without UI polling");
        Assert(controller.GetPausedProcesses().Count == 0, "expired pause removed from inventory");
        controller.Pause(target.Id, ticks, TimeSpan.FromSeconds(10));
        before = ReadHeartbeat(heartbeat); controller.Dispose();
        Until(() => ReadHeartbeat(heartbeat) > before, "controller disposal resumes held pause");
    }

    var secondBeat = Path.Combine(fixtureFolder, "second-heartbeat.bin");
    var secondTarget = Spawn("heartbeat", secondBeat);
    Until(() => File.Exists(secondBeat) && new FileInfo(secondBeat).Length == 8, "second fixture starts");
    using (var controller = new ProcessPauseController())
    {
        controller.Pause(target.Id, ticks, TimeSpan.FromSeconds(10));
        controller.Pause(secondTarget.Id, secondTarget.StartTime.ToUniversalTime().Ticks, TimeSpan.FromSeconds(10));
        before = ReadHeartbeat(heartbeat); var secondBefore = ReadHeartbeat(secondBeat);
        Assert(controller.ResumeAll() == 2, "resume-all releases both owned pauses");
        Until(() => ReadHeartbeat(heartbeat) > before && ReadHeartbeat(secondBeat) > secondBefore, "both targets run after resume-all");
        Assert(controller.ResumeAll() == 0, "repeated resume-all is harmless");
    }

    using (var exitLease = WindowsProcessPauseLease.Acquire(secondTarget.Id, secondTarget.StartTime.ToUniversalTime().Ticks, fixtureExe))
    {
        secondTarget.Kill(); secondTarget.WaitForExit(5000);
        Assert(exitLease.HasExited, "held handle detects target exit while paused");
        Assert(!ProcessControlPolicy.Inspect(secondTarget.Id).CanPause, "policy blocks exited fixture");
        exitLease.Resume();
        Assert(target.HasExited == false, "resuming exited target does not affect other processes");
    }
    Console.WriteLine($"PASS: {checks} process-pause checks; all process mutations confined to owned fixture children. OS {Environment.OSVersion.Version}.");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine("FAIL process-pause tests: " + exception);
    return 1;
}
finally
{
    foreach (var child in children)
    {
        try { if (!child.HasExited) child.Kill(); child.WaitForExit(5000); } catch (InvalidOperationException) { }
        child.Dispose();
    }
}

Process Spawn(params string[] arguments)
{
    var info = new ProcessStartInfo(fixtureExe) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start owned fixture.");
    children.Add(child);
    return child;
}
long ReadHeartbeat(string path)
{
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    var data = new byte[8]; file.ReadExactly(data); return BitConverter.ToInt64(data);
}
void Until(Func<bool> condition, string name)
{
    var deadline = Stopwatch.StartNew();
    while (!condition()) { if (deadline.Elapsed > TimeSpan.FromSeconds(5)) throw new Exception(name); Thread.Sleep(20); }
    Assert(true, name);
}
void Assert(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    checks++; Console.WriteLine("PASS " + name);
}
void MustReject(Action action, string name)
{
    try { action(); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Assert(true, name); return; }
    throw new Exception(name);
}
