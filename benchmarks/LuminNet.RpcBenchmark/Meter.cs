using System.Diagnostics;
using System.Globalization;

internal static class Meter
{
    private static long _serverStart;
    private static int _serverGen0;

    internal static void Server(int id)
    {
        if (id == -1)
        {
            _serverGen0 = GC.CollectionCount(0);
            _serverStart = GC.GetTotalAllocatedBytes(true);
        }
        if (id == -2)
        {
            long bytes = GC.GetTotalAllocatedBytes(true) - _serverStart;
            Console.WriteLine($"SERVER {bytes} {GC.CollectionCount(0) - _serverGen0}");
        }
    }

    // One Task per lane. Each adapter awaits its native RPC directly inside its lane.
    internal static async Task Run(int count, int lanes, Func<int, int, int, long[], Task> runLane)
    {
        var durations = new long[count];
        var jobs = new Task[lanes];
        async Task Batch(int n)
        {
            for (int lane = 0; lane < lanes; lane++)
                jobs[lane] = runLane(lane, n, lanes, durations);
            await Task.WhenAll(jobs);
        }
        await Batch(Math.Min(2048, count));
        await runLane(-1, 0, 1, durations);
        int gen0 = GC.CollectionCount(0);
        long before = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        await Batch(count);
        var elapsed = Stopwatch.GetElapsedTime(start);
        long bytes = GC.GetTotalAllocatedBytes(true) - before;
        int collections = GC.CollectionCount(0) - gen0;
        await runLane(-2, -1, 1, durations);
        Array.Sort(durations);
        double us = 1e6 / Stopwatch.Frequency;
        Console.WriteLine(FormattableString.Invariant($"CLIENT {count / elapsed.TotalSeconds:F0} {durations[count/2]*us:F1} {durations[(count*99-1)/100]*us:F1} {bytes} {collections}"));
    }
}