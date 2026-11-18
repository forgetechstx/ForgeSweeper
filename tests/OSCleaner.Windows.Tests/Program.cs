using System.Collections;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using OSCleaner.Windows;

var scenarios = 0; var checks = 0; var failures = 0; var skipped = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    checks++;
}
async Task Test(string name, Func<Task> action)
{
    scenarios++;
    try { await action(); Console.WriteLine("PASS " + name); }
    catch (FixtureUnavailableException error) { skipped++; Console.WriteLine("SKIP " + name + ": " + error.Message); }
    catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error); }
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
    { checks++; return; }
    throw new InvalidOperationException(message);
}
byte[] Payload() => Enumerable.Range(0, 64280).Select(i => (byte)(i * 37 + 11)).ToArray();
IDisposable Acquire(Fixture fixture, byte[]? bytes = null)
{
    using var resource = new MemoryStream(bytes ?? Payload(), writable: false);
    return WinGetMetadata.Acquire(fixture.DirectoryPath, resource);
}
void NoTemporaryFiles(Fixture fixture) => Check(Directory.GetFiles(fixture.DirectoryPath, ".OSCleaner.WinGetMetadata.*.tmp").Length == 0, "Extraction left a temporary file.");

await Test("missing metadata is extracted exactly once and held read-only", () =>
{
    using var fixture = new Fixture();
    using (Acquire(fixture))
    {
        Check(File.ReadAllBytes(fixture.MetadataPath).SequenceEqual(Payload()), "Extracted bytes differ from bundled metadata.");
        using var reader = new FileStream(fixture.MetadataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(reader.Length == Payload().Length, "Concurrent marshaler-style read failed.");
        Reject(() => { using var writer = new FileStream(fixture.MetadataPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }, "Held metadata could be opened for writing.");
        Reject(() => File.Delete(fixture.MetadataPath), "Held metadata could be deleted.");
        Reject(() => File.Move(fixture.MetadataPath, fixture.MetadataPath + ".moved"), "Held metadata could be replaced by rename.");
        NoTemporaryFiles(fixture);
    }
    File.WriteAllBytes(fixture.MetadataPath, [9]);
    Check(File.ReadAllBytes(fixture.MetadataPath).SequenceEqual(new byte[] { 9 }), "Disposing fixture lease did not release the read lock.");
    return Task.CompletedTask;
});

await Test("matching existing metadata is reused without rewriting timestamps", () =>
{
    using var fixture = new Fixture(); File.WriteAllBytes(fixture.MetadataPath, Payload());
    var stamp = new DateTime(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc); File.SetLastWriteTimeUtc(fixture.MetadataPath, stamp);
    using var first = Acquire(fixture); using var second = Acquire(fixture);
    Check(File.GetLastWriteTimeUtc(fixture.MetadataPath) == stamp, "Matching metadata was rewritten.");
    NoTemporaryFiles(fixture);
    return Task.CompletedTask;
});

await Test("matching read-only metadata in a folder denying file creation works", () =>
{
    using var fixture = new Fixture(); File.WriteAllBytes(fixture.MetadataPath, Payload());
    File.SetAttributes(fixture.MetadataPath, FileAttributes.ReadOnly);
    var directory = new DirectoryInfo(fixture.DirectoryPath);
    var original = directory.GetAccessControl();
    var restricted = directory.GetAccessControl();
    using var identity = WindowsIdentity.GetCurrent();
    restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
    directory.SetAccessControl(restricted);
    try
    {
        Reject(() => File.WriteAllText(Path.Combine(fixture.DirectoryPath, "write-probe"), "denied"), "Fixture directory did not deny file creation.");
        using var lease = Acquire(fixture);
        Check(File.ReadAllBytes(fixture.MetadataPath).SequenceEqual(Payload()), "Read-only existing metadata could not be reused.");
        NoTemporaryFiles(fixture);
    }
    finally { directory.SetAccessControl(original); File.SetAttributes(fixture.MetadataPath, FileAttributes.Normal); }
    return Task.CompletedTask;
});

await Test("missing metadata in a non-writable folder fails with actionable detail", () =>
{
    using var fixture = new Fixture(); var directory = new DirectoryInfo(fixture.DirectoryPath);
    var original = directory.GetAccessControl(); var restricted = directory.GetAccessControl();
    using var identity = WindowsIdentity.GetCurrent();
    restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
    directory.SetAccessControl(restricted);
    try
    {
        try { using var lease = Acquire(fixture); throw new InvalidOperationException("Non-writable directory unexpectedly extracted metadata."); }
        catch (IOException error) { Check(error.Message.Contains("writable folder", StringComparison.Ordinal), "Preparation failure omitted an actionable remedy."); }
        Check(!File.Exists(fixture.MetadataPath), "Failed preparation created a destination file.");
        NoTemporaryFiles(fixture);
    }
    finally { directory.SetAccessControl(original); }
    return Task.CompletedTask;
});

await Test("different same-size and oversized metadata are never overwritten", () =>
{
    foreach (var bytes in new[] { new byte[] { 3 }, Payload().Select(b => (byte)(b ^ 1)).ToArray(), new byte[WinGetMetadata.MaximumBytes + 1] })
    {
        using var fixture = new Fixture(); File.WriteAllBytes(fixture.MetadataPath, bytes);
        var expectedHash = SHA256.HashData(bytes);
        Reject(() => { using var lease = Acquire(fixture); }, "Different existing metadata was accepted.");
        Check(SHA256.HashData(File.ReadAllBytes(fixture.MetadataPath)).SequenceEqual(expectedHash), "Rejected existing metadata was modified.");
        NoTemporaryFiles(fixture);
        using var writable = new FileStream(fixture.MetadataPath, FileMode.Open, FileAccess.Write, FileShare.None);
        Check(writable.CanWrite, "A rejected file retained a leaked handle.");
    }
    return Task.CompletedTask;
});

await Test("empty oversized and failed resource streams cannot extract partial files", () =>
{
    foreach (var bytes in new[] { Array.Empty<byte>(), new byte[WinGetMetadata.MaximumBytes + 1] })
    {
        using var fixture = new Fixture();
        Reject(() => { using var lease = Acquire(fixture, bytes); }, "Invalid bundled metadata was accepted.");
        Check(!File.Exists(fixture.MetadataPath), "Invalid resource created metadata."); NoTemporaryFiles(fixture);
    }
    using var failed = new Fixture(); using var resource = new FailingStream();
    Reject(() => { using var lease = WinGetMetadata.Acquire(failed.DirectoryPath, resource); }, "Unreadable resource was accepted.");
    Check(Directory.GetFiles(failed.DirectoryPath).Length == 0, "Unreadable resource wrote partial metadata.");
    return Task.CompletedTask;
});

await Test("exclusive existing writer prevents trusting metadata", () =>
{
    using var fixture = new Fixture(); File.WriteAllBytes(fixture.MetadataPath, Payload());
    using (var writer = new FileStream(fixture.MetadataPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        Reject(() => { using var lease = Acquire(fixture); }, "Metadata was trusted while another writer held it open.");
    using var valid = Acquire(fixture);
    Check(File.ReadAllBytes(fixture.MetadataPath).SequenceEqual(Payload()), "Rejected sharing conflict damaged metadata.");
    return Task.CompletedTask;
});

await Test("concurrent extraction returns matching leases without temporary leftovers", async () =>
{
    using var fixture = new Fixture(); using var start = new ManualResetEventSlim();
    var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() => { start.Wait(); return Acquire(fixture); })).ToArray();
    start.Set();
    IDisposable[] leases = [];
    try
    {
        leases = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
        Check(leases.Length == 12 && File.ReadAllBytes(fixture.MetadataPath).SequenceEqual(Payload()), "Concurrent preparation returned incomplete or mismatched metadata.");
        NoTemporaryFiles(fixture);
        Reject(() => File.WriteAllBytes(fixture.MetadataPath, [1]), "Concurrent leases did not hold metadata read-only.");
    }
    finally
    {
        foreach (var task in tasks) if (task.IsCompletedSuccessfully) task.Result.Dispose();
    }
});

await Test("directory at the metadata file path fails closed", () =>
{
    using var fixture = new Fixture(); Directory.CreateDirectory(fixture.MetadataPath);
    Reject(() => { using var lease = Acquire(fixture); }, "Directory was accepted as WinMD file.");
    Check(Directory.Exists(fixture.MetadataPath), "Existing directory was replaced."); NoTemporaryFiles(fixture);
    return Task.CompletedTask;
});

await Test("junction metadata path and junction app directory are rejected", () =>
{
    using var fixture = new Fixture(); var outside = Path.Combine(fixture.DirectoryPath, "actual"); Directory.CreateDirectory(outside);
    File.WriteAllBytes(Path.Combine(outside, WinGetMetadata.FileName), Payload());
    var linkedDirectory = Path.Combine(fixture.DirectoryPath, "linked");
    Fixture.Junction(linkedDirectory, outside);
    try
    {
        using var resource = new MemoryStream(Payload());
        Reject(() => { using var lease = WinGetMetadata.Acquire(linkedDirectory, resource); }, "Junction app directory was trusted.");
    }
    finally { Directory.Delete(linkedDirectory); }
    Fixture.Junction(fixture.MetadataPath, outside);
    try
    {
        Reject(() => { using var lease = Acquire(fixture); }, "Reparse metadata entry was trusted.");
        Check(File.ReadAllBytes(Path.Combine(outside, WinGetMetadata.FileName)).SequenceEqual(Payload()), "Reparse target was changed.");
    }
    finally { Directory.Delete(fixture.MetadataPath); }
    NoTemporaryFiles(fixture);
    return Task.CompletedTask;
});

await Test("file symbolic link is rejected without modifying target", () =>
{
    using var fixture = new Fixture(); var target = Path.Combine(fixture.DirectoryPath, "actual.winmd"); File.WriteAllBytes(target, Payload());
    try { File.CreateSymbolicLink(fixture.MetadataPath, target); }
    catch (IOException error) when ((error.HResult & 0xffff) == 1314)
    { throw new FixtureUnavailableException("This non-elevated test process lacks symbolic-link creation privilege; junction reparse tests still run."); }
    try
    {
        Reject(() => { using var lease = Acquire(fixture); }, "Symbolic-link metadata was trusted.");
        Check(File.ReadAllBytes(target).SequenceEqual(Payload()), "Symbolic-link target was changed.");
    }
    finally { File.Delete(fixture.MetadataPath); }
    NoTemporaryFiles(fixture);
    return Task.CompletedTask;
});

await Test("held directory path cannot be renamed while metadata is trusted", () =>
{
    using var fixture = new Fixture();
    using (Acquire(fixture))
        Reject(() => Directory.Move(fixture.DirectoryPath, fixture.DirectoryPath + ".moved"), "Trusted app directory could be renamed under its metadata lease.");
    Check(Directory.Exists(fixture.DirectoryPath), "Metadata directory path changed during lease.");
    return Task.CompletedTask;
});

await Test("relative and absent app directory cannot be created implicitly", () =>
{
    using var fixture = new Fixture();
    using var relative = new MemoryStream(Payload());
    Reject(() => { using var lease = WinGetMetadata.Acquire("relative-folder", relative); }, "Relative app directory was accepted.");
    using var missing = new MemoryStream(Payload()); var absent = Path.Combine(fixture.DirectoryPath, "missing");
    Reject(() => { using var lease = WinGetMetadata.Acquire(absent, missing); }, "Absent app directory was created.");
    Check(!Directory.Exists(absent), "Preparation created an unrelated app directory.");
    return Task.CompletedTask;
});

await Test("embedded production WinMD resource matches its pinned package", () =>
{
    using var fixture = new Fixture();
    using var resource = typeof(WindowsSoftwareUpdateBackend).Assembly.GetManifestResourceStream("OSCleaner.Windows.WinGetMetadata")
        ?? throw new InvalidOperationException("Production metadata resource missing.");
    using var lease = WinGetMetadata.Acquire(fixture.DirectoryPath, resource);
    Check(new FileInfo(fixture.MetadataPath).Length == 64280, "Pinned metadata size changed unexpectedly.");
    Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture.MetadataPath))) == "B101A7A50B4698AF369A57EC4CFBCD2DF934333E2B4B8FE4BA27968F3FAF7D69", "Pinned metadata resource differs from the reviewed package.");
    return Task.CompletedTask;
});

await Test("native collection snapshots use bounded indexed access only", () =>
{
    var list = new IndexOnlyList<int>(3, index => index * 7);
    var result = WindowsSoftwareUpdateBackend.Snapshot(list);
    Check(result.SequenceEqual(new[] { 0, 7, 14 }), "Indexed native snapshot was incorrect.");
    Check(list.CountReads == 1 && list.IndexReads == 3 && list.EnumerationAttempts == 0, "Snapshot invoked iteration or repeatedly read mutable Count.");
    var empty = new IndexOnlyList<int>(0, _ => throw new InvalidOperationException("No index exists."));
    Check(WindowsSoftwareUpdateBackend.Snapshot(empty).Length == 0 && empty.IndexReads == 0, "Empty native collection was indexed.");
    var boundary = new IndexOnlyList<int>(4, i => i);
    Check(WindowsSoftwareUpdateBackend.Snapshot(boundary, 4).Length == 4, "Exact snapshot count limit was rejected.");
    return Task.CompletedTask;
});

await Test("native collection oversized invalid and failed indexes fail closed", () =>
{
    foreach (var count in new[] { -1, 4097, int.MaxValue })
    {
        var invalid = new IndexOnlyList<int>(count, _ => throw new InvalidOperationException("Index must not be touched."));
        Reject(() => WindowsSoftwareUpdateBackend.Snapshot(invalid), "Invalid native Count was accepted.");
        Check(invalid.IndexReads == 0 && invalid.EnumerationAttempts == 0, "Invalid Count triggered allocation/access of native items.");
    }
    var failure = new IndexOnlyList<int>(3, index => index == 1 ? throw new IOException("Synthetic index failure") : index);
    Reject(() => WindowsSoftwareUpdateBackend.Snapshot(failure), "Native index failure returned partial evidence.");
    Check(failure.IndexReads == 2 && failure.EnumerationAttempts == 0, "Index failure did not stop native reads.");
    return Task.CompletedTask;
});

Console.WriteLine($"Windows portability tests: {scenarios - failures - skipped}/{scenarios - skipped} available scenarios, {checks} checks passed; {skipped} privilege-dependent scenarios skipped. No COM, registry changes, catalogs, or installers invoked.");
return failures == 0 ? 0 : 1;

internal sealed class Fixture : IDisposable
{
    private readonly string _parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "MetadataFixtures"));
    public string DirectoryPath { get; }
    public string MetadataPath => Path.Combine(DirectoryPath, WinGetMetadata.FileName);
    public Fixture() { DirectoryPath = Path.Combine(_parent, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(DirectoryPath); }
    public void Dispose()
    {
        var path = Path.GetFullPath(DirectoryPath);
        if (!path.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Fixture cleanup escaped its root.");
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
    public static void Junction(string path, string target)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"New-Item -ItemType Junction -Path '{path.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' -ErrorAction Stop | Out-Null");
        using var process = Process.Start(start)!;
        if (!process.WaitForExit(10000) || process.ExitCode != 0) throw new IOException("Could not create isolated junction fixture: " + process.StandardError.ReadToEnd());
    }
}

internal sealed class FailingStream : Stream
{
    private bool _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_read) throw new IOException("Synthetic resource read failure.");
        _read = true; Array.Fill(buffer, (byte)7, offset, Math.Min(count, 17)); return Math.Min(count, 17);
    }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class FixtureUnavailableException(string message) : Exception(message);

internal sealed class IndexOnlyList<T>(int count, Func<int, T> item) : IReadOnlyList<T>
{
    public int CountReads { get; private set; }
    public int IndexReads { get; private set; }
    public int EnumerationAttempts { get; private set; }
    public int Count { get { CountReads++; return count; } }
    public T this[int index] { get { IndexReads++; return item(index); } }
    public IEnumerator<T> GetEnumerator() { EnumerationAttempts++; throw new InvalidOperationException("Native generic enumerator is unavailable."); }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
