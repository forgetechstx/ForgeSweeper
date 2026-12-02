using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OSCleaner.Core;

var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/cleanup-tests"));
Directory.CreateDirectory(workspace);
var suite = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(suite);
var passed = 0;
var failed = 0;
var engine = new CleanupEngine();

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

void Test(string name, Action<string> body)
{
    var fixture = Path.Combine(suite, name.Replace(' ', '-'));
    Directory.CreateDirectory(fixture);
    try { body(fixture); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
}

string FileAt(string folder, string name, string data = "sample")
{
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, name);
    File.WriteAllText(path, data);
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-7));
    File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-7));
    return path;
}

ScanOptions Options(string root, string[]? exclusions = null, int limit = 250000) =>
    new([new("fixture", "Test files", "", "Test", [root])], exclusions ?? [], MaximumFiles: limit);

Test("only old files scanned", fixture =>
{
    var old = FileAt(fixture, "old.tmp");
    var recent = FileAt(fixture, "recent.tmp");
    File.SetLastWriteTimeUtc(recent, DateTime.UtcNow);
    var scan = engine.Scan(Options(fixture));
    Assert(scan.Files.Count == 1 && scan.Files[0].FullPath == old, "Age filtering failed.");
});

Test("delete only selected snapshot files", fixture =>
{
    var chosen = FileAt(fixture, "chosen.tmp");
    var kept = FileAt(fixture, "kept.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var unscanned = FileAt(fixture, "unscanned.tmp");
    var result = engine.Clean(scan, [chosen, unscanned], options);
    Assert(result.DeletedCount == 1 && !File.Exists(chosen), "Chosen file was not deleted.");
    Assert(File.Exists(kept) && File.Exists(unscanned), "An unselected or unscanned file was deleted.");
    Assert(Directory.Exists(fixture), "The cleanup root was removed.");
});

Test("new extraction with old modification is preserved", fixture =>
{
    var file = FileAt(fixture, "installer-payload.tmp");
    File.SetCreationTimeUtc(file, DateTime.UtcNow);
    Assert(engine.Scan(Options(fixture)).Files.Count == 0, "Newly extracted file was treated as old.");
});

Test("forged scan cannot authorize deletion", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var options = Options(fixture);
    var authentic = engine.Scan(options);
    var forged = new ScanResult(authentic.Files, authentic.Notices, authentic.StartedUtc, authentic.CompletedUtc);
    var result = engine.Clean(forged, [file], options);
    Assert(result.DeletedCount == 0 && File.Exists(file), "A forged scan authorized deletion.");
});

Test("mutating displayed snapshot cannot add candidates", fixture =>
{
    var original = FileAt(fixture, "original.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var injected = FileAt(fixture, "injected.tmp");
    var info = new FileInfo(injected);
    ((FileCandidate[])scan.Files)[0] = new("fixture", "Test files", injected, fixture, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    var result = engine.Clean(scan, [injected], options);
    Assert(result.DeletedCount == 0 && File.Exists(injected) && File.Exists(original), "Mutable displayed scan changed authorization.");
});

Test("held-handle identity is captured and original remains deletable", fixture =>
{
    var file = FileAt(fixture, "original.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var candidate = scan.Files.Single();
    Assert(candidate.Identity is not null && (candidate.Identity.FileIdLow != 0 || candidate.Identity.FileIdHigh != 0),
        "Scan did not capture a usable 128-bit file identity.");
    Assert(candidate.SizeBytes == new FileInfo(file).Length && candidate.LastWriteUtc == File.GetLastWriteTimeUtc(file) &&
        candidate.CreationUtc == File.GetCreationTimeUtc(file), "Held-handle scan metadata differs from the original file.");
    var repeated = new CleanupEngine().Scan(options).Files.Single();
    Assert(repeated.Identity == candidate.Identity, "Unchanged file identity was not stable across scans.");
    Assert(engine.Clean(scan, [file], options).DeletedCount == 1 && !File.Exists(file), "Verified original was not deleted.");
});

Test("replacement with matching size and timestamps is preserved", fixture =>
{
    var file = FileAt(fixture, "reviewed.tmp", "reviewed");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var candidate = scan.Files.Single();
    var retained = Path.Combine(fixture, "retained.tmp");
    Assert(PathSafety.IsWithin(file, fixture) && PathSafety.IsWithin(retained, fixture), "Move escaped generated fixture.");
    File.Move(file, retained);
    File.WriteAllText(file, "new-data");
    File.SetCreationTimeUtc(file, candidate.CreationUtc);
    File.SetLastWriteTimeUtc(file, candidate.LastWriteUtc);
    var replacement = new CleanupEngine().Scan(options).Files.Single(f => f.FullPath == file);
    Assert(replacement.Identity != candidate.Identity && replacement.SizeBytes == candidate.SizeBytes &&
        replacement.CreationUtc == candidate.CreationUtc && replacement.LastWriteUtc == candidate.LastWriteUtc,
        "Fixture did not preserve metadata while changing file identity.");
    var result = engine.Clean(scan, [file], options);
    Assert(result.DeletedCount == 0 && result.SkippedCount == 1 && File.ReadAllText(file) == "new-data" &&
        File.ReadAllText(retained) == "reviewed", "An unreviewed replacement file was deleted.");
});

Test("public identity mutation cannot authorize a replacement", fixture =>
{
    var file = FileAt(fixture, "reviewed.tmp", "reviewed");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var candidate = scan.Files.Single();
    var retained = Path.Combine(fixture, "retained.tmp");
    Assert(PathSafety.IsWithin(file, fixture) && PathSafety.IsWithin(retained, fixture), "Move escaped generated fixture.");
    File.Move(file, retained);
    File.WriteAllText(file, "new-data");
    File.SetCreationTimeUtc(file, candidate.CreationUtc);
    File.SetLastWriteTimeUtc(file, candidate.LastWriteUtc);
    var replacement = new CleanupEngine().Scan(options).Files.Single(f => f.FullPath == file);
    ((FileCandidate[])scan.Files)[0] = candidate with { Identity = replacement.Identity };
    var result = engine.Clean(scan, [file], options);
    Assert(result.DeletedCount == 0 && File.Exists(file), "Displayed identity replaced the private scan authorization.");
    var forged = new ScanResult([replacement], [], scan.StartedUtc, scan.CompletedUtc);
    Assert(engine.Clean(forged, [file], options).DeletedCount == 0 && File.Exists(file),
        "A real identity supplied through a forged scan authorized deletion.");
});

Test("identical content replacement still requires a new scan", fixture =>
{
    var file = FileAt(fixture, "reviewed.tmp", "identical");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var candidate = scan.Files.Single();
    var retained = Path.Combine(fixture, "retained.tmp");
    Assert(PathSafety.IsWithin(file, fixture) && PathSafety.IsWithin(retained, fixture), "Move escaped generated fixture.");
    File.Move(file, retained);
    File.WriteAllText(file, "identical");
    File.SetCreationTimeUtc(file, candidate.CreationUtc);
    File.SetLastWriteTimeUtc(file, candidate.LastWriteUtc);
    var result = engine.Clean(scan, [file], options);
    Assert(result.DeletedCount == 0 && result.SkippedCount == 1 && File.Exists(file) && File.Exists(retained),
        "An identical-content replacement reused the original file authorization.");
    var fresh = engine.Scan(options);
    Assert(engine.Clean(fresh, [file], options).DeletedCount == 1 && !File.Exists(file) && File.Exists(retained),
        "A fresh scan could not authorize the replacement itself.");
});

Test("missing zero and forged native identities fail closed", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var candidate = engine.Scan(Options(fixture)).Files.Single();
    var native = typeof(CleanupEngine).Assembly.GetType("OSCleaner.Core.WindowsFileDeletion")!;
    var delete = native.GetMethod("DeleteUnchanged", BindingFlags.NonPublic | BindingFlags.Static)!;
    foreach (var identity in new CleanupFileIdentity?[] { null, new(0, 0, 0),
        candidate.Identity! with { VolumeSerialNumber = candidate.Identity!.VolumeSerialNumber ^ 1 },
        candidate.Identity! with { FileIdLow = candidate.Identity!.FileIdLow ^ 1 },
        candidate.Identity! with { FileIdHigh = candidate.Identity!.FileIdHigh ^ 1 } })
    {
        try { delete.Invoke(null, [candidate with { Identity = identity }]); throw new Exception("Unverified identity authorized native deletion."); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException or IOException) { }
        Assert(File.Exists(file), "Identity rejection deleted the fixture.");
    }
    var readIdentity = native.GetMethod("ReadIdentity", BindingFlags.NonPublic | BindingFlags.Static)!;
    using var invalid = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
    try { readIdentity.Invoke(null, [invalid]); throw new Exception("Unreadable native identity was accepted."); }
    catch (TargetInvocationException ex) when (ex.InnerException is IOException) { }
});

Test("unreadable held scan handle cannot create a candidate", fixture =>
{
    var file = FileAt(fixture, "locked.tmp");
    using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var scan = engine.Scan(Options(fixture));
    Assert(scan.Files.Count == 0 && scan.Notices.Count > 0 && File.Exists(file),
        "An unreadable native file snapshot became a cleanup candidate.");
});

Test("directory and exact file exclusions", fixture =>
{
    var excludedDir = Path.Combine(fixture, "excluded");
    FileAt(excludedDir, "keep.tmp");
    var exact = FileAt(fixture, "exact.tmp");
    var allowed = FileAt(fixture, "allowed.tmp");
    var scan = engine.Scan(Options(fixture, [excludedDir, exact]));
    Assert(scan.Files.Count == 1 && scan.Files[0].FullPath == allowed, "Exclusions not respected.");
});

Test("new exclusion invalidates selection", fixture =>
{
    var file = FileAt(fixture, "file.tmp");
    var scan = engine.Scan(Options(fixture));
    var result = engine.Clean(scan, [file], Options(fixture, [file]));
    Assert(result.DeletedCount == 0 && File.Exists(file), "New exclusion was ignored.");
});

Test("drive root exclusion protects descendants", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var driveRoot = Path.GetPathRoot(fixture)!;
    Assert(PathSafety.IsWithin(@"C:\child", @"C:\"), "Drive root containment rejected a descendant.");
    Assert(!PathSafety.IsWithin(@"C:\parent-neighbor\file", @"C:\parent"), "Parent boundary accepted a sibling prefix.");
    var options = Options(fixture);
    var authentic = engine.Scan(options);
    Assert(authentic.Files.Count == 1, "Expected authentic fixture candidate.");
    var excluded = Options(fixture, [driveRoot]);
    Assert(engine.Scan(excluded).Files.Count == 0, "Scan ignored drive root exclusion.");
    var result = engine.Clean(authentic, [file], excluded);
    Assert(result.DeletedCount == 0 && result.SkippedCount == 1 && File.Exists(file), "Cleanup ignored new drive root exclusion.");
});

Test("changed contents are skipped", fixture =>
{
    var file = FileAt(fixture, "file.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    File.AppendAllText(file, " changed");
    var result = engine.Clean(scan, [file], options);
    Assert(result.SkippedCount == 1 && File.Exists(file), "A changed file was deleted.");
});

Test("same length timestamp change skipped", fixture =>
{
    var file = FileAt(fixture, "file.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
    var result = engine.Clean(scan, [file], options);
    Assert(result.SkippedCount == 1 && File.Exists(file), "Changed timestamp was not detected.");
});

Test("locked files are skipped", fixture =>
{
    var file = FileAt(fixture, "locked.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var result = engine.Clean(scan, [file], options);
    Assert(result.SkippedCount == 1 && File.Exists(file), "Locked file was not skipped.");
});

Test("missing files are skipped", fixture =>
{
    var file = FileAt(fixture, "missing.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    File.Delete(file);
    var result = engine.Clean(scan, [file], options);
    Assert(result.SkippedCount == 1, "Missing file was counted as deleted.");
});

Test("root prefix escape rejected", fixture =>
{
    var root = Path.Combine(fixture, "temp");
    Directory.CreateDirectory(root);
    var outside = FileAt(Path.Combine(fixture, "temp-neighbor"), "keep.tmp");
    Assert(!PathSafety.IsWithin(outside, root), "Path boundary accepts sibling prefixes.");
    var info = new FileInfo(outside);
    var fake = new FileCandidate("fixture", "Test files", outside, root, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    var scan = new ScanResult([fake], [], DateTime.UtcNow, DateTime.UtcNow);
    var result = engine.Clean(scan, [outside], Options(root));
    Assert(result.DeletedCount == 0 && File.Exists(outside), "Sibling prefix escaped the cleanup root.");
});

Test("dot dot escape rejected", fixture =>
{
    var root = Path.Combine(fixture, "root");
    Directory.CreateDirectory(root);
    var outside = FileAt(fixture, "keep.tmp");
    var escape = Path.Combine(root, "..", "keep.tmp");
    Assert(!PathSafety.IsWithin(escape, root), "Path boundary accepts dot-dot escape.");
    var info = new FileInfo(outside);
    var fake = new FileCandidate("fixture", "Test files", escape, root, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    var scan = new ScanResult([fake], [], DateTime.UtcNow, DateTime.UtcNow);
    var result = engine.Clean(scan, [escape], Options(root));
    Assert(result.DeletedCount == 0 && File.Exists(outside), "Dot-dot escaped the cleanup root.");
});

Test("category and root changed after scan", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var otherRoot = Path.Combine(fixture, "other");
    Directory.CreateDirectory(otherRoot);
    var result = engine.Clean(scan, [file], Options(otherRoot));
    Assert(result.DeletedCount == 0 && File.Exists(file), "Unapproved root was deleted.");
    result = engine.Clean(scan, [file], new ScanOptions([], []));
    Assert(result.DeletedCount == 0 && File.Exists(file), "Unselected category was deleted.");
});

Test("scan limit produces notice", fixture =>
{
    FileAt(fixture, "one.tmp"); FileAt(fixture, "two.tmp");
    var scan = engine.Scan(Options(fixture, limit: 1));
    Assert(scan.Files.Count == 1 && scan.Notices.Any(n => n.Category == "Scan limit"), "Scan limit not enforced.");
});

Test("overlapping roots deduplicated", fixture =>
{
    FileAt(Path.Combine(fixture, "inner"), "file.tmp");
    var options = new ScanOptions([new("one", "One", "", "Test", [fixture]), new("two", "Two", "", "Test", [Path.Combine(fixture, "inner")])], []);
    Assert(engine.Scan(options).Files.Count == 1, "Overlapping roots counted a file twice.");
});

Test("exact privacy names preserve other data", fixture =>
{
    var history = FileAt(fixture, "History");
    FileAt(fixture, "Bookmarks"); FileAt(fixture, "Login Data"); FileAt(fixture, "HistoryProviderCache");
    FileAt(Path.Combine(fixture, "nested"), "History");
    var target = new CleanupTarget("privacy", "Privacy", "", "Privacy", [fixture], false, Recursive: false, FileNames: ["History", "History-journal"]);
    var options = new ScanOptions([target], []);
    var scan = engine.Scan(options);
    Assert(scan.Files.Count == 1 && scan.Files[0].FullPath == history, "Privacy file allowlist failed.");
    Assert(engine.Clean(scan, [history], options).DeletedCount == 1, "Privacy file could not be cleaned.");
    Assert(File.Exists(Path.Combine(fixture, "Bookmarks")) && File.Exists(Path.Combine(fixture, "Login Data")), "Personal browser data changed.");
});

Test("scan cancellation", fixture =>
{
    using var cts = new CancellationTokenSource(); cts.Cancel();
    try { engine.Scan(Options(fixture), cancellationToken: cts.Token); throw new Exception("No cancellation thrown."); }
    catch (OperationCanceledException) { }
});

Test("cleanup cancellation preserves files", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    using var cts = new CancellationTokenSource(); cts.Cancel();
    var result = engine.Clean(scan, [file], options, cancellationToken: cts.Token);
    Assert(result.Cancelled && File.Exists(file) && result.Items.Count == 0, "Cleanup cancellation failed.");
});

Test("running application blocked", fixture =>
{
    var file = FileAt(fixture, "keep.tmp");
    var options = Options(fixture);
    var scan = engine.Scan(options);
    var process = Process.GetCurrentProcess().ProcessName;
    var guarded = options with { Targets = [options.Targets[0] with { ProcessNames = [process] }] };
    Assert(engine.Scan(guarded).Files.Count == 0, "Running application was scanned.");
    Assert(engine.Clean(scan, [file], guarded).DeletedCount == 0 && File.Exists(file), "Running application was cleaned.");
});

Test("unsafe and device roots rejected", fixture =>
{
    Assert(!PathSafety.IsValidCleanupRoot(Path.GetPathRoot(fixture)!), "Drive root allowed.");
    Assert(!PathSafety.IsValidCleanupRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "Profile root allowed.");
    Assert(!PathSafety.IsValidCleanupRoot(@"\\server\share"), "Network root allowed.");
    Assert(!PathSafety.IsValidCleanupRoot(@"\\?\C:\temp"), "Device path allowed.");
    Assert(!PathSafety.IsValidCleanupRoot(@"C:\temp:stream"), "Alternate stream allowed.");
});

Test("personal folder descendants rejected as cleanup roots", fixture =>
{
    var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    if (!string.IsNullOrEmpty(documents))
        Assert(!PathSafety.IsValidCleanupRoot(Path.Combine(documents, "OSCleanerRootTest")), "A Documents descendant was accepted as a cleanup root.");
    var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    if (!string.IsNullOrEmpty(desktop))
        Assert(!PathSafety.IsValidCleanupRoot(Path.Combine(desktop, "OSCleanerRootTest")), "A Desktop descendant was accepted as a cleanup root.");
    Assert(PathSafety.IsValidCleanupRoot(fixture), "The test fixture root stopped being a valid cleanup root.");
});

Test("hard-linked files are skipped without claiming deletion", fixture =>
{
    var root = Path.Combine(fixture, "root");
    Directory.CreateDirectory(root);
    var file = FileAt(root, "linked.tmp");
    var link = Path.Combine(root, "other-link.tmp");
    var options = Options(root);
    var beforeLink = engine.Scan(options);
    Assert(beforeLink.Files.Count == 1, "Expected a single-link candidate before creating the second name.");
    HardLink.Create(link, file);
    var linked = engine.Scan(options);
    Assert(linked.Files.Count == 0 && linked.TotalBytes == 0, "Multi-link files contributed eligible bytes.");
    Assert(linked.Notices.Any(n => n.Message.Contains("hard links")), "Missing hard-link scan note.");
    var result = engine.Clean(beforeLink, [file], options);
    Assert(result.DeletedCount == 0 && File.Exists(file) && File.Exists(link), "A hard-linked name was reported deleted.");
    Assert(result.Items.Single().Status == "Skipped", "Action-time link check did not skip the newly linked file.");
});

Test("portable settings commit together and preserve the previous snapshot on failure", fixture =>
{
    var settings = new PortableSettings(1, 24, [], false, false, "18:00", false,
        new() { ["chrome:Default"] = ["keep.example"] });
    PortableSettingsStore.Save(fixture, previous =>
    {
        Assert(previous is null, "Unexpected settings on initial save.");
        return settings;
    });
    var file = Path.Combine(fixture, PortableSettingsStore.FileName);
    var previousBytes = File.ReadAllBytes(file);
    try
    {
        using var noReplace = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        PortableSettingsStore.Save(fixture, current => current! with
        {
            ScheduleEnabled = true, AutoClean = true,
            CookieKeepLists = new() { ["chrome:Default"] = ["replacement.example"] }
        });
        throw new InvalidOperationException("A locked settings snapshot was replaced.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    Assert(File.ReadAllBytes(file).SequenceEqual(previousBytes), "A failed save changed existing settings.");
    Assert(!Directory.EnumerateFiles(fixture, "*.tmp").Any(), "A failed save left a staging file.");
    PortableSettingsStore.Save(fixture, current => current! with { ScheduleEnabled = true });
    var saved = PortableSettingsStore.Read(fixture)!;
    Assert(saved.ScheduleEnabled && !saved.AutoClean && saved.CookieKeepLists["chrome:Default"].Single() == "keep.example",
        "Updating preferences lost the existing cookie policy.");
});

Test("portable threshold settings default off and round-trip independently of cleanup", fixture =>
{
    const string legacy = """{"FormatVersion":1,"MinimumAgeHours":24,"ExcludedPaths":[],"ScheduleTime":"18:00","CookieKeepLists":{}}""";
    var original = PortableSettings.Parse(legacy);
    Assert(original.CleanupPromptMiB == 0, "An older settings file enabled prompts.");
    foreach (var threshold in new[] { 256, 1024, 5120, 0 })
    {
        PortableSettingsStore.Save(fixture, _ => original with { CleanupPromptMiB = threshold });
        var saved = PortableSettingsStore.Read(fixture)!;
        Assert(saved.CleanupPromptMiB == threshold && !saved.AutoClean && !saved.ScheduleEnabled &&
            !saved.MonitorEnabled, "Threshold changed other jobs or failed to persist.");
    }
    try { PortableSettingsStore.Save(fixture, _ => original with { CleanupPromptMiB = -1 }); }
    catch (InvalidDataException) { }
    Assert(PortableSettingsStore.Read(fixture)!.CleanupPromptMiB == 0, "Invalid import replaced settings.");
});

Test("default user temp ignores ordinary folders in TEMP and TMP", fixture =>
{
    var temp = Environment.GetEnvironmentVariable("TEMP");
    var tmp = Environment.GetEnvironmentVariable("TMP");
    try
    {
        Environment.SetEnvironmentVariable("TEMP", fixture);
        Environment.SetEnvironmentVariable("TMP", fixture);
        var root = CleanupCatalog.CreateDefault().Single(t => t.Id == "user-temp").Roots.Single();
        Assert(PathSafety.Comparer.Equals(root, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")), "Ambient temp entered default scope.");
    }
    finally { Environment.SetEnvironmentVariable("TEMP", temp); Environment.SetEnvironmentVariable("TMP", tmp); }
});

Test("reviewed actions exclude concurrent policy edits and reject stale and corrupt snapshots", fixture =>
{
    var initial = PortableSettingsStore.Save(fixture, _ => new(1, 24, [], false, true, "18:00", true, new()));
    var revision = initial.Serialize();
    PortableSettingsStore.WithReviewedPolicy(fixture, revision, () =>
    {
        Task.Run(() =>
        {
            try { PortableSettingsStore.Save(fixture, _ => initial); }
            catch (IOException) { return; }
            throw new Exception("Concurrent writer entered a reviewed action.");
        }).GetAwaiter().GetResult();
        return true;
    });
    PortableSettingsStore.Save(fixture, _ => initial with { ScheduleEnabled = false, ExcludedPaths = [fixture] });
    try { PortableSettingsStore.WithReviewedPolicy<bool>(fixture, revision, () => throw new Exception("Stale action ran.")); }
    catch (InvalidOperationException) { }
    var path = Path.Combine(fixture, PortableSettingsStore.FileName);
    File.WriteAllText(path, "broken");
    try { PortableSettingsStore.WithReviewedPolicy<bool>(fixture, null, () => throw new Exception("Corrupt policy allowed cleanup.")); }
    catch (InvalidDataException) { }
    var damagedRevision = PortableSettingsStore.CaptureReplacementRevision(fixture);
    PortableSettingsStore.ReplaceReviewed(fixture, initial, damagedRevision, () => PortableSettingsStore.Read(fixture));
    try
    {
        var recoveredRevision = PortableSettingsStore.CaptureReplacementRevision(fixture);
        PortableSettingsStore.ReplaceReviewed(fixture, initial with { ScheduleEnabled = false }, recoveredRevision,
            () => PortableSettingsStore.Read(fixture));
        throw new Exception("A recovered readable policy was reset.");
    }
    catch (InvalidOperationException) { }
    try
    {
        PortableSettingsStore.ReplaceReviewed(fixture, initial with { ScheduleEnabled = false }, damagedRevision);
        throw new Exception("An old reset replaced another window's recovered settings.");
    }
    catch (InvalidOperationException) { }
    Assert(File.ReadAllText(Directory.GetFiles(fixture, "*.bak").Single()) == "broken" &&
        PortableSettingsStore.Read(fixture)!.Serialize() == revision, "Reviewed recovery failed to preserve old settings.");
});

Test("oversized legacy cookie rules leave the previous file readable", fixture =>
{
    var path = Path.Combine(fixture, "cookie-keep-lists.json");
    CookieKeepListStore.Save(path, "chrome:Default", ["keep.example"]);
    var domains = Enumerable.Range(0, 200).Select(i =>
        $"{new string('a', 50)}.{new string('b', 50)}.{new string('c', 50)}.{new string('d', 40)}{i}.example.com").ToArray();
    var largeLists = Enumerable.Range(0, 8).ToDictionary(i => $"chrome:Profile {i}", _ => domains);
    try
    {
        CookieKeepListStore.Replace(path, largeLists);
        throw new InvalidOperationException("The writer accepted a file beyond its reader limit.");
    }
    catch (InvalidDataException) { }
    Assert(CookieKeepListStore.Load(path)["chrome:Default"].Single() == "keep.example",
        "An oversized write replaced the previous cookie rules.");
});

Test("large detailed reports can be opened for streaming export", fixture =>
{
    var path = Path.Combine(fixture, "large-report.json");
    var size = ActivityHistory.MaximumDetailedReportBytes + 1;
    using (var report = File.Create(path))
    {
        report.SetLength(size);
        report.WriteByte(123);
    }
    var record = new ActivityRecord(Guid.NewGuid().ToString("N"), DateTime.UtcNow, null,
        "Cleanup", "Manual", "Completed", "Fixture", "large-report.json");
    using var source = ActivityHistory.OpenDetailedReport(fixture, record);
    Assert(source.Length == size && source.ReadByte() == 123, "The export stream rejected an oversized report.");
});

Test("portable settings round-trip and reject unsafe input", fixture =>
{
    PortableSettings Make(int version = 1, int age = 168, string[]? exclusions = null,
        string time = "18:30", Dictionary<string, string[]>? lists = null) =>
        new(version, age, exclusions ?? new[] { fixture }, true, true, time, true,
            lists ?? new Dictionary<string, string[]> { ["firefox:Default"] = new[] { "example.com" } });
    var settings = Make();
    var parsed = PortableSettings.Parse(settings.Serialize());
    Assert(parsed.MinimumAgeHours == 168 && parsed.ExcludedPaths.SequenceEqual(new[] { fixture }) &&
        parsed.CookieKeepLists["firefox:Default"].SequenceEqual(new[] { "example.com" }) && parsed.ScheduleTime == "18:30",
        "Portable settings did not round-trip.");
    var invalidCases = new[]
    {
        "{}",
        Make(version: 99).Serialize(),
        Make(age: 12).Serialize(),
        Make(time: "25:00").Serialize(),
        Make(exclusions: new[] { @"\\server\share" }).Serialize(),
        Make(lists: new Dictionary<string, string[]> { [""] = new[] { "example.com" } }).Serialize()
    };
    foreach (var invalid in invalidCases)
    {
        var rejected = false;
        try { PortableSettings.Parse(invalid); } catch (InvalidDataException) { rejected = true; }
        Assert(rejected, "Unsafe portable settings were accepted: " + invalid);
    }
});

if (OperatingSystem.IsWindows())
{
    Test("directory replaced by junction after authentic scan", fixture =>
    {
        var root = Path.Combine(fixture, "root");
        var child = Path.Combine(root, "child");
        var original = FileAt(child, "keep.tmp");
        var options = Options(root);
        var scan = engine.Scan(options);
        Assert(scan.Files.Count == 1, "Expected authentic candidate.");
        var outside = Path.Combine(fixture, "outside");
        Directory.CreateDirectory(outside);
        var destination = Path.Combine(outside, "keep.tmp");
        Assert(PathSafety.IsWithin(original, fixture) && PathSafety.IsWithin(destination, fixture), "Fixture paths escaped test root.");
        File.Move(original, destination);
        Directory.Delete(child);
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{child.Replace("'", "''")}' -Target '{outside.Replace("'", "''")}' | Out-Null");
        using var process = Process.Start(start)!; process.WaitForExit();
        Assert(process.ExitCode == 0, "Could not create replacement junction: " + process.StandardError.ReadToEnd());
        var result = engine.Clean(scan, [original], options);
        Assert(result.DeletedCount == 0 && result.SkippedCount == 1 && File.Exists(destination), "Cleanup followed a post-scan replacement junction.");
        Directory.Delete(child);
    });

    Test("junctions skipped during scan and cleanup", fixture =>
    {
        var root = Path.Combine(fixture, "root"); Directory.CreateDirectory(root);
        var outside = Path.Combine(fixture, "outside");
        var kept = FileAt(outside, "keep.tmp");
        var junction = Path.Combine(root, "link");
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{junction.Replace("'", "''")}' -Target '{outside.Replace("'", "''")}' | Out-Null");
        using var process = Process.Start(start)!; process.WaitForExit();
        Assert(process.ExitCode == 0, "Failed to create test junction: " + process.StandardError.ReadToEnd());
        Assert(engine.Scan(Options(root)).Files.Count == 0, "Scan traversed a junction.");
        var linkedFile = Path.Combine(junction, "keep.tmp");
        var info = new FileInfo(kept);
        var fake = new FileCandidate("fixture", "Test files", linkedFile, root, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        Assert(engine.Clean(new([fake], [], DateTime.UtcNow, DateTime.UtcNow), [linkedFile], Options(root)).DeletedCount == 0 && File.Exists(kept), "Cleanup followed a junction.");
        try { new ActivityHistory(Path.Combine(junction, "missing", "activity")).Start("fixture", "fixture"); }
        catch (IOException) { }
        Assert(!Directory.Exists(Path.Combine(outside, "missing")), "Writer created a child through a junction.");
        // Delete only the junction entry, never its contents.
        Directory.Delete(junction);
    });
}

Test("overlap age eligibility is independent of target order", fixture =>
{
    var path = FileAt(fixture, "overlap.tmp");
    File.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-4));
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-4));
    var strict = new CleanupTarget("strict", "Strict", "", "Test", [fixture], MinimumAgeHours: 24);
    var loose = strict with { Id = "loose", MinimumAgeHours = 0 };
    foreach (var targets in new[] { new[] { strict, loose }, new[] { loose, strict } })
        Assert(engine.Scan(new(targets, [], 0)).Files.Count == 1, "Overlapping target suppressed eligible file or duplicated it");
});
Test("traversal budget bounds scans even when files are ineligible", fixture =>
{
    for (var i = 0; i < 10; i++) FileAt(fixture, i + ".tmp");
    var options = Options(fixture) with { MaximumEntries = 2 };
    var scan = engine.Scan(options);
    Assert(scan.Files.Count == 2 && scan.Notices.Any(n => n.Category == "Scan limit"), "Traversal budget ignored");
    var unmatched = options with { Targets = [options.Targets[0] with { SearchPattern = "*.absent" }] };
    var bounded = engine.Scan(unmatched);
    Assert(bounded.Files.Count == 0 && bounded.Notices.Any(n => n.Category == "Scan limit"), "Ineligible entries bypassed traversal budget");
    using var stop = new CancellationTokenSource(); stop.Cancel();
    try { engine.Scan(options, cancellationToken: stop.Token); throw new Exception("Cancellation ignored"); }
    catch (OperationCanceledException) { }
});

Test("activity history survives restart with honest pending and final outcomes", fixture =>
{
    var store = new ActivityHistory(fixture);
    var pending = store.Start("Cleanup scan", "Scheduled while open");
    var snapshot = new ActivityHistory(fixture).Read();
    Assert(snapshot.Records.Single().CompletedUtc is null && snapshot.Records.Single().Outcome == "Started", "Interrupted activity claimed completion");
    store.Complete(pending, "Cancelled / partial", "3 deleted; remaining items were not processed.", "cleanup-fixture.json");
    var done = new ActivityHistory(fixture).Read().Records.Single();
    Assert(done.Id == pending.Id && done.CompletedUtc is not null && done.Outcome == "Cancelled / partial" && done.ReportFile == "cleanup-fixture.json", "Completion not persisted under original identity");
    using var export = System.Text.Json.JsonDocument.Parse(ActivityHistory.Export(new([done], 0, false)));
    Assert(export.RootElement.GetProperty("Records")[0].GetProperty("Outcome").GetString() == done.Outcome, "Export lost result");
});
Test("failed final history write never converts a pending operation to success", fixture =>
{
    var store = new ActivityHistory(fixture);
    var record = store.Start("Reviewed update fixture", "Manual");
    using (var held = new FileStream(Path.Combine(fixture, record.Id + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var failedWrite = false;
        try { store.Complete(record, "Succeeded", "Fixture"); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failedWrite = true; }
        Assert(failedWrite, "Final record unexpectedly replaced a locked file");
        Assert(store.Read().Records.Single().CompletedUtc is null, "Failed write claimed success");
    }
    Assert(!Directory.GetFiles(fixture, "*.tmp").Any(), "Atomic staging files leaked");
});

Test("concurrent activity writers preserve independent results", fixture =>
{
    Parallel.For(0, 25, i =>
    {
        var store = new ActivityHistory(fixture);
        var record = store.Start("Reviewed update fixture", "Manual");
        store.Complete(record, i % 2 == 0 ? "Succeeded" : "NeedsReview", "Synthetic result; no installer invoked.");
    });
    var snapshot = new ActivityHistory(fixture).Read();
    Assert(snapshot.Records.Count == 25 && snapshot.Records.Select(r => r.Id).Distinct().Count() == 25 && snapshot.Records.All(r => r.CompletedUtc is not null), "Concurrent records lost or mixed");
});
Test("corrupt and oversized history files cannot hide valid results", fixture =>
{
    var store = new ActivityHistory(fixture); store.Start("Scan", "Manual");
    File.WriteAllText(Path.Combine(fixture, Guid.NewGuid().ToString("N") + ".json"), "not-json");
    File.WriteAllText(Path.Combine(fixture, Guid.NewGuid().ToString("N") + ".json"), new string('x', 65537));
    var snapshot = store.Read();
    Assert(snapshot.Records.Count == 1 && snapshot.Unreadable == 2, "Invalid records were trusted or hid valid history");
});
Test("limited history exports are explicit and retain stored entries", fixture =>
{
    var store = new ActivityHistory(fixture); store.Start("First scan", "Manual"); store.Start("Second scan", "Monitoring while open");
    var snapshot = store.Read(1);
    Assert(snapshot.Limited && snapshot.Records.Count == 1 && Directory.GetFiles(fixture, "*.json").Length == 2, "Limit removed entries or concealed truncation");
    using var report = System.Text.Json.JsonDocument.Parse(ActivityHistory.Export(snapshot));
    Assert(report.RootElement.GetProperty("Limited").GetBoolean(), "Export implied complete history");
});
Test("detailed activity reports cannot escape portable reports directory", fixture =>
{
    var reports = Path.Combine(fixture, "Reports"); Directory.CreateDirectory(reports);
    File.WriteAllText(Path.Combine(reports, "result.json"), "{\"outcome\":\"NeedsReview\"}");
    var record = new ActivityRecord(Guid.NewGuid().ToString("N"), DateTime.UtcNow, DateTime.UtcNow, "Reviewed update", "Manual", "NeedsReview", "Fixture", "result.json");
    Assert(ActivityHistory.ReadDetailedReport(reports, record).Contains("NeedsReview"), "Associated report unavailable");
    foreach (var unsafeName in new[] { "../outside.json", @"..\outside.json", @"C:\outside.json", "result.json:stream" })
    {
        var rejected = false;
        try { ActivityHistory.ReadDetailedReport(reports, record with { ReportFile = unsafeName }); }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected, "Untrusted report path escaped validation");
    }
});

Test("recycle review requires private preview acknowledgement and safe nonempty drive", fixture =>
{
    var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
    var preview = engine.PreviewAsync().GetAwaiter().GetResult();
    void Reject(Action action) { var rejected = false; try { action(); } catch (InvalidOperationException) { rejected = true; } Assert(rejected, "Unsafe review accepted"); }
    Reject(() => engine.Review(preview, @"C:\", false));
    Reject(() => engine.Review(preview with { CapturedUtc = DateTime.UtcNow }, @"C:\", true));
    Reject(() => engine.Review(preview, @"D:\", true));
    foreach (var root in new[] { "", "C:", @"C:\folder", @"\\server\share", @"\\?\C:\" })
        Assert(!RecycleBinEngine.ValidRoot(root), "Unsafe all-drive or non-root path accepted");
    Assert(!RecycleBinEngine.Eligible(backend.Drive with { Items = 0 }) && !RecycleBinEngine.Eligible(backend.Drive with { Bytes = -1 }) && !RecycleBinEngine.Eligible(backend.Drive with { Error = "unreadable" }), "Unavailable bin eligible");
    Assert(backend.EmptyCalls == 0, "Review invoked deletion");
});
Test("recycle plans are single use and public copies cannot authorize deletion", fixture =>
{
    var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
    var preview = engine.PreviewAsync().GetAwaiter().GetResult(); var plan = engine.Review(preview, @"C:\", true);
    var rejected = false;
    try { engine.EmptyAsync(plan with { Drive = backend.Drive with { Root = @"D:\" } }, 1).GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejected = true; }
    Assert(rejected && backend.EmptyCalls == 0, "Forged review reached backend");
    var result = engine.EmptyAsync(plan, 1).GetAwaiter().GetResult();
    Assert(result.Outcome == "Confirmed empty" && backend.EmptyCalls == 1 && backend.RequestedRoot == @"C:\", "Reviewed scope was not respected");
    rejected = false;
    try { engine.EmptyAsync(plan, 1).GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejected = true; }
    Assert(rejected && backend.EmptyCalls == 1, "Reused plan emptied again");
});
Test("recycle changed counts size scope and native-boundary evidence block deletion", fixture =>
{
    foreach (var change in new Func<RecycleBinDrive, RecycleBinDrive>[] { d => d with { Items = d.Items + 1 }, d => d with { Bytes = d.Bytes + 1 }, d => d with { ScopeIdentity = "another volume or user" }, d => d with { Error = "unavailable" } })
    foreach (var atNative in new[] { false, true })
    {
        var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
        var preview = engine.PreviewAsync().GetAwaiter().GetResult(); var plan = engine.Review(preview, @"C:\", true);
        if (atNative) backend.BeforeNativeRead = () => backend.Drive = change(backend.Drive); else backend.Drive = change(backend.Drive);
        var result = engine.EmptyAsync(plan, 1).GetAwaiter().GetResult();
        Assert(result.Outcome == "Not started" && backend.EmptyCalls == 0, "Changed evidence reached native empty");
    }
});
Test("recycle cancellation and expiry are rechecked at final native boundary", fixture =>
{
    foreach (var expire in new[] { false, true })
    {
        var now = DateTime.UtcNow; using var stop = new CancellationTokenSource();
        var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend, () => now);
        var plan = engine.Review(engine.PreviewAsync().GetAwaiter().GetResult(), @"C:\", true);
        backend.BeforeNativeRead = () => { if (expire) now = now.AddMinutes(6); else stop.Cancel(); };
        var result = engine.EmptyAsync(plan, 1, stop.Token).GetAwaiter().GetResult();
        Assert(backend.EmptyCalls == 0 && result.Outcome is "Not started" or "Cancelled", "Expired or cancelled native request started");
    }
});
Test("recycle native outcomes verify emptiness and never infer success from HRESULT alone", fixture =>
{
    foreach (var scenario in new[] { "remaining", "failed", "cancelled", "after-scope", "cancel-after-entry" })
    {
        using var stop = new CancellationTokenSource(); var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
        var plan = engine.Review(engine.PreviewAsync().GetAwaiter().GetResult(), @"C:\", true);
        backend.LeaveItems = scenario == "remaining";
        backend.ResultCode = scenario == "failed" ? unchecked((int)0x80004005) : scenario == "cancelled" ? unchecked((int)0x800704C7) : 0;
        backend.AfterEntry = () => { if (scenario == "cancel-after-entry") stop.Cancel(); if (scenario == "after-scope") backend.Drive = backend.Drive with { ScopeIdentity = "changed" }; };
        var result = engine.EmptyAsync(plan, 1, stop.Token).GetAwaiter().GetResult();
        Assert(backend.EmptyCalls == 1 && (scenario == "cancel-after-entry" ? result.Outcome == "Confirmed empty" : result.Outcome != "Confirmed empty"), "Native outcome misreported or active request interrupted");
    }
});
Test("new recycle preview invalidates old review and private source list is frozen", fixture =>
{
    var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
    var preview = engine.PreviewAsync().GetAwaiter().GetResult(); var plan = engine.Review(preview, @"C:\", true);
    engine.PreviewAsync().GetAwaiter().GetResult();
    var rejected = false;
    try { engine.EmptyAsync(plan, 1).GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejected = true; }
    Assert(rejected && backend.EmptyCalls == 0, "New preview left old authorization valid");
});

Test("failed recycle refresh and expired evidence revoke review", fixture =>
{
    var now = DateTime.UtcNow; var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend, () => now);
    var preview = engine.PreviewAsync().GetAwaiter().GetResult(); var plan = engine.Review(preview, @"C:\", true);
    foreach (var offset in new[] { TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(-1) })
    {
        var original = now; now += offset; var rejected = false;
        try { engine.Review(preview, @"C:\", true); } catch (InvalidOperationException) { rejected = true; }
        Assert(rejected, "Old or future evidence accepted"); now = original;
    }
    backend.FailPreview = true;
    try { engine.PreviewAsync().GetAwaiter().GetResult(); } catch (IOException) { }
    var blocked = false;
    try { engine.EmptyAsync(plan, 1).GetAwaiter().GetResult(); } catch (InvalidOperationException) { blocked = true; }
    Assert(blocked && backend.EmptyCalls == 0, "Failed refresh retained deletion authorization");
});
Test("parallel recycle sibling reviews allow only one Windows request", fixture =>
{
    var backend = new FakeRecycleBackend(); var engine = new RecycleBinEngine(backend);
    var preview = engine.PreviewAsync().GetAwaiter().GetResult();
    var plans = new[] { engine.Review(preview, @"C:\", true), engine.Review(preview, @"C:\", true) };
    Task.WhenAll(plans.Select(async plan => { try { await engine.EmptyAsync(plan, 1); } catch (InvalidOperationException) { } })).GetAwaiter().GetResult();
    Assert(backend.EmptyCalls == 1, "Concurrent plans duplicated native entry");
});

Console.WriteLine($"\n{passed} passed; {failed} failed. Fixtures: {suite}");
Environment.ExitCode = failed == 0 ? 0 : 1;

internal static class HardLink
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    public static void Create(string link, string target)
    {
        if (!CreateHardLink(link, target, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
