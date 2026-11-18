using System.Runtime.CompilerServices;

namespace OSCleaner.Core;

public sealed record RecycleBinDrive(string Root, string ScopeIdentity, long Items, long Bytes, string? Error = null);
public sealed record RecycleBinPreview(IReadOnlyList<RecycleBinDrive> Drives, DateTime CapturedUtc);
public sealed record RecycleBinPlan(string Id, RecycleBinDrive Drive, DateTime ExpiresUtc);
public sealed record RecycleBinResult(RecycleBinDrive Before, RecycleBinDrive? After, string Outcome, int HResult,
    string Detail, DateTime StartedUtc, DateTime CompletedUtc);

public interface IRecycleBinBackend
{
    IReadOnlyList<RecycleBinDrive> Preview();
    RecycleBinDrive Read(string root);
    int Empty(RecycleBinDrive expected, nint parent, Action beforeNativeEntry);
}

/// <summary>One drive, explicit whole-bin review, private expiring single-use evidence.</summary>
public sealed class RecycleBinEngine(IRecycleBinBackend backend, Func<DateTime>? utcNow = null)
{
    public static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(5);
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _gate = new();
    private long _generation;
    private readonly ConditionalWeakTable<RecycleBinPreview, PreviewEvidence> _previews = new();
    private readonly ConditionalWeakTable<RecycleBinPlan, PlanEvidence> _plans = new();

    public Task<RecycleBinPreview> PreviewAsync(CancellationToken token = default) => Work(() =>
    {
        long generation;
        lock (_gate) generation = ++_generation; // A failed refresh also revokes earlier review.
        var drives = backend.Preview().ToArray();
        token.ThrowIfCancellationRequested();
        var preview = new RecycleBinPreview(Array.AsReadOnly(drives), _now());
        lock (_gate) { _previews.Add(preview, new(drives.ToArray(), preview.CapturedUtc, generation)); }
        return preview;
    }, token);

    public RecycleBinPlan Review(RecycleBinPreview preview, string root, bool acknowledgePermanentWholeBinDeletion)
    {
        lock (_gate)
        {
            if (!acknowledgePermanentWholeBinDeletion) throw new InvalidOperationException("Explicitly acknowledge permanent whole-bin deletion first.");
            if (!_previews.TryGetValue(preview, out var evidence) || evidence.Generation != _generation)
                throw new InvalidOperationException("Preview the Recycle Bin again before reviewing deletion.");
            AssertFresh(evidence.At);
            var drive = evidence.Drives.SingleOrDefault(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Select one drive from this preview.");
            AssertEligible(drive);
            var plan = new RecycleBinPlan(Guid.NewGuid().ToString("N"), drive, evidence.At.Add(ReviewLifetime));
            _plans.Add(plan, new(drive, evidence.At, _generation));
            return plan;
        }
    }

    public Task<RecycleBinResult> EmptyAsync(RecycleBinPlan plan, nint parent, CancellationToken token = default) => Work(() =>
    {
        PlanEvidence evidence;
        lock (_gate)
        {
            if (!_plans.TryGetValue(plan, out evidence!) || evidence.Generation != _generation)
                throw new InvalidOperationException("This deletion review is stale or already used. Preview and review again.");
            AssertFresh(evidence.At); token.ThrowIfCancellationRequested();
            _plans.Remove(plan); _generation++;
        }
        var started = _now(); var entered = false; RecycleBinDrive? after = null;
        var outcome = "NeedsReview"; var hr = 0;
        var detail = "Review the selected drive's Recycle Bin before another attempt.";
        try
        {
            AssertSame(evidence.Drive, backend.Read(evidence.Drive.Root));
            hr = backend.Empty(evidence.Drive, parent, () =>
            {
                token.ThrowIfCancellationRequested(); AssertFresh(evidence.At);
                entered = true; // Once the Shell is entered, allow it to finish.
            });
            after = backend.Read(evidence.Drive.Root);
            if (after.Error is not null || after.ScopeIdentity != evidence.Drive.ScopeIdentity)
                throw new InvalidOperationException("Post-operation drive identity or bin state could not be verified.");
            outcome = hr is unchecked((int)0x800704C7) or unchecked((int)0x80004004) ? "Cancelled / review" :
                hr == 0 && after.Items == 0 && after.Bytes == 0 ? "Confirmed empty" : "NeedsReview";
            detail = outcome == "Confirmed empty" ? "Windows completed the request and the selected bin was observed empty. This is not secure erasure or a guarantee of recovered disk space." :
                "Windows returned from the request. Deletions may already have occurred; inspect the bin before retrying. Other apps can add items concurrently.";
        }
        catch (OperationCanceledException) when (!entered) { outcome = "Cancelled"; detail = "Stopped before calling Windows to empty the bin."; }
        catch (Exception ex)
        {
            hr = ex.HResult; outcome = entered ? "NeedsReview" : "Not started";
            detail = (entered ? "A Windows empty-bin request was entered; its outcome needs review. " : "No empty-bin request was started. ") + ex.Message;
        }
        return new RecycleBinResult(evidence.Drive, after, outcome, hr, detail, started, _now());
    }, token);

    public static bool Eligible(RecycleBinDrive d) => d.Error is null && d.Items > 0 && d.Bytes >= 0 &&
        !string.IsNullOrWhiteSpace(d.ScopeIdentity) && ValidRoot(d.Root);
    public static bool ValidRoot(string? root) => root is { Length: 3 } && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\';
    public static void AssertSame(RecycleBinDrive expected, RecycleBinDrive current)
    {
        AssertEligible(current);
        if (expected.Root != current.Root || expected.ScopeIdentity != current.ScopeIdentity || expected.Items != current.Items || expected.Bytes != current.Bytes)
            throw new InvalidOperationException("The selected volume, user scope, count or size changed. Preview and review again.");
    }
    private static void AssertEligible(RecycleBinDrive d) { if (!Eligible(d)) throw new InvalidOperationException("This bin is empty, unavailable or unsafe to address. Preview again."); }
    private void AssertFresh(DateTime at)
    {
        var age = _now() - at;
        if (age < TimeSpan.Zero || age >= ReviewLifetime) throw new InvalidOperationException("The five-minute Recycle Bin review expired or the clock changed. Preview again.");
    }
    private Task<T> Work<T>(Func<T> action, CancellationToken token)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var held = false;
            try { _operation.Wait(token); held = true; token.ThrowIfCancellationRequested(); completion.SetResult(action()); }
            catch (OperationCanceledException) { completion.SetCanceled(token.IsCancellationRequested ? token : new CancellationToken(true)); }
            catch (Exception ex) { completion.SetException(ex); }
            finally { if (held) _operation.Release(); }
        }) { IsBackground = true };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
    private sealed record PreviewEvidence(RecycleBinDrive[] Drives, DateTime At, long Generation);
    private sealed record PlanEvidence(RecycleBinDrive Drive, DateTime At, long Generation);
}
