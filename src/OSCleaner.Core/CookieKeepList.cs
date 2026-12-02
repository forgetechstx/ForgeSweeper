using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace OSCleaner.Core;

public static class CookieKeepList
{
    public static string[] Normalize(IEnumerable<string>? domains)
    {
        var result = (domains ?? []).Select(NormalizeEntry).Distinct(StringComparer.Ordinal).ToArray();
        if (result.Length > 200) throw new ArgumentException("Use at most 200 kept domains per profile.");
        return result;
    }

    private static string NormalizeEntry(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("Enter site domains only, such as example.com; URLs, wildcards and ports are not supported.");
        var value = domain.Trim().TrimStart('.').TrimEnd('.');
        if (value.Length == 0)
            throw new ArgumentException("Enter site domains only, such as example.com; URLs, wildcards and ports are not supported.");
        if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
        if (value.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-' or ':')))
            throw new ArgumentException("Enter site domains only, such as example.com; URLs, wildcards and ports are not supported.");
        if (value.Contains(':'))
        {
            // Exact IPv6 host cookies can be preserved deliberately.
            if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("Enter a valid IPv6 address or site domain.");
            return address.ToString();
        }
        if (IPAddress.TryParse(value, out var ipv4)) return ipv4.ToString();
        value = new IdnMapping().GetAscii(value).ToLowerInvariant();
        if (value.Length > 253 || value.Split('.').Any(label =>
                label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')))
            throw new ArgumentException("Enter a valid site domain such as example.com.");
        return value;
    }

    public static bool Matches(string? cookieHost, IReadOnlyList<string> normalizedDomains)
    {
        if (normalizedDomains.Count == 0) return false;
        var host = NormalizeHost(cookieHost);
        // Unrecognized host formats are preserved conservatively when filtering.
        if (host is null) return true;
        return normalizedDomains.Any(domain => host == domain ||
            (IsSuffixDomain(domain) && host.EndsWith("." + domain, StringComparison.Ordinal)));
    }

    /// <summary>Only multi-label host names may match subdomains. IP literals and
    /// single-label names match exactly, so keeping "localhost" cannot retain
    /// every host that happens to end in the same label.</summary>
    private static bool IsSuffixDomain(string entry) => entry.Contains('.') && !IPAddress.TryParse(entry, out _);

    private static string? NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var host = value.Trim().TrimStart('.').TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length is 0 or > 253) return null;
        if (host.Contains(':'))
        {
            if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6) return null;
            return address.ToString();
        }
        if (IPAddress.TryParse(host, out var ipv4)) return ipv4.ToString();
        // Underscores are not legal DNS labels; keep such cookies rather than guess.
        if (host.Contains('_') || host.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-'))) return null;
        try { return new IdnMapping().GetAscii(host).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
    }
}
