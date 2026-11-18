using OSCleaner.Core;

var passed = 0;
void Check(DateTime now, TimeOnly configuredTime, DateTime expected, string scenario)
{
    var actual = DailySchedule.GetNextRun(now, configuredTime);
    if (actual != expected || actual.Kind != now.Kind)
        throw new InvalidOperationException($"{scenario}: expected {expected:O} ({now.Kind}), got {actual:O} ({actual.Kind}).");
    if (actual <= now)
        throw new InvalidOperationException($"{scenario}: the next job must be in the future.");
    passed++;
}

Check(new DateTime(2026, 11, 10, 10, 0, 0), new TimeOnly(18, 0),
    new DateTime(2026, 11, 10, 18, 0, 0), "A future time runs today");
Check(new DateTime(2026, 11, 10, 18, 0, 0), new TimeOnly(18, 0),
    new DateTime(2026, 11, 11, 18, 0, 0), "A just-completed job is not repeated immediately");
Check(new DateTime(2026, 11, 10, 18, 0, 1), new TimeOnly(18, 0),
    new DateTime(2026, 11, 11, 18, 0, 0), "A past time runs tomorrow");
Check(new DateTime(2026, 12, 31, 23, 0, 0), new TimeOnly(8, 30),
    new DateTime(2027, 1, 1, 8, 30, 0), "The schedule rolls into the next year");
Check(new DateTime(2028, 2, 28, 18, 0, 0), new TimeOnly(9, 0),
    new DateTime(2028, 2, 29, 9, 0, 0), "Leap day is a valid next day");
Check(new DateTime(2026, 11, 10, 0, 0, 0), new TimeOnly(0, 0),
    new DateTime(2026, 11, 11, 0, 0, 0), "An exact midnight schedule advances one day");
Check(new DateTime(2026, 11, 10, 17, 59, 59, 999), new TimeOnly(18, 0),
    new DateTime(2026, 11, 10, 18, 0, 0), "A job one millisecond away is not skipped");
Check(new DateTime(2026, 11, 10, 18, 0, 0, DateTimeKind.Local), new TimeOnly(18, 0),
    new DateTime(2026, 11, 11, 18, 0, 0, DateTimeKind.Local), "Local clock kind is preserved");

// A delayed job should schedule only the next future occurrence, rather than replaying missed days.
Check(new DateTime(2026, 11, 14, 21, 15, 0), new TimeOnly(18, 0),
    new DateTime(2026, 11, 15, 18, 0, 0), "Rescheduling after a long delay does not produce catch-up jobs");

Console.WriteLine($"PASS: {passed} scheduling scenarios.");
