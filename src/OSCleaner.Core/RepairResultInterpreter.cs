using System.Globalization;
using System.Text.RegularExpressions;

namespace OSCleaner.Core;

/// <summary>
/// Interprets only complete, recognized English terminal messages. Process completion alone
/// does not establish health. The original exit code/output remain in RepairToolResult.
/// </summary>
public static class RepairResultInterpreter
{
    // CLI prose is not a structured health contract. DISM /English has documented exceptions,
    // while SFC has no documented language switch or health-outcome exit-code mapping.
    // https://learn.microsoft.com/windows-hardware/manufacture/desktop/dism-global-options-for-command-line-syntax
    // https://learn.microsoft.com/windows-server/administration/windows-commands/sfc
    // https://support.microsoft.com/windows/experience/backup-recovery/use-the-system-file-checker-tool-to-repair-missing-or-corrupted-system-files
    // CBS logs may say "repair" during verification; never infer repairs from those log words.
    // https://learn.microsoft.com/troubleshoot/windows-client/installing-updates-features-roles/analyze-sfc-program-log-file-entries
    private const RegexOptions MatchOptions = RegexOptions.Multiline | RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    public static RepairAssessment Assess(RepairToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!Enum.IsDefined(result.Operation))
            return new(RepairFinding.Failed, "The result refers to an unsupported Windows maintenance operation.");
        if (!string.IsNullOrWhiteSpace(result.StartError))
            return new(RepairFinding.Failed, "The Windows tool could not be started. Review the launch error; system health was not assessed.");
        if (result.ExitCode is null)
            return Review("The tool has no confirmed exit status. Its result is incomplete and system health has not been established.");

        // These are Win32 execution outcomes, not corruption categories. In particular, never
        // import MSI-specific success conventions or discard HRESULT bits from other exit codes.
        // https://learn.microsoft.com/windows/win32/debug/system-error-codes--1700-3999-
        if (result.ExitCode == 3010)
            return new(RepairFinding.RestartRequired,
                "Windows reported that a restart is required to complete the operation (3010). Restart when ready, then run diagnostics again; health has not been verified.");
        if (result.ExitCode != 0)
        {
            var detail = result.ExitCode switch
            {
                740 => "The operation requires administrator privileges.",
                1223 => "Windows reported that the operation was cancelled.",
                3017 => "Windows reported a failure that requires a restart to roll back changes.",
                _ => "The Windows tool returned an unsuccessful or unsupported exit status."
            };
            return new(RepairFinding.Failed, $"{detail} Exit code {FormatCode(result.ExitCode.Value)}. Review the output; this result does not establish system health.");
        }
        if (result.OutputTruncated)
            return Review("The captured output was truncated. Review the Windows logs or run the diagnostic again; no health conclusion was made.");
        if (string.IsNullOrWhiteSpace(result.Output))
            return Review("The tool exited without a diagnostic summary. System health has not been established.");
        if (result.Output.Contains('\0') || result.Output.Contains('\uFFFD'))
            return Review("The tool output could not be decoded reliably. Review the original Windows output; no health conclusion was made.");

        var output = result.Output.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        return result.Operation is RepairOperation.CheckComponentStore or RepairOperation.ScanComponentStore or RepairOperation.RestoreComponentStore
            ? AssessDism(result.Operation, output)
            : AssessSfc(result.Operation, output);
    }

    private static RepairAssessment AssessDism(RepairOperation operation, string output)
    {
        var healthy = HasStatement(output, "No component store corruption detected.");
        var repairable = HasStatement(output, "The component store is repairable.");
        var unrepairable = HasStatement(output, "The component store cannot be repaired.");
        var restored = HasStatement(output, "The restore operation completed successfully.");
        var explicitError = Regex.IsMatch(output, @"^[ \t]*Error[ \t]*:", MatchOptions);
        var restart = HasStatement(output, "A restart is required to complete the operation.");

        if (Count(healthy, repairable, unrepairable, restored, explicitError) > 1)
            return Review("The DISM output contains conflicting result messages. Review the complete output before taking another action.");
        if (explicitError)
            return new(RepairFinding.Failed, "DISM reported an error despite a zero exit code. Review the output; system health was not established.");
        if (restart)
            return new(RepairFinding.RestartRequired, "DISM reported a required restart. Restart when ready and run diagnostics again before drawing a health conclusion.");
        if (restored)
            return operation == RepairOperation.RestoreComponentStore
                ? new(RepairFinding.Repaired, "DISM reported that the component-store restore operation completed. Run diagnostics again to verify the result.")
                : Review("A diagnostic command returned a repair-completion message. The unexpected result needs review.");
        if (unrepairable)
            return new(RepairFinding.Unrepairable, "DISM reported component-store corruption that it cannot repair. Review Windows recovery options; an automatic repair will not be started.");
        if (repairable)
            return new(RepairFinding.IssuesFound, "DISM reported repairable component-store corruption. Review the separate repair action before making changes.");
        if (healthy)
            return operation == RepairOperation.CheckComponentStore
                ? new(RepairFinding.Healthy, "DISM reported no previously recorded component-store corruption flags. This quick check is not a full scan.")
                : new(RepairFinding.Healthy, "DISM reported no component-store corruption in this operation. This result does not assess all Windows system files or settings.");
        return Review("DISM completed, but its health summary was not recognized. The output may be localized or different on this Windows version; review it before taking action.");
    }

    private static RepairAssessment AssessSfc(RepairOperation operation, string output)
    {
        var healthy = HasStatement(output, "Windows Resource Protection did not find any integrity violations.");
        var violations = HasStatement(output, "Windows Resource Protection found integrity violations.");
        var repaired = HasStatement(output, "Windows Resource Protection found corrupt files and successfully repaired them.");
        var unresolved = HasStatement(output, "Windows Resource Protection found corrupt files but was unable to fix some of them.");
        var unableToRun = HasStatement(output, "Windows Resource Protection could not perform the requested operation.") ||
            HasStatement(output, "Windows Resource Protection could not start the repair service.");
        var pending = HasStatement(output, "There is a system repair pending which requires reboot to complete.") ||
            HasStatement(output, "There is a system repair pending which requires reboot to complete. Restart Windows and run sfc again.");
        var repairRestart = HasStatement(output, "The system file repair changes will take effect after the next reboot.");
        // DISM has an explicit Error: convention; SFC can also emit one while still
        // returning 0. Never treat that as repairable evidence.
        var explicitError = Regex.IsMatch(output, @"^[ \t]*Error[ \t]*:", MatchOptions);

        if (Count(healthy, violations, repaired, unresolved, unableToRun, pending, explicitError) > 1)
            return Review("The SFC output contains conflicting result messages. Review the complete output before taking another action.");
        if (explicitError)
            return new(RepairFinding.Failed, "SFC reported an error despite a zero exit code. Review the output; no file-integrity conclusion was made.");
        if (unableToRun)
            return new(RepairFinding.Failed, "SFC reported that it could not complete the requested operation. No file-integrity conclusion was made.");
        if (pending)
            return new(RepairFinding.RestartRequired, "SFC reported a pending system repair that requires a restart. Restart when ready, then run verification again.");
        if (repairRestart)
            return operation == RepairOperation.RepairSystemFiles && (repaired || unresolved)
                ? new(RepairFinding.RestartRequired, "SFC reported that repair changes require a restart. Restart when ready, then run verification again; some issues may remain.")
                : Review("SFC reported pending repair changes without a matching repair result. Review the output and restart guidance before continuing.");
        if (healthy)
            return new(RepairFinding.Healthy, "SFC reported no integrity violations in the protected system files it checked.");
        if (violations)
            return operation == RepairOperation.VerifySystemFiles
                ? new(RepairFinding.IssuesFound, "SFC verification reported integrity violations. Verification did not repair files; review the separate repair action.")
                : Review("SFC returned a verification-only result for a repair operation. Review the output to determine what completed.");
        if (repaired || unresolved)
        {
            if (operation != RepairOperation.RepairSystemFiles)
                return Review("A verification-only command returned a repair result. The unexpected output needs review.");
            return repaired
                ? new(RepairFinding.Repaired, "SFC reported that it repaired corrupt protected files. Run verification again to confirm their integrity.")
                : new(RepairFinding.IssuesFound, "SFC reported corrupt protected files that it could not fully repair. Review the Windows logs and component-store diagnostics before another repair.");
        }
        return Review("SFC completed, but its file-integrity summary was not recognized. The output may be localized or different on this Windows version; review it before taking action.");
    }

    private static bool HasStatement(string output, string statement)
    {
        // Match an entire terminal statement, allowing console line wrapping. Substring tests
        // could mistake a quoted example, a negated sentence, or a longer error for success.
        var words = statement.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
        var pattern = @"^[ \t]*" + string.Join(@"\s+", words) + @"[ \t]*$";
        return Regex.IsMatch(output, pattern, MatchOptions);
    }

    private static int Count(params bool[] values) => values.Count(value => value);
    private static RepairAssessment Review(string summary) => new(RepairFinding.NeedsReview, summary);
    private static string FormatCode(int code) => code.ToString(CultureInfo.InvariantCulture) +
        " (0x" + unchecked((uint)code).ToString("X8", CultureInfo.InvariantCulture) + ")";
}
