namespace OSCleaner.Core;

/// <summary>Calculates the next daily wall-clock time without creating an operating-system task.</summary>
public static class DailySchedule
{
    /// <summary>
    /// Returns the first configured time strictly after <paramref name="now"/>.
    /// Both inputs must describe the same local clock; this method performs no time-zone conversion.
    /// A time equal to now is scheduled for tomorrow, so completed jobs are not immediately repeated.
    /// </summary>
    public static DateTime GetNextRun(DateTime now, TimeOnly localTime)
    {
        var next = now.Date.Add(localTime.ToTimeSpan());
        return next > now ? next : next.AddDays(1);
    }
}
