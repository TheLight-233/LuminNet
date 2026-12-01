using System.Diagnostics;
using LuminNet;
using LuminNet.Enum;
using LuminNet.Log;
using LuminNet.Generated;
using LuminThread;

LuminNetwork.SetLog(NullLog.Instance);
int port = int.Parse(args[1]);
if (args[0] == "server")
{
    LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", port, RpcHandlers.All);
    Console.ReadLine();
}
else
{
    using var session = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", port);
    if (args[0] == "audit")
    {
        int lanes = int.Parse(args[3]);
        if (lanes == 1) await Audit(session, int.Parse(args[2]));
        else await AuditWindow(session, int.Parse(args[2]), lanes);
    }
    else await Meter.Run(int.Parse(args[2]), int.Parse(args[3]), async (first, end, stride, samples) =>
    {
        for (int i = first; i < end; i += stride)
        {
            long start = Stopwatch.GetTimestamp();
            var response = await session.RoundTripAsync(i);
            if (response != i) throw new InvalidDataException("Incorrect echo");
            if (i >= 0) samples[i] = Stopwatch.GetTimestamp() - start;
        }
    });
}
LuminNetwork.Shutdown();

// Keep the same async state machine alive across warmup, both markers and measurement.
// No lane task, barrier or timer is created at the start of the allocation window.
static async Task Audit(Session session, int count)
{
    var times = new long[count];
    int warmup = Math.Min(50000, count);
    long before = 0, bytes = 0, start = 0, ticks = 0;
    int gen0 = 0, collections = 0;
    for (int index = -warmup - 1; index <= count; index++)
    {
        if (index == 0)
        {
            gen0 = GC.CollectionCount(0);
            before = GC.GetTotalAllocatedBytes(true);
            start = Stopwatch.GetTimestamp();
        }
        if (index == count)
        {
            ticks = Stopwatch.GetTimestamp() - start;
            bytes = GC.GetTotalAllocatedBytes(true) - before;
            collections = GC.CollectionCount(0) - gen0;
        }
        int id = index < -1 ? -index : index == count ? -2 : index;
        long sent = Stopwatch.GetTimestamp();
        var response = await session.RoundTripAsync(id);
        if (response != id) throw new InvalidDataException("Incorrect audit echo");
        if ((uint)index < (uint)count) times[index] = Stopwatch.GetTimestamp() - sent;
    }
    Array.Sort(times);
    double us = 1e6 / Stopwatch.Frequency;
    Console.WriteLine(FormattableString.Invariant($"CLIENT {count * (double)Stopwatch.Frequency / ticks:F0} {times[count/2]*us:F1} {times[(count*99-1)/100]*us:F1} {bytes} {collections}"));
}

// A single producer fills and drains a bounded window. Both the task slots and
// timestamp storage are allocated before warmup, including for a partial last batch.
static async Task AuditWindow(Session session, int count, int lanes)
{
    var calls = new LuminTask<int>[lanes];
    var times = new long[count];
    var starts = new long[lanes];
    int warmup = Math.Min(50000, count);
    long before = 0, start = 0;
    int collections = 0;
    for (int phase = 0; phase < 2; phase++)
    {
        if (phase == 1)
        {
            if (await session.RoundTripAsync(-1) != -1) throw new InvalidDataException("Incorrect start marker");
            collections = GC.CollectionCount(0);
            before = GC.GetTotalAllocatedBytes(true);
            start = Stopwatch.GetTimestamp();
        }
        int total = phase == 0 ? warmup : count;
        for (int first = 0; first < total; first += lanes)
        {
            int n = Math.Min(lanes, total - first);
            for (int lane = 0; lane < n; lane++)
            {
                starts[lane] = Stopwatch.GetTimestamp();
                calls[lane] = session.RoundTripAsync(first + lane);
            }
            for (int lane = 0; lane < n; lane++)
            {
                if (await calls[lane] != first + lane) throw new InvalidDataException("Incorrect window echo");
                times[first + lane] = Stopwatch.GetTimestamp() - starts[lane];
            }
        }
    }
    long elapsed = Stopwatch.GetTimestamp() - start;
    long bytes = GC.GetTotalAllocatedBytes(true) - before;
    int gen0 = GC.CollectionCount(0) - collections;
    if (await session.RoundTripAsync(-2) != -2) throw new InvalidDataException("Incorrect end marker");
    Array.Sort(times);
    double us = 1e6 / Stopwatch.Frequency;
    Console.WriteLine(FormattableString.Invariant($"CLIENT {count * (double)Stopwatch.Frequency / elapsed:F0} {times[count/2]*us:F1} {times[(count*99-1)/100]*us:F1} {bytes} {gen0}"));
}

public readonly record struct RoundTrip(int Id) : IRpc<int>;

public static class EchoHandler
{
    public static void Handle(in RoundTrip request, ref int reply)
    {
        Meter.Server(request.Id);
        reply = request.Id;
    }
}
