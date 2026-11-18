using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace OSCleaner.Core;

/// <summary>
/// A conservative source-provenance boundary, not a Windows policy resolver.
/// Configured or uncertain routing stays with Windows/the managing organization.
/// </summary>
internal static class WindowsDriverSourcePolicy
{
    private const string PolicyRoot = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string MdmRoot = @"SOFTWARE\Microsoft\PolicyManager\current\device\Update";
    private const string ResolvedRoot = @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\PolicyState";
    private const string RoutingGuidance = "Driver installation remains blocked in ForgeSweeper because the effective driver source cannot be established from this state. Review driver updates in Windows Update > Advanced options > Optional updates, or use your organization's update workflow. ForgeSweeper did not change Windows Update settings.";
    private static readonly string[] Flags =
    ["UseUpdateClassPolicySource", "IsWUfBConfigured", "IsWUfBDualScanActive", "IsDeferralIsActive"];
    private static readonly string[] Categories =
    ["SetPolicyDrivenUpdateSourceForDriverUpdates", "SetPolicyDrivenUpdateSourceForFeatureUpdates",
     "SetPolicyDrivenUpdateSourceForQualityUpdates", "SetPolicyDrivenUpdateSourceForOtherUpdates"];
    private static readonly string[] RequiredKeys =
        ["GroupPolicy", "GroupPolicyAU", "MdmUpdate", "Resolved", "UnknownRouting", .. Flags, .. Categories];

    // IsDefaultAUService is insufficient when category/Intune policies apply. We deliberately
    // do not infer arbitration or treat an undocumented category value as "not configured".
    // https://learn.microsoft.com/intune/configmgr/sum/deploy-use/integrate-windows-update-client-policies#troubleshoot
    // https://learn.microsoft.com/windows/deployment/update/wufb-wsus
    [SupportedOSPlatform("windows")]
    internal static string Read()
    {
        try
        {
            var first = Capture();
            var fingerprint = Evaluate(first);
            // A policy refresh while reading must not produce a mixed source snapshot.
            if (!string.Equals(fingerprint, Evaluate(Capture()), StringComparison.Ordinal))
                throw new InvalidOperationException("Windows Update routing changed while it was being read. Check again.");
            return fingerprint;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("Windows Update source policy could not be read completely. Driver installation is blocked. " + error.Message, error);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyDictionary<string, string> Capture()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        state["GroupPolicy"] = Configuration(machine, PolicyRoot, allowAuChild: true);
        state["GroupPolicyAU"] = Configuration(machine, PolicyRoot + @"\AU");
        state["MdmUpdate"] = Configuration(machine, MdmRoot);
        using var resolved = machine.OpenSubKey(ResolvedRoot, writable: false);
        state["Resolved"] = resolved is null ? "absent" : "present";
        var names = resolved?.GetValueNames() ?? [];
        // Ignore unrelated PolicyState fields, but fail closed on a new update-category route.
        state["UnknownRouting"] = names.Any(name => name.StartsWith("SetPolicyDrivenUpdateSourceFor", StringComparison.OrdinalIgnoreCase) &&
            !Categories.Contains(name, StringComparer.OrdinalIgnoreCase)) ? "present" : "absent";
        foreach (var name in Flags.Concat(Categories))
        {
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) { state[name] = "absent"; continue; }
            state[name] = ReadResolvedValue(resolved!, name);
        }
        return state;
    }

    [SupportedOSPlatform("windows")]
    private static string ReadResolvedValue(RegistryKey key, string name)
    {
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        // A disappeared value, unexpected type, or unknown numeric value must not
        // become absence. Preserve bounded type/value evidence for diagnostics.
        if (value is null) return "invalid:missing-value";
        var kind = key.GetValueKind(name);
        if (value is int number && kind == RegistryValueKind.DWord)
            return "dword:" + number.ToString(CultureInfo.InvariantCulture);
        var type = kind switch
        {
            RegistryValueKind.String => "REG_SZ", RegistryValueKind.ExpandString => "REG_EXPAND_SZ",
            RegistryValueKind.MultiString => "REG_MULTI_SZ", RegistryValueKind.QWord => "REG_QWORD",
            RegistryValueKind.Binary => "REG_BINARY", RegistryValueKind.DWord => "REG_DWORD",
            RegistryValueKind.None => "REG_NONE", _ => "unknown registry type"
        };
        var evidence = value switch
        {
            string text => "\"" + Bounded(text) + "\"",
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            byte[] binary => "0x" + Convert.ToHexString(binary.AsSpan(0, Math.Min(16, binary.Length))) + (binary.Length > 16 ? "..." : ""),
            string[] texts => string.Join(", ", texts.Take(3).Select(text => "\"" + Bounded(text) + "\"")) + (texts.Length > 3 ? "..." : ""),
            _ => "unreadable value"
        };
        return "invalid:" + type + ":" + evidence;
    }

    [SupportedOSPlatform("windows")]
    private static string Configuration(RegistryKey machine, string path, bool allowAuChild = false)
    {
        using var key = machine.OpenSubKey(path, writable: false);
        if (key is null) return "absent";
        if (key.GetValueNames().Length != 0 || key.GetSubKeyNames().Any(name => !allowAuChild ||
            !string.Equals(name, "AU", StringComparison.OrdinalIgnoreCase))) return "configured";
        return "empty";
    }

    // Deterministic fixture boundary: no registry or COM calls. Only known-clear, unmanaged
    // policy evidence is accepted; key absence is distinct from an unreadable or missing field.
    internal static string Evaluate(IReadOnlyDictionary<string, string> state)
    {
        if (state is null || state.Count != RequiredKeys.Length || RequiredKeys.Any(key => !state.ContainsKey(key)))
            throw new InvalidOperationException("Windows Update source policy is incomplete or unfamiliar. Driver installation is blocked.");
        foreach (var name in new[] { "GroupPolicy", "GroupPolicyAU", "MdmUpdate" })
            if (state[name] is not ("absent" or "empty"))
                throw new InvalidOperationException($"Windows Update policy at {name} is configured or unreadable. Use Windows or your organization's driver workflow; ForgeSweeper cannot prove the effective driver source.");
        if (state["Resolved"] is not ("absent" or "present") || state["UnknownRouting"] != "absent")
            throw new InvalidOperationException("Windows Update has unreadable or unfamiliar resolved routing. Driver installation is blocked.");
        foreach (var name in Flags)
            if (state[name] is not ("absent" or "dword:0"))
                throw new InvalidOperationException($"Windows Update routing flag {name} = {Describe(state[name])} at HKLM\\{ResolvedRoot} is outside ForgeSweeper's supported clear policy state. " +
                    $"Resolved driver category: {Categories[0]} = {Describe(state[Categories[0]])}. " + RoutingGuidance);
        foreach (var name in Categories)
            if (state[name] != "absent")
                throw new InvalidOperationException($"Windows Update category routing {name} = {Describe(state[name])} at HKLM\\{ResolvedRoot} is configured or unrecognized. " + RoutingGuidance);
        if (state["Resolved"] == "absent" && Flags.Concat(Categories).Any(name => state[name] != "absent"))
            throw new InvalidOperationException("Windows Update source policy contains inconsistent key/value evidence. Check again.");
        var material = "unmanaged-driver-source-policy-v1\n" + string.Join("\n", RequiredKeys.Select(key => key + "=" + state[key]));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static string Describe(string? value)
    {
        if (value is null) return "unreadable value";
        if (value == "absent") return "not present";
        if (value.StartsWith("dword:", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            var unsigned = unchecked((uint)number);
            return $"REG_DWORD {unsigned.ToString(CultureInfo.InvariantCulture)} (0x{unsigned:X8})";
        }
        if (value.StartsWith("invalid:", StringComparison.Ordinal)) return Bounded(value[8..].Replace(':', ' '));
        return "unrecognized evidence (" + Bounded(value) + ")";
    }

    private static string Bounded(string value) =>
        new(value.Take(160).Select(character => char.IsControl(character) ? ' ' : character).ToArray());

    internal static string BindSource(string serviceMaterial, bool managed, string policyFingerprint)
    {
        if (managed)
            throw new InvalidOperationException("The default Windows Update service is managed. ForgeSweeper cannot establish per-category driver authority; use Windows or your organization's driver workflow.");
        if (string.IsNullOrWhiteSpace(serviceMaterial) || policyFingerprint is null || policyFingerprint.Length != 64 || !policyFingerprint.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The unmanaged driver source has incomplete policy evidence. Driver installation is blocked.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serviceMaterial + "\npolicy:" + policyFingerprint)));
    }
}
