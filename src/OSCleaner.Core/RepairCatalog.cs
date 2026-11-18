namespace OSCleaner.Core;

/// <summary>Fixed Windows servicing operations. No command accepts caller-supplied switches.</summary>
public static class RepairCatalog
{
    // Microsoft documents CheckHealth as checking existing corruption flags, ScanHealth as a
    // scan, and RestoreHealth as an automatic repair. SFC verifyonly does not repair files.
    // https://learn.microsoft.com/windows-hardware/manufacture/desktop/dism-operating-system-package-servicing-command-line-options
    // https://learn.microsoft.com/windows-server/administration/windows-commands/sfc
    // /NoRestart suppresses restarts; /English improves interpretation but is not guaranteed
    // to translate every resource. Keep normal output: /Quiet would suppress diagnostic evidence.
    // https://learn.microsoft.com/windows-hardware/manufacture/desktop/dism-global-options-for-command-line-syntax
    private static readonly RepairCommand Check = Dism(RepairOperation.CheckComponentStore,
        "Quick component check", "/CheckHealth", false,
        "Checks previously recorded Windows component corruption flags. This is not a full scan and does not repair files.");

    private static readonly RepairCommand Scan = Dism(RepairOperation.ScanComponentStore,
        "Scan Windows component store", "/ScanHealth", false,
        "Scans the Windows component store for corruption without repairing files. This can take several minutes.");

    private static readonly RepairCommand Verify = new(RepairOperation.VerifySystemFiles,
        "Verify protected system files", "sfc.exe", Array.AsReadOnly(new[] { "/verifyonly" }), false,
        "Verifies protected Windows system files without repairing them. This can take several minutes.");

    private static readonly RepairCommand Restore = Dism(RepairOperation.RestoreComponentStore,
        "Repair Windows component store", "/RestoreHealth", true,
        "Repairs the Windows component store and may download repair files from Windows Update or configured repair sources. Windows may require a restart; this command does not restart it automatically.");

    private static readonly RepairCommand RepairFiles = new(RepairOperation.RepairSystemFiles,
        "Repair protected system files", "sfc.exe", Array.AsReadOnly(new[] { "/scannow" }), true,
        "Scans protected Windows system files and repairs them when possible using the component store. Some changes may require a restart.");

    public static RepairCommand Get(RepairOperation operation) => operation switch
    {
        RepairOperation.CheckComponentStore => Check,
        RepairOperation.ScanComponentStore => Scan,
        RepairOperation.VerifySystemFiles => Verify,
        RepairOperation.RestoreComponentStore => Restore,
        RepairOperation.RepairSystemFiles => RepairFiles,
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "This Windows repair operation is not supported.")
    };

    public static bool IsDiagnostic(RepairOperation operation) => !Get(operation).ChangesSystem;

    private static RepairCommand Dism(RepairOperation operation, string name, string action,
        bool changesSystem, string description) => new(operation, name, "dism.exe",
            Array.AsReadOnly(new[] { "/Online", "/Cleanup-Image", action, "/English", "/NoRestart" }),
            changesSystem, description);
}
