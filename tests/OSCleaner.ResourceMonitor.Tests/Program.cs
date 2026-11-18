using System.Diagnostics;
using System.Reflection;
using OSCleaner.Core;

int checks = 0;
void Check(bool value, string name)
{
    if (!value) throw new Exception(name);
    checks++;
    Console.WriteLine("PASS " + name);
}

// Independent CPU expectations: one busy CPU out of four is 25% of total
// capacity. Reflection keeps the sampling calculation internal to the product.
var sample = typeof(ResourceMonitor).GetNestedType("CpuSample", BindingFlags.NonPublic)!;
var calculate = typeof(ResourceMonitor).GetMethod("CalculateCpuPercent", BindingFlags.NonPublic | BindingFlags.Static)!;
double? Calculate(long previousCpu, long previousClock, long currentCpu, long currentClock, int cores) =>
    (double?)calculate.Invoke(null,
        [Activator.CreateInstance(sample, previousCpu, previousClock), Activator.CreateInstance(sample, currentCpu, currentClock), cores]);

Check(Calculate(0, 0, TimeSpan.TicksPerSecond, Stopwatch.Frequency, 4) == 25,
    "one busy core normalized across four processors");
Check(Calculate(0, 0, 0, Stopwatch.Frequency, 4) == 0, "idle CPU measures zero");
Check(Calculate(0, 0, TimeSpan.TicksPerSecond * 20, Stopwatch.Frequency, 4) == 100,
    "CPU capped at 100");
Check(Calculate(0, 1, 1, 1, 4) is null, "zero sample duration has no estimate");
Check(Calculate(100, 0, 0, 1, 4) is null, "counter reset has no estimate");
Check(Calculate(0, 0, 1, 1, 0) is null, "invalid processor count has no estimate");

// Only this harness does CPU work; snapshots are read-only for every process.
// No suspension, termination, memory writes or other process mutations occur.
using var monitor = new ResourceMonitor();
var first = monitor.GetSnapshot([Environment.ProcessId]);
var own = first.Processes.Single(p => p.Id == Environment.ProcessId);
Check(own.CpuPercent is null, "first process sample does not invent CPU usage");
Check(own.StartTimeUtcTicks > 0, "process creation identity captured");
var spin = Stopwatch.StartNew();
while (spin.ElapsedMilliseconds < 300) Thread.SpinWait(1000);
var second = monitor.GetSnapshot([Environment.ProcessId]);
var next = second.Processes.Single(p => p.Id == Environment.ProcessId);
Check(next.CpuPercent is > 0 and <= 100, "own CPU work measured by subsequent sample");
Check(second.Processes.Count <= 51, "top 50 plus pinned process bound");
Check(!next.CanControl && !string.IsNullOrEmpty(next.BlockReason), "real policy blocks self control");
Check(next.BlockReason == ProcessControlPolicy.Inspect(Environment.ProcessId).BlockReason,
    "protected identity retains its policy explanation");
monitor.Dispose();
try { monitor.GetSnapshot(); throw new Exception("Disposed monitor accepted request"); }
catch (ObjectDisposedException) { checks++; Console.WriteLine("PASS disposed monitor rejects request"); }
Console.WriteLine($"{checks} monitoring checks passed.");
