using System.Diagnostics;
using OSCleaner.Core;

var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var fixtureParent = Path.Combine(workspace, "artifacts", "systemtools-tests");
var fixture = Path.Combine(fixtureParent, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
var assertions = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    assertions++;
}

try
{
    var data = Path.Combine(fixture, "data");
    Directory.CreateDirectory(data);
    Directory.CreateDirectory(Path.Combine(data, "nested"));
    File.WriteAllText(Path.Combine(data, "a.txt"), "same content");
    File.WriteAllText(Path.Combine(data, "nested", "b.txt"), "same content");
    File.WriteAllText(Path.Combine(data, "c.txt"), "other value!");
    File.WriteAllText(Path.Combine(data, "empty-a.txt"), "");
    File.WriteAllText(Path.Combine(data, "empty-b.txt"), "");
    var large = new byte[4096];
    File.WriteAllBytes(Path.Combine(data, "largest.bin"), large);

    var analysis = SystemTools.AnalyzeFolder(data, CancellationToken.None);
    Check(analysis.FileCount == 6, "Folder analysis counts all files.");
    Check(analysis.TotalBytes == 4096 + 36, "Folder analysis reports total logical bytes.");
    Check(analysis.Files.First().SizeBytes == 4096, "Files are ordered largest first.");
    Check(!analysis.Truncated, "Small analysis is complete.");

    var duplicates = SystemTools.FindDuplicates(data, CancellationToken.None);
    Check(duplicates.Groups.Count == 1, "Only matching contents form duplicates.");
    Check(duplicates.Groups.Single().Paths.Count == 2, "Duplicate group contains both matching files.");
    Check(duplicates.Groups.Single().SizeBytes == 12, "Duplicate size is per file.");
    Check(duplicates.ScannedFiles == 6, "Duplicate scan reports all enumerated files.");
    Check(duplicates.Groups.All(g => g.SizeBytes > 0), "Empty files are not duplicate candidates.");

    using (var locked = new FileStream(Path.Combine(data, "a.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var lockedResult = SystemTools.FindDuplicates(data, CancellationToken.None);
        Check(lockedResult.Groups.Count == 0, "Locked files are excluded from duplicate groups.");
        Check(lockedResult.SkippedCount >= 1, "Locked files are reported as skipped.");
    }

    var many = Path.Combine(fixture, "many");
    Directory.CreateDirectory(many);
    for (var i = 0; i < 210; i++) File.WriteAllBytes(Path.Combine(many, i + ".bin"), new byte[i]);
    var limited = SystemTools.AnalyzeFolder(many, CancellationToken.None);
    Check(limited.Files.Count == 200 && limited.FileCount == 210, "Top-files output is bounded without losing counts.");
    Check(limited.Files.Last().SizeBytes == 10, "Top-files output retains the largest 200.");

    var cancelled = new CancellationToken(true);
    try { SystemTools.AnalyzeFolder(data, cancelled); throw new Exception("Cancellation not observed."); }
    catch (OperationCanceledException) { assertions++; }
    try { SystemTools.FindDuplicates(data, cancelled); throw new Exception("Cancellation not observed."); }
    catch (OperationCanceledException) { assertions++; }

    // Symbolic links may require Developer Mode or elevated privileges. If available, ensure no following.
    var outside = Path.Combine(fixture, "outside");
    Directory.CreateDirectory(outside);
    File.WriteAllBytes(Path.Combine(outside, "outside.bin"), new byte[10000]);
    var link = Path.Combine(data, "linked");
    var linkCreated = false;
    try { Directory.CreateSymbolicLink(link, outside); linkCreated = true; }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
        if (OperatingSystem.IsWindows())
        {
            // Creating junctions requires no Developer Mode on Windows. Both targets belong to this fixture.
            var start = new ProcessStartInfo("cmd.exe") { RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(outside);
            using var process = Process.Start(start)!;
            process.WaitForExit();
            linkCreated = process.ExitCode == 0;
        }
        if (!linkCreated) Console.WriteLine("NOTE: Link tests unavailable on this host: " + ex.Message);
    }
    if (linkCreated)
    {
        var links = SystemTools.AnalyzeFolder(data, CancellationToken.None);
        Check(links.FileCount == 6 && links.SkippedCount >= 1, "Directory links are not followed.");
        try { SystemTools.AnalyzeFolder(link, CancellationToken.None); throw new Exception("Link root was accepted."); }
        catch (IOException) { assertions++; }
        Directory.CreateDirectory(Path.Combine(outside, "child"));
        try { SystemTools.AnalyzeFolder(Path.Combine(link, "child"), CancellationToken.None); throw new Exception("Link ancestor was accepted."); }
        catch (IOException) { assertions++; }
        var linkDuplicates = SystemTools.FindDuplicates(data, CancellationToken.None);
        Check(linkDuplicates.ScannedFiles == 6 && linkDuplicates.SkippedCount >= 1,
            "Duplicate scans do not follow linked directories.");
        Directory.Delete(link);
    }
    Check(File.Exists(Path.Combine(data, "a.txt")) && File.Exists(Path.Combine(data, "nested", "b.txt")),
        "Every tool leaves files untouched.");
    Console.WriteLine($"PASS: {assertions} system-tools assertions.");
}
finally
{
    var resolved = Path.GetFullPath(fixture);
    var expectedParent = Path.GetFullPath(fixtureParent) + Path.DirectorySeparatorChar;
    if (!resolved.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Fixture cleanup escaped its parent.");
    Directory.Delete(resolved, recursive: true);
}
