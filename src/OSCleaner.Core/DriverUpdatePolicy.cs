using System.Text.RegularExpressions;

namespace OSCleaner.Core;

/// <summary>Conservative eligibility for device changes; all other offers remain visible for review.</summary>
public static class DriverUpdatePolicy
{
    // Deliberately excludes storage, network, display, input, firmware, system,
    // security, extension and software-component classes from automated changes.
    private static readonly HashSet<Guid> PeripheralClasses =
    [
        new("4d36e979-e325-11ce-bfc1-08002be10318"), // Printer
        new("6bdd1fc6-810f-11d0-bec7-08002be2092f"), // Image
        new("4d36e96c-e325-11ce-bfc1-08002be10318"), // Media
        new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974"), // Bluetooth
        new("4d36e978-e325-11ce-bfc1-08002be10318"), // Ports
        new("88bae032-5a81-49f0-bc3d-a4ff138216d6")  // USBDevice, not USB host controllers
    ];

    public static string? GetBlockReason(DriverDevice device) => GetBlockReason(device, requireStarted: true);
    public static string? GetRollbackBlockReason(DriverDevice device) => GetBlockReason(device, requireStarted: false);

    private static string? GetBlockReason(DriverDevice device, bool requireStarted)
    {
        if (!device.MetadataComplete || string.IsNullOrWhiteSpace(device.InstanceId) ||
            string.IsNullOrWhiteSpace(device.Version) || string.IsNullOrWhiteSpace(device.Provider) ||
            string.IsNullOrWhiteSpace(device.DriverDate) || device.HardwareIds.Count == 0)
            return "Installed-device identity is incomplete. Use Windows or the device manufacturer for this device.";
        if (!Guid.TryParse(device.ClassGuid, out var classId) || !PeripheralClasses.Contains(classId))
            return "This device class requires Windows or manufacturer-managed installation. ForgeSweeper limits changes to supported peripherals.";
        if (requireStarted && !device.IsStarted) return "The device is not in a known, started state. Resolve its device status first.";
        if (!IsOemInf(device.InfName)) return "A recoverable third-party OEM driver package is required; inbox or unknown drivers are not changed.";
        if (string.IsNullOrWhiteSpace(device.ServiceName) || device.ServiceStart != 3 || device.HasBootFlags != false)
            return "Boot, system-start, or uncertain driver-service configuration is excluded.";
        if (device.HasFilters != false) return "Filtered or uncertain device stacks are excluded from automatic driver changes.";
        return null;
    }

    public static bool IsOemInf(string name) => name is not null && Regex.IsMatch(name, @"\Aoem[0-9]+\.inf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static DriverCandidate Evaluate(DriverOffer offer, DriverInventory inventory, bool searchComplete)
    {
        DriverCandidate Block(string reason, DriverDevice? device = null) => new(offer, device, false, reason);
        if (!searchComplete || !inventory.Complete) return Block("Search or device inventory was incomplete. Check again before installing.");
        if (!offer.MetadataComplete || !Guid.TryParseExact(offer.UpdateId, "D", out var updateId) || updateId == Guid.Empty || offer.Revision < 0 ||
            string.IsNullOrWhiteSpace(offer.SourceIdentity) || string.IsNullOrWhiteSpace(offer.Title) ||
            string.IsNullOrWhiteSpace(offer.Provider) || string.IsNullOrWhiteSpace(offer.DriverDate))
            return Block("The update's identity, source or driver metadata could not be verified.");
        if (offer.HasBundledUpdates) return Block("Bundled updates are not installed by this workflow.");
        if (offer.RequiresInteraction) return Block("This update requires an interactive installer. Use Windows Update instead.");
        if (offer.Entries.Count != 1 || string.IsNullOrWhiteSpace(offer.Entries[0].HardwareId))
            return Block("The update does not identify exactly one applicable device entry.");
        var entry = offer.Entries[0];
        var matches = inventory.Devices.Where(d => d.HardwareIds.Concat(d.CompatibleIds)
            .Any(id => Equal(id, entry.HardwareId))).ToArray();
        if (matches.Length != 1) return Block(matches.Length == 0
            ? "No unique present device matches this update." : "This update matches multiple present devices; use Windows Update.");
        var device = matches[0];
        if (string.IsNullOrWhiteSpace(entry.ClassName) || !Equal(entry.ClassName, device.ClassName))
            return Block("The update's device class could not be matched to the installed device.", device);
        if (!offer.EulaAccepted && string.IsNullOrWhiteSpace(offer.EulaText))
            return Block("The update's license terms could not be read.", device);
        var reason = GetBlockReason(device);
        return new(offer, device, reason is null, reason ?? "Eligible for individual review. A verified recovery export is required before installation.");
    }

    public static bool SameDevice(DriverDevice a, DriverDevice b) =>
        Equal(a.InstanceId, b.InstanceId) && Equal(a.ClassGuid, b.ClassGuid) && Equal(a.ClassName, b.ClassName) &&
        Equal(a.InfName, b.InfName) && Equal(a.Version, b.Version) && Equal(a.Provider, b.Provider) &&
        Equal(a.DriverDate, b.DriverDate) && Equal(a.ServiceName, b.ServiceName) &&
        a.ServiceStart == b.ServiceStart && a.HasBootFlags == b.HasBootFlags && a.HasFilters == b.HasFilters &&
        a.IsStarted == b.IsStarted && a.MetadataComplete == b.MetadataComplete &&
        SameIds(a.HardwareIds, b.HardwareIds) && SameIds(a.CompatibleIds, b.CompatibleIds);

    public static bool SameDriverBinding(DriverDevice a, DriverDevice b) =>
        Equal(a.InfName, b.InfName) && Equal(a.Version, b.Version) && Equal(a.Provider, b.Provider) && Equal(a.DriverDate, b.DriverDate);

    public static bool VerifiedChangedBinding(DriverDevice before, DriverDevice? after) => after is not null &&
        after.MetadataComplete && after.IsStarted && Equal(before.InstanceId, after.InstanceId) &&
        Equal(before.ClassGuid, after.ClassGuid) && !SameDriverBinding(before, after);

    public static bool SameOffer(DriverOffer a, DriverOffer b) =>
        Equal(a.UpdateId, b.UpdateId) && a.Revision == b.Revision && a.Title == b.Title &&
        Equal(a.Provider, b.Provider) && Equal(a.DriverDate, b.DriverDate) && a.SourceIdentity == b.SourceIdentity &&
        a.HasBundledUpdates == b.HasBundledUpdates && a.RequiresInteraction == b.RequiresInteraction &&
        a.MetadataComplete == b.MetadataComplete && a.EulaText == b.EulaText && a.Entries.SequenceEqual(b.Entries);
        // EulaAccepted can become true after explicit review; it is not package identity.

    private static bool SameIds(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(b.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
