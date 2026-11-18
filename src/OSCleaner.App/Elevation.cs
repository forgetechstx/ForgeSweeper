using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OSCleaner.Core;

namespace OSCleaner.App;

/// <summary>
/// Verifies the running executable before a UAC elevation. The image is opened without
/// write or delete sharing and held until the elevated child has started, so the file
/// that was verified is the file that is executed, and an unsigned portable build is
/// called out before the user approves elevation.
/// </summary>
internal sealed class Elevation : IDisposable
{
    private const uint ReadData = 1, ReadAttributes = 0x80, ShareRead = 1, OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private static byte[]? _startupHash;

    private readonly FileStream _image;

    private Elevation(FileStream image, string executable, string? unsignedWarning)
    {
        _image = image;
        Executable = executable;
        UnsignedWarning = unsignedWarning;
    }

    public string Executable { get; }
    public string? UnsignedWarning { get; }

    /// <summary>Records the running image identity. Call once, during startup.</summary>
    public static void CaptureStartupImage()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !PathSafety.TryNormalize(path, out var normalized)) return;
        try
        {
            using var image = OpenVerified(normalized);
            _startupHash = SHA256.HashData(image);
        }
        catch { _startupHash = null; }
    }

    public static Elevation Prepare()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path) || !Path.GetFileName(path).Equals("ForgeSweeper.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use the portable ForgeSweeper.exe build to open an administrator workspace.");
        if (!PathSafety.TryNormalize(path, out var normalized))
            throw new InvalidOperationException("Administrator workspaces require a local copy of ForgeSweeper.exe.");
        if (PathSafety.HasReparseAncestor(normalized))
            throw new InvalidOperationException("Administrator workspaces cannot be opened through a symbolic link or junction.");
        if (_startupHash is null)
            throw new InvalidOperationException("The running executable could not be verified. Restart ForgeSweeper from a local folder before opening an administrator workspace.");

        var image = OpenVerified(normalized);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(image), _startupHash))
                throw new InvalidOperationException("The ForgeSweeper executable changed after it started. Restart it from a trusted copy before opening an administrator workspace.");
            image.Position = 0;
            var warning = IsTrustedSignature(normalized) ? null :
                "This ForgeSweeper build is not signed by a trusted publisher.\n\n" +
                "Only continue if you trust the folder you launched it from:\n" +
                Path.GetDirectoryName(normalized) +
                "\n\nAny process that can write that folder could replace the program and inherit administrator access.";
            return new Elevation(image, normalized, warning);
        }
        catch { image.Dispose(); throw; }
    }

    public Process? Start(string arguments, string workingDirectory) =>
        Process.Start(new ProcessStartInfo(Executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = arguments,
            WorkingDirectory = workingDirectory
        });

    public void Dispose() => _image.Dispose();

    private static FileStream OpenVerified(string path)
    {
        var handle = CreateFile(path, ReadData | ReadAttributes, ShareRead, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "The running ForgeSweeper.exe could not be opened for verification.");
        }
        try
        {
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
                throw new IOException("The running executable's location could not be verified.");
            var resolved = buffer.ToString();
            if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
            if (!PathSafety.Comparer.Equals(PathSafety.Normalize(resolved), path))
                throw new IOException("The running executable resolves to a different path.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Full Authenticode chain validation through WinVerifyTrust. A self-signed
    /// or untrusted certificate is treated as unsigned, just like a missing signature.</summary>
    private static bool IsTrustedSignature(string path)
    {
        var fileInfo = new WinTrustFileInfo
        {
            Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            FilePath = path,
            FileHandle = IntPtr.Zero,
            KnownSubject = IntPtr.Zero
        };
        var data = new WinTrustData
        {
            Size = (uint)Marshal.SizeOf<WinTrustData>(),
            UiChoice = 2,            // WTD_UI_NONE
            RevocationChecks = 0,    // WTD_REVOKE_NONE
            UnionChoice = 1,         // WTD_CHOICE_FILE
            StateAction = 0,         // WTD_STATEACTION_IGNORE
            ProvFlags = 0x00000010   // WTD_REVOCATION_CHECK_NONE
        };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var dataPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePointer, false);
            data.File = filePointer;
            Marshal.StructureToPtr(data, dataPointer, false);
            var action = WinTrustAction;
            return WinVerifyTrust(IntPtr.Zero, ref action, dataPointer) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(filePointer);
            Marshal.FreeHGlobal(dataPointer);
        }
    }

    private static readonly Guid WinTrustAction = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        [MarshalAs(UnmanagedType.LPWStr)] public string UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
