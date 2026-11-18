using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

/// <summary>
/// Read-only readiness inspection and the fixed Windows repair-tool boundary.
/// Once started, a Windows tool is allowed to finish; callbacks cannot cancel it.
/// </summary>
public sealed class WindowsSystemRepairHost : ISystemRepairHost
{
    private const int MaximumStreamBytes = 4 * 1024 * 1024;
    private const string RepairMutexName = @"Global\OSCleaner.SystemRepair.v1";
    private const string ComponentServicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\";
    private static readonly string[] PendingRestartKeys =
    [
        ComponentServicing + "RebootPending",
        ComponentServicing + "RebootInProgress",
        ComponentServicing + "PackagesPending",
        ComponentServicing + "SessionsPending",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"
    ];

    public SystemRepairReadiness Inspect()
    {
        var notices = new List<string>();
        var version = RuntimeInformation.OSDescription;
        if (!OperatingSystem.IsWindows())
            return new(false, null, null, version, ["Windows repair tools are available on Windows only."], DateTime.UtcNow);

        var elevated = false;
        try { elevated = ReadElevation(); }
        catch (Exception error) { notices.Add("Administrator token status could not be read: " + error.Message); }
        if (RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            notices.Add("Repair execution requires native x64 Windows and the x64 ForgeSweeper executable.");

        long? freeBytes = null;
        try { freeBytes = new DriveInfo(Path.GetPathRoot(GetTrustedSystemDirectory())!).AvailableFreeSpace; }
        catch (Exception error) { notices.Add("System-drive free space could not be read: " + error.Message); }

        var restartPending = ReadRestartPending(notices);
        notices.Add("Readiness checks cover common restart indicators and available space; they are not a complete assessment of Windows health.");
        return new(elevated, restartPending, freeBytes, version, notices.AsReadOnly(), DateTime.UtcNow);
    }

    public Task<RepairToolResult> ExecuteAsync(RepairOperation operation, IProgress<RepairProgress>? progress = null)
    {
        // A Mutex belongs to its acquiring OS thread. The entire ownership period
        // stays in this synchronous worker, including the process wait and release.
        return Task.Run(() => Execute(operation, progress));
    }

    public Task<RepairToolResult> ExecuteReviewedAsync(RepairOperation operation, Action beforeLaunch, IProgress<RepairProgress>? progress = null) =>
        Task.Run(() => Execute(operation, progress, beforeLaunch));

    private static RepairToolResult Execute(RepairOperation operation, IProgress<RepairProgress>? progress, Action? beforeLaunch = null)
    {
        var startedUtc = DateTime.UtcNow;
        Mutex? mutex = null;
        Process? process = null;
        var ownsMutex = false;
        var launched = false;
        try
        {
            var command = RepairCatalog.Get(operation);
            if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64 ||
                RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("Repair execution requires native x64 Windows and the x64 ForgeSweeper executable.");
            if (!ReadElevation())
                throw new UnauthorizedAccessException("Open ForgeSweeper as administrator before running Windows diagnostics or repairs.");

            mutex = new Mutex(false, RepairMutexName);
            try { ownsMutex = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex) throw new InvalidOperationException("Another ForgeSweeper instance is already running a Windows repair tool.");

            // A previous owner can disappear while its Windows child keeps running.
            // An abandoned mutex therefore never bypasses this independent check.
            AssertNoRepairToolRunning();
            var systemDirectory = GetTrustedSystemDirectory();
            if (command.Operation != operation ||
                !(string.Equals(command.FileName, "dism.exe", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(command.FileName, "sfc.exe", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The requested Windows repair command is not supported.");
            var executable = Path.Combine(systemDirectory, command.FileName);
            if (!File.Exists(executable)) throw new FileNotFoundException("The Windows repair executable is missing.", executable);
            if (PathSafety.HasReparseAncestor(executable))
                throw new IOException("Windows repair paths containing symbolic links or junctions are not supported.");
            var attributes = File.GetAttributes(executable);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("The Windows repair executable is not a regular file.");

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = systemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in command.Arguments) startInfo.ArgumentList.Add(argument);
            process = new Process { StartInfo = startInfo };
            AssertLaunchReadiness(command, systemDirectory);
            AssertNoRepairToolRunning();
            beforeLaunch?.Invoke(); // Last boundary; never cancel a child already started.
            string? restoreNote = null;
            if (command.ChangesSystem)
            {
                ReportSafely(progress, new(operation, "Creating a Windows system restore point…"));
                var restoreError = new WindowsSystemRestore().TryCreate("ForgeSweeper: " + command.Name);
                restoreNote = restoreError is null
                    ? "A Windows system restore point was created before this operation."
                    : "A system restore point could not be created: " + restoreError + " The repair may not be reversible.";
            }
            if (!process.Start()) throw new InvalidOperationException("Windows did not start the repair tool.");
            launched = true;

            // No exception after a successful launch is treated as a start failure.
            // Capture failures are recorded while the child is still awaited.
            return CompleteStartedProcess(process, command, startedUtc, progress, restoreNote);
        }
        catch (Exception error)
        {
            if (launched)
            {
                // This also covers unexpected output-decoding or reporting errors.
                // Never release serialization or label them launch failures while
                // a successfully started Windows repair might still be active.
                WaitForNativeCompletion(process!.SafeHandle);
                int? exitCode = GetExitCodeProcess(process.SafeHandle, out var code) ? unchecked((int)code) : null;
                return new(operation, startedUtc, DateTime.UtcNow, exitCode,
                    "The Windows tool finished, but its complete output could not be collected: " + error.Message, true);
            }
            return new(operation, startedUtc, DateTime.UtcNow, null, "", StartError: error.Message);
        }
        finally
        {
            process?.Dispose();
            if (ownsMutex)
            {
                try { mutex!.ReleaseMutex(); }
                catch (ApplicationException) { }
            }
            mutex?.Dispose();
        }
    }

    private static RepairToolResult CompleteStartedProcess(Process process, RepairCommand command,
        DateTime startedUtc, IProgress<RepairProgress>? progress, string? restoreNote)
    {
        var notes = new List<string>();
        var stdout = CaptureStreamAsync(process.StandardOutput.BaseStream);
        var stderr = CaptureStreamAsync(process.StandardError.BaseStream);
        ReportSafely(progress, new(command.Operation, command.Name + " is running. Windows will be allowed to finish."));

        int? exitCode = null;
        try
        {
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception error)
        {
            // Preserve ownership of the active child even if the managed wait
            // fails. The safe handle is owned by this Process, never by callers.
            notes.Add("The managed process wait reported an error: " + error.Message);
            WaitForNativeCompletion(process.SafeHandle);
            if (GetExitCodeProcess(process.SafeHandle, out var code)) exitCode = unchecked((int)code);
        }

        var output = stdout.GetAwaiter().GetResult();
        var errorOutput = stderr.GetAwaiter().GetResult();
        if (output.Error is not null) notes.Add("Standard output could not be captured completely: " + output.Error);
        if (errorOutput.Error is not null) notes.Add("Standard error could not be captured completely: " + errorOutput.Error);
        var oemCodePage = (int)GetOEMCP();
        var isSfc = string.Equals(command.FileName, "sfc.exe", StringComparison.OrdinalIgnoreCase);
        var text = DecodeOutput(output.Bytes, isSfc, oemCodePage);
        var errorText = DecodeOutput(errorOutput.Bytes, false, oemCodePage);
        if (errorText.Length > 0) text += (text.Length == 0 ? "" : Environment.NewLine) + "[Standard error]" + Environment.NewLine + errorText;
        if (notes.Count > 0) text += Environment.NewLine + "[Capture notes]" + Environment.NewLine + string.Join(Environment.NewLine, notes);
        if (restoreNote is not null) text += Environment.NewLine + "[Restore point]" + Environment.NewLine + restoreNote;
        ReportSafely(progress, new(command.Operation, command.Name + " finished."));
        return new(command.Operation, startedUtc, DateTime.UtcNow, exitCode, text,
            output.Truncated || errorOutput.Truncated || notes.Count > 0);
    }

    private static void WaitForNativeCompletion(SafeProcessHandle process)
    {
        // There is deliberately no timeout, cancellation, or TerminateProcess.
        // If Windows cannot wait on the handle, continue checking rather than
        // returning and presenting a still-running repair as completed.
        while (true)
        {
            if (WaitForSingleObject(process, uint.MaxValue) == 0) return;
            if (GetExitCodeProcess(process, out var code) && code != 259) return;
            Thread.Sleep(250);
        }
    }

    private static async Task<CapturedStream> CaptureStreamAsync(Stream stream)
    {
        using var retained = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0) break;
                var keep = Math.Min(read, MaximumStreamBytes - (int)retained.Length);
                if (keep > 0) retained.Write(buffer, 0, keep);
                if (keep != read) truncated = true;
                // Continue draining after the limit so a full pipe cannot block
                // DISM/SFC while the worker waits for it to finish.
            }
            return new(retained.ToArray(), truncated, null);
        }
        catch (Exception error)
        {
            try { stream.Dispose(); } catch { }
            return new(retained.ToArray(), true, error.Message);
        }
    }

    /// <summary>Byte decoding is separate so tests need not launch Windows tools.</summary>
    internal static string DecodeOutput(byte[] bytes, bool preferUtf16, int oemCodePage)
    {
        if (bytes.Length == 0) return "";
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) return new UTF32Encoding(true, false).GetString(bytes, 4, bytes.Length - 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        var sampleLength = Math.Min(bytes.Length, 4096);
        var evenZeroes = 0;
        var oddZeroes = 0;
        var plainAscii = true;
        for (var i = 0; i < sampleLength; i++)
        {
            if (bytes[i] == 0) { if ((i & 1) == 0) evenZeroes++; else oddZeroes++; }
            if (bytes[i] == 0 || bytes[i] > 0x7f) plainAscii = false;
        }
        if (sampleLength >= 4 && oddZeroes > sampleLength / 8 && oddZeroes > evenZeroes * 2)
            return Encoding.Unicode.GetString(bytes);
        if (sampleLength >= 4 && evenZeroes > sampleLength / 8 && evenZeroes > oddZeroes * 2)
            return Encoding.BigEndianUnicode.GetString(bytes);
        if (preferUtf16 && !plainAscii) return Encoding.Unicode.GetString(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try { return Encoding.GetEncoding(oemCodePage).GetString(bytes); }
            catch (ArgumentException) { return Encoding.UTF8.GetString(bytes); }
        }
    }

    private static bool ReadElevation()
    {
        if (!OpenProcessToken(new IntPtr(-1), 0x0008, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            if (!GetTokenInformation(token, 20, out var elevated, sizeof(int), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return elevated != 0;
        }
    }

    private static bool? ReadRestartPending(List<string> notices)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var pending = false;
        var unknown = false;
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            foreach (var path in PendingRestartKeys)
            {
                try { using var key = machine.OpenSubKey(path, false); pending |= key is not null; }
                catch (Exception error) { unknown = true; notices.Add("A restart indicator could not be read (" + path + "): " + error.Message); }
            }
            try
            {
                using var session = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager", false);
                if (session is null) throw new IOException("The Session Manager registry key is unavailable.");
                var value = session.GetValue("PendingFileRenameOperations", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is string[] operations) pending |= operations.Any(operation => !string.IsNullOrWhiteSpace(operation));
                else if (value is not null) throw new IOException("PendingFileRenameOperations has an unexpected registry value type.");
            }
            catch (Exception error) { unknown = true; notices.Add("Pending file-renames could not be checked: " + error.Message); }
        }
        catch (Exception error) { unknown = true; notices.Add("Restart indicators could not be read: " + error.Message); }
        return pending ? true : unknown ? null : false;
    }

    private static string GetTrustedSystemDirectory()
    {
        var buffer = new StringBuilder(32768);
        var length = GetSystemDirectory(buffer, (uint)buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not provide its system directory.");
        var path = PathSafety.Normalize(buffer.ToString());
        if (!string.Equals(Path.GetFileName(path), "System32", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(path) || PathSafety.HasReparseAncestor(path))
            throw new IOException("A standard, unlinked Windows System32 directory is required.");
        return path;
    }

    private static void AssertLaunchReadiness(RepairCommand command, string systemDirectory)
    {
        var notices = new List<string>();
        var restartPending = ReadRestartPending(notices);
        if (restartPending == true)
            throw new InvalidOperationException("Windows reports a pending restart. Restart Windows yourself before running diagnostics or repairs.");
        if (!command.ChangesSystem) return;
        if (restartPending is null)
            throw new InvalidOperationException("Restart status could not be verified. Repair was not started. " + string.Join(" ", notices));
        var freeBytes = new DriveInfo(Path.GetPathRoot(systemDirectory)!).AvailableFreeSpace;
        if (freeBytes < SystemRepairEngine.MinimumRepairFreeBytes)
            throw new InvalidOperationException("At least 2 GiB of available space on the Windows system drive is required before starting a repair.");
    }

    private static void AssertNoRepairToolRunning()
    {
        foreach (var name in new[] { "dism", "dismhost", "sfc", "trustedinstaller", "tiworker" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch (Exception error) { throw new InvalidOperationException("Windows repair-process activity could not be checked.", error); }
            try
            {
                foreach (var process in processes)
                {
                    bool exited;
                    try { exited = process.HasExited; }
                    catch (Exception error) { throw new InvalidOperationException("A Windows repair process could not be inspected. Wait for other repair work to finish.", error); }
                    if (!exited) throw new InvalidOperationException("A DISM or SFC process is already running. Wait for it to finish before starting another operation.");
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    private static void ReportSafely(IProgress<RepairProgress>? progress, RepairProgress value)
    {
        try { progress?.Report(value); } catch { /* Presentation failures must never interrupt Windows servicing. */ }
    }

    private sealed record CapturedStream(byte[] Bytes, bool Truncated, string? Error);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int information, int length, out int returnedLength);
    [DllImport("kernel32.dll", EntryPoint = "GetSystemDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetSystemDirectory(StringBuilder buffer, uint size);
    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
