namespace OSCleaner.Core;

public enum UpdateOverviewState { Unchecked, Incomplete, SourceUnverified, RefreshRequired, Checked }

public sealed record UpdateOverview(UpdateOverviewState State, DateTime? CheckedUtc,
    int Offers, int ReviewableOffers);

/// <summary>Summarizes existing evidence for display only.</summary>
public static class MaintenanceOverview
{
    public static UpdateOverview Drivers(DriverScan? scan, DateTime nowUtc)
    {
        if (scan is null) return new(UpdateOverviewState.Unchecked, null, 0, 0);
        var state = !scan.Inventory.Complete || !scan.Search.Complete ? UpdateOverviewState.Incomplete
            : !scan.Search.SourceVerified || !string.IsNullOrEmpty(scan.Search.SourceBlockReason)
                ? UpdateOverviewState.SourceUnverified
                : Fresh(scan.CompletedUtc, nowUtc, DriverUpdateEngine.ReviewLifetime);
        return new(state, scan.CompletedUtc, scan.Candidates.Count,
            state == UpdateOverviewState.Checked ? scan.Candidates.Count(candidate => candidate.CanInstall) : 0);
    }

    public static UpdateOverview Software(SoftwareUpdateCheck? check, DateTime nowUtc)
    {
        if (check is null) return new(UpdateOverviewState.Unchecked, null, 0, 0);
        var state = check.Complete ? Fresh(check.CheckedUtc, nowUtc, SoftwareUpdateEngine.ReviewLifetime)
            : UpdateOverviewState.Incomplete;
        return new(state, check.CheckedUtc, check.Offers.Count,
            state == UpdateOverviewState.Checked ? check.Offers.Count(offer => SoftwareUpdatePolicy.GetBlockReason(offer) is null) : 0);
    }

    private static UpdateOverviewState Fresh(DateTime checkedUtc, DateTime nowUtc, TimeSpan lifetime)
    {
        var age = nowUtc - checkedUtc;
        return age < TimeSpan.Zero || age >= lifetime
            ? UpdateOverviewState.RefreshRequired
            : UpdateOverviewState.Checked;
    }
}
