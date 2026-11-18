using System.Text.Json;

namespace OSCleaner.Core;

public static class SoftwareUpdatePolicy
{
    public const long MinimumFreeBytes = 2L * 1024 * 1024 * 1024;
    public static string? GetBlockReason(SoftwareUpdateOffer offer)
    {
        if (!offer.MetadataComplete || !string.IsNullOrEmpty(offer.BlockReason))
            return string.IsNullOrEmpty(offer.BlockReason) ? "Required package metadata is incomplete." : offer.BlockReason;
        if (!offer.UpdateAvailable || !offer.IsNewer) return "A newer, applicable, unpinned update was not confirmed.";
        if (!offer.IdentityVerified) return "The installed application's product identity could not be matched uniquely.";
        var source = offer.Source;
        if (source is null || source.Id != "Microsoft.Winget.Source_8wekyb3d8bbwe" || source.Name != "winget" ||
            source.Type != "Microsoft.PreIndexed.Package" || source.Argument != "https://cdn.winget.microsoft.com/cache" ||
            source.Origin != "Predefined" || source.TrustLevel != "Trusted" || source.Explicit)
            return "Only the existing, trusted default Windows Package Manager community source is supported.";
        if (!Text(offer.PackageId, 256) || !Text(offer.Name, 512) || !Text(offer.Publisher, 512) ||
            !KnownVersion(offer.AvailableVersion) || offer.Channel is null || offer.Channel.Length > 256)
            return "Package identity, publisher or version is missing or unsupported.";
        var installed = offer.Installed;
        if (installed is null || !Text(installed.PackageId, 512) || !KnownVersion(installed.Version) ||
            installed.Version == offer.AvailableVersion || !Text(installed.Publisher, 512) ||
            !Identifiers(installed.ProductCodes) || !Identifiers(installed.PackageFamilyNames) ||
            installed.ProductCodes.Count + installed.PackageFamilyNames.Count == 0)
            return "The installed package identity or version is incomplete.";
        // A package identity that changes hands in the community catalog keeps the same
        // id and product codes, so compare the vendor as well.
        if (!SamePublisher(offer.Publisher, installed.Publisher))
            return "The offered publisher differs from the installed application's publisher. Review the change before updating.";
        var installer = offer.Installer;
        if (installer is null || installer.RequiresAuthentication ||
            installer.Type is not ("Msi" or "Wix" or "Exe" or "Inno" or "Nullsoft" or "Burn" or "Msix") ||
            installer.Type != installed.InstallerType ||
            installer.NestedType is not ("Unknown" or "") ||
            installer.Architecture is not ("X64" or "X86" or "Arm64" or "Arm" or "Neutral") ||
            installer.Scope is not ("User" or "System") || installer.Scope != installed.Scope)
            return "Installer type, architecture, authentication or installation scope is unsupported or uncertain.";
        if (offer.Agreements is null || offer.Agreements.Count > 100 || offer.Agreements.Any(a => a is null ||
            a.Label is null || a.Text is null || a.Url is null || a.Label.Length > 4096 || a.Text.Length > 1_000_000 ||
            a.Url.Length > 8192 || string.IsNullOrWhiteSpace(a.Text + a.Url)))
            return "Package agreement metadata is incomplete or too large to review.";
        return null;
    }

    public static bool SameOffer(SoftwareUpdateOffer expected, SoftwareUpdateOffer current) =>
        JsonSerializer.Serialize(Freeze(expected)) == JsonSerializer.Serialize(Freeze(current));

    public static bool SameInstalled(SoftwareInstalledPackage expected, SoftwareInstalledPackage current) =>
        JsonSerializer.Serialize(Freeze(expected)) == JsonSerializer.Serialize(Freeze(current));

    /// <summary>Compare vendor names while ignoring punctuation and trailing legal suffixes.</summary>
    public static bool SamePublisher(string left, string right) => PublisherKey(left) == PublisherKey(right);

    private static string PublisherKey(string value)
    {
        var words = value.ToLowerInvariant()
            .Split([' ', '.', ',', '-', '&', '/', '(', ')', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Any(char.IsLetterOrDigit)).ToList();
        var suffixes = new[] { "inc", "llc", "ltd", "limited", "corp", "corporation", "co", "gmbh", "plc", "sa", "ag" };
        while (words.Count > 1 && suffixes.Contains(words[^1], StringComparer.Ordinal)) words.RemoveAt(words.Count - 1);
        return string.Concat(words);
    }

    public static bool VerifiedInstalled(SoftwareUpdateOffer offer, SoftwareInstalledPackage? after) =>
        after is not null && after.PackageId == offer.Installed.PackageId && after.Version == offer.AvailableVersion &&
        after.Channel == offer.Channel && after.Scope == offer.Installed.Scope &&
        after.InstallerType == offer.Installer.Type &&
        (after.PackageFamilyNames.Intersect(offer.Installed.PackageFamilyNames, StringComparer.OrdinalIgnoreCase).Any() ||
         after.ProductCodes.Intersect(offer.Installed.ProductCodes, StringComparer.OrdinalIgnoreCase).Any());

    internal static SoftwareInstalledPackage Freeze(SoftwareInstalledPackage value) => value with
    {
        ProductCodes = value.ProductCodes.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
        PackageFamilyNames = value.PackageFamilyNames.Order(StringComparer.OrdinalIgnoreCase).ToArray()
    };
    internal static SoftwareUpdateOffer Freeze(SoftwareUpdateOffer value) => value with
    {
        Installed = Freeze(value.Installed), Agreements = value.Agreements.Select(a => a with { }).ToArray(),
        Source = value.Source with { }, Installer = value.Installer with { }
    };
    private static bool Text(string value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    private static bool KnownVersion(string value) => Text(value, 256) && !value.Equals("Unknown", StringComparison.OrdinalIgnoreCase) && !value.Equals("N/A", StringComparison.OrdinalIgnoreCase);
    private static bool Identifiers(IReadOnlyList<string> values) => values is not null && values.Count <= 1024 && values.All(v => Text(v, 512));
}
