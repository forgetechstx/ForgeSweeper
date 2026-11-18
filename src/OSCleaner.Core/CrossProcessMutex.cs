namespace OSCleaner.Core;

/// <summary>
/// One session-wide lease shared by every portable copy for a destructive operation.
/// A crash releases the abandoned mutex; the next caller observes
/// <see cref="AbandonedMutexException"/> and proceeds.
/// </summary>
internal sealed class CrossProcessMutex : IDisposable
{
    private Mutex? _mutex;
    private bool _owned;

    private CrossProcessMutex(Mutex mutex, bool owned)
    {
        _mutex = mutex;
        _owned = owned;
    }

    public static bool TryAcquire(string name, out CrossProcessMutex? lease)
    {
        var mutex = new Mutex(false, name);
        try
        {
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            lease = new CrossProcessMutex(mutex, owned);
            return owned;
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null) return;
        if (_owned)
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            _owned = false;
        }
        mutex.Dispose();
    }
}
