namespace OSCleaner.Core;

public enum BrowserFamily { Chromium, Firefox }
public enum BrowserDataKind { Cookies, History }

public sealed record BrowserProfile(string Id, string BrowserName, string ProfileName,
    BrowserFamily Family, string RootPath, string[] ProcessNames);

public sealed record BrowserPrivacyRequest(BrowserProfile Profile, BrowserDataKind Kind, IReadOnlyList<string>? KeepDomains = null);
public sealed record BrowserPrivacyCandidate(string Id, BrowserProfile Profile, BrowserDataKind Kind,
    string DatabasePath, long Records, int SchemaVersion, long KeptRecords = 0, IReadOnlyList<string>? KeepDomains = null);
public sealed record BrowserPrivacyNotice(string Browser, string Profile, string Data, string Message);
public sealed record BrowserPrivacyScan(IReadOnlyList<BrowserPrivacyCandidate> Candidates,
    IReadOnlyList<BrowserPrivacyNotice> Notices, DateTime StartedUtc, DateTime CompletedUtc);
public sealed record BrowserPrivacyItemResult(string Browser, string Profile, string Data,
    long RemovedRecords, string Status, string Detail);
public sealed record BrowserPrivacyResult(IReadOnlyList<BrowserPrivacyItemResult> Items,
    DateTime StartedUtc, DateTime CompletedUtc, bool Cancelled = false)
{
    public long RemovedRecords => Items.Sum(i => i.RemovedRecords);
    public int CleanedDatabases => Items.Count(i => i.Status == "Cleaned");
}
