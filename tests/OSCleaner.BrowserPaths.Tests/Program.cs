using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using OSCleaner.Core;

if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP browser path guards require Windows."); return 0; }
var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/browser-path-tests"));
var suite = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(suite);
var checks = 0; var failures = 0;

void Assert(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    checks++;
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
    { checks++; return; }
    throw new Exception(message);
}
void Test(string name, Action<string> test)
{
    var folder = Path.Combine(suite, name.Replace(' ', '-'));
    Directory.CreateDirectory(folder);
    try { test(folder); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex); }
}
BrowserProfile Profile(string root, BrowserFamily family = BrowserFamily.Chromium) =>
    new("fixture", "Fixture browser", "Fixture profile", family, root, ["NoBrowser_" + Guid.NewGuid().ToString("N")]);
string Write(string folder, string file, string content = "fixture data")
{
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, file); File.WriteAllText(path, content); return path;
}
void Link(string link, string target)
{
    Assert(PathSafety.IsWithin(link, suite) && PathSafety.IsWithin(target, suite), "Link fixture escaped workspace");
    if (!Native.CreateHardLink(link, target, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
}
void Junction(string path, string target)
{
    Assert(PathSafety.IsWithin(path, suite) && PathSafety.IsWithin(target, suite), "Junction fixture escaped workspace");
    var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardError = true };
    start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-Command");
    start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{path.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' | Out-Null");
    using var process = Process.Start(start)!; process.WaitForExit();
    Assert(process.ExitCode == 0, "Could not create fixture junction: " + process.StandardError.ReadToEnd());
}
SqliteConnection OpenSqlite(string path)
{
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open(); return connection;
}
void Exec(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
{
    using var cmd = connection.CreateCommand(); cmd.CommandText = sql; cmd.Transaction = transaction; cmd.ExecuteNonQuery();
}
long Scalar(SqliteConnection connection, string sql)
{
    using var cmd = connection.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
}

Test("exact category mapping", folder =>
{
    var chromium = Profile(folder);
    Assert(BrowserProfileCatalog.GetDatabasePath(chromium, BrowserDataKind.History) == Path.Combine(folder, "History"), "Wrong Chromium history path");
    Assert(BrowserProfileCatalog.GetDatabasePath(chromium, BrowserDataKind.Cookies) == Path.Combine(folder, "Cookies"), "Legacy cookie path not recognized");
    Directory.CreateDirectory(Path.Combine(folder, "Network"));
    Write(folder, "Cookies", "legacy");
    Assert(BrowserProfileCatalog.GetDatabasePath(chromium, BrowserDataKind.Cookies) == Path.Combine(folder, "Network", "Cookies"), "Modern Network must take precedence");
    var firefox = Profile(folder, BrowserFamily.Firefox);
    Assert(BrowserProfileCatalog.GetDatabasePath(firefox, BrowserDataKind.History) == Path.Combine(folder, "places.sqlite"), "Wrong Firefox history path");
    Assert(BrowserProfileCatalog.GetDatabasePath(firefox, BrowserDataKind.Cookies) == Path.Combine(folder, "cookies.sqlite"), "Wrong Firefox cookie path");
    Assert(!new[] { "Bookmarks", "Login Data", "logins.json", "key4.db" }.Any(name => Path.GetFileName(BrowserProfileCatalog.GetDatabasePath(firefox, BrowserDataKind.Cookies)) == name), "Credential file was mapped");
    Reject(() => BrowserProfileCatalog.GetDatabasePath(chromium, (BrowserDataKind)99), "Unknown category accepted");
    Reject(() => BrowserProfileCatalog.GetDatabasePath(chromium with { RootPath = Path.GetPathRoot(folder)! }, BrowserDataKind.History), "Drive-root profile accepted");
});

Test("guard reads without changing bytes", folder =>
{
    var path = Write(folder, "History"); var before = File.ReadAllBytes(path); var profile = Profile(folder);
    using (var guard = BrowserDatabaseGuard.Acquire(profile, BrowserDataKind.History, [], false))
    {
        Assert(guard.DatabasePath == path, "Guard returned wrong database");
        guard.AssertSafeFiles(); guard.AssertBrowserClosed();
        Reject(() => File.Move(path, path + ".moved"), "Guard allowed main database rename");
        Reject(() => File.Delete(path), "Guard allowed main database deletion");
        Reject(() => Directory.Move(folder, folder + ".moved"), "Guard allowed profile rename");
        Assert(File.ReadAllBytes(path).SequenceEqual(before), "Guard altered database bytes");
    }
    File.Move(path, path + ".moved");
    Assert(File.Exists(path + ".moved"), "Guard leaked native handle after disposal");
});

Test("all database family exclusions apply", folder =>
{
    var path = Write(folder, "History"); var profile = Profile(folder);
    foreach (var exclusion in new[] { folder, path, path + "-wal", path + "-shm", path + "-journal", Path.GetPathRoot(folder)! })
        Reject(() => BrowserDatabaseGuard.Acquire(profile, BrowserDataKind.History, [exclusion], true).Dispose(), "Database family exclusion ignored: " + exclusion);
    using var allowed = BrowserDatabaseGuard.Acquire(profile, BrowserDataKind.History, [folder + "-sibling"], true);
    Assert(allowed.DatabasePath == path, "Sibling-prefix exclusion incorrectly blocked path");
});

Test("ancestor rename cannot swap profile location", folder =>
{
    var ancestor = Path.Combine(folder, "ancestor");
    var root = Path.Combine(ancestor, "nested", "profile"); var path = Write(root, "History");
    using (var guard = BrowserDatabaseGuard.Acquire(Profile(root), BrowserDataKind.History, [], true))
    {
        Reject(() => Directory.Move(ancestor, ancestor + ".moved"), "Guard allowed ancestor rename before a junction swap");
        Reject(() => Directory.Move(Path.GetDirectoryName(root)!, Path.GetDirectoryName(root)! + ".moved"), "Guard allowed intermediate ancestor rename");
        guard.AssertSafeFiles();
        Assert(File.ReadAllText(path) == "fixture data", "Guard changed ancestor fixture contents");
    }
    Directory.Move(ancestor, ancestor + ".moved");
    Assert(Directory.Exists(ancestor + ".moved"), "Guard leaked ancestor directory handle after disposal");
});

Test("browser running and unknown identity blocked", folder =>
{
    Write(folder, "History"); var profile = Profile(folder);
    Reject(() => BrowserDatabaseGuard.Acquire(profile with { ProcessNames = [Process.GetCurrentProcess().ProcessName] }, BrowserDataKind.History, [], false).Dispose(), "Running browser process accepted");
    Reject(() => BrowserDatabaseGuard.Acquire(profile with { ProcessNames = [] }, BrowserDataKind.History, [], false).Dispose(), "Missing process identity accepted");
    Reject(() => BrowserDatabaseGuard.Acquire(profile with { ProcessNames = ["bad/path"] }, BrowserDataKind.History, [], false).Dispose(), "Invalid process identity accepted");
});

Test("hardlinked main and sidecars blocked", folder =>
{
    var outside = Write(folder, "outside"); var root = Path.Combine(folder, "profile"); Directory.CreateDirectory(root);
    Link(Path.Combine(root, "History"), outside);
    Reject(() => BrowserDatabaseGuard.Acquire(Profile(root), BrowserDataKind.History, [], true).Dispose(), "Hardlinked database accepted");
    File.Delete(Path.Combine(root, "History")); Write(root, "History");
    foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
    {
        var sidecar = Path.Combine(root, "History" + suffix); Link(sidecar, outside);
        Reject(() => BrowserDatabaseGuard.Acquire(Profile(root), BrowserDataKind.History, [], true).Dispose(), "Hardlinked sidecar accepted: " + suffix);
        File.Delete(sidecar);
    }
    Assert(File.ReadAllText(outside) == "fixture data", "Guard mutated hardlink target");
});

Test("new unsafe sidecar caught before commit", folder =>
{
    Write(folder, "History"); var outside = Write(folder, "outside");
    using var guard = BrowserDatabaseGuard.Acquire(Profile(folder), BrowserDataKind.History, [], true);
    Link(Path.Combine(folder, "History-wal"), outside);
    Reject(guard.AssertSafeFiles, "New unsafe sidecar was not caught");
    Assert(File.ReadAllText(outside) == "fixture data", "Sidecar validation mutated target");
});

Test("junction profile and ancestor rejected", folder =>
{
    var real = Path.Combine(folder, "real"); Write(real, "History");
    var linked = Path.Combine(folder, "linked"); Junction(linked, real);
    Reject(() => BrowserDatabaseGuard.Acquire(Profile(linked), BrowserDataKind.History, [], true).Dispose(), "Junction profile accepted");
    var descendant = Path.Combine(real, "child"); Write(descendant, "History");
    Reject(() => BrowserDatabaseGuard.Acquire(Profile(Path.Combine(linked, "child")), BrowserDataKind.History, [], true).Dispose(), "Junction ancestor accepted");
    Directory.Delete(linked);
    Assert(File.ReadAllText(Path.Combine(real, "History")) == "fixture data", "Junction target altered");
});

Test("rollback transaction compatible with guards", folder =>
{
    var path = Path.Combine(folder, "History");
    using (var connection = OpenSqlite(path)) Exec(connection, "CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1),(2); CREATE TABLE bookmarks(url TEXT); INSERT INTO bookmarks VALUES('https://keep.test');");
    using (var guard = BrowserDatabaseGuard.Acquire(Profile(folder), BrowserDataKind.History, [], true))
    using (var connection = OpenSqlite(path))
    {
        Exec(connection, "PRAGMA locking_mode=EXCLUSIVE;");
        using var transaction = connection.BeginTransaction(); guard.AssertSafeFiles();
        Exec(connection, "DELETE FROM records;", transaction); guard.AssertSafeFiles(); transaction.Commit();
        Assert(Scalar(connection, "SELECT count(*) FROM records") == 0, "DELETE-mode transaction did not commit");
        Assert(Scalar(connection, "SELECT count(*) FROM bookmarks") == 1, "Unrelated bookmarks changed");
    }
    using var check = OpenSqlite(path); Assert(Scalar(check, "SELECT count(*) FROM records") == 0, "Committed rollback-mode edit not persistent");
});

Test("WAL recovery and commit compatible with guards", folder =>
{
    var original = Path.Combine(folder, "seed"); var root = Path.Combine(folder, "profile"); Directory.CreateDirectory(root);
    var path = Path.Combine(root, "History");
    // Copy an idle, deterministic fixture family while its creator is open so a
    // committed WAL is retained. No user data or concurrently changing source exists.
    using (var connection = OpenSqlite(original))
    {
        Exec(connection, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE records(id INTEGER PRIMARY KEY); INSERT INTO records VALUES(1),(2); CREATE TABLE bookmarks(url TEXT); INSERT INTO bookmarks VALUES('https://keep.test');");
        File.Copy(original, path); File.Copy(original + "-wal", path + "-wal");
        Assert(File.Exists(path + "-wal"), "Fixture did not contain committed WAL");
    }
    using (var guard = BrowserDatabaseGuard.Acquire(Profile(root), BrowserDataKind.History, [], true))
    using (var connection = OpenSqlite(path))
    {
        Exec(connection, "PRAGMA locking_mode=EXCLUSIVE;");
        Assert(Scalar(connection, "SELECT count(*) FROM records") == 2, "Guard blocked committed WAL recovery");
        using var transaction = connection.BeginTransaction(); guard.AssertSafeFiles();
        Exec(connection, "DELETE FROM records;", transaction); guard.AssertSafeFiles(); transaction.Commit();
        Assert(Scalar(connection, "SELECT count(*) FROM records") == 0, "WAL transaction did not commit");
        Assert(Scalar(connection, "SELECT count(*) FROM bookmarks") == 1, "WAL unrelated bookmarks changed");
    }
    using var check = OpenSqlite(path); Assert(Scalar(check, "SELECT count(*) FROM records") == 0, "Committed WAL edit not persistent");
});

Console.WriteLine($"{checks} browser-path assertions; {failures} failed test groups. Fixtures: {suite}");
return failures == 0 ? 0 : 1;

internal static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);
}
