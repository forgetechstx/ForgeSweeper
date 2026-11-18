using System.Diagnostics;
using OSCleaner.Core;

// Test fixture only. Never shipped in the portable application.
try
{
    if (args.Length == 2 && args[0] is "heartbeat" or "ui-heartbeat")
    {
        // A bounded, visible-in-the-monitor fixture for manual UI verification.
        // It stays console-less when launched with CreateNoWindow by the test driver.
        var uiFixture = args[0] == "ui-heartbeat";
        var workingSet = uiFixture ? new byte[192 * 1024 * 1024] : [];
        for (var offset = 0; offset < workingSet.Length; offset += 4096) workingSet[offset] = 1;
        using var output = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        var timer = Stopwatch.StartNew(); long count = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(uiFixture ? 600 : 60))
        {
            output.Position = 0;
            output.Write(BitConverter.GetBytes(++count));
            output.Flush(true);
            Thread.Sleep(20);
        }
        GC.KeepAlive(workingSet);
        return 0;
    }
    if (args.Length == 5 && args[0] == "hold")
    {
        using var lease = WindowsProcessPauseLease.Acquire(int.Parse(args[1]), long.Parse(args[2]), args[3]);
        File.WriteAllText(args[4], "paused");
        Thread.Sleep(TimeSpan.FromSeconds(30));
        return 0;
    }
    Console.Error.WriteLine("This executable is a disposable process fixture for automated tests.");
    return 2;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}
