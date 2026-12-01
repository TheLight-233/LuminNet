using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using BenchmarkDotNet.Running;
using LuminNet;
using LuminNet.Attribute;
using LuminNet.Benchmark;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminNet.Log;
using LuminNet.Utility;
using LuminPack.Attribute;

LuminNetRuntime.Initialize(NullLog.Instance);
if (args is ["--rtt"] or ["--rtt", "--json", _])
{
    var measurements = await MeasureRpc();
    if (args.Length == 3)
    {
        string output = Path.GetFullPath(args[2]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var report = new
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            Stopwatch.Frequency,
            Measurements = measurements
        };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }
    return 0;
}

var summaries = BenchmarkSwitcher.FromAssembly(typeof(FrameBenchmarks).Assembly)
    .Run(args.Length > 0 ? args : ["--filter", "*"]);
return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;

static async Task<List<RttMeasurement>> MeasureRpc()
{
    var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();
    LuminNetwork.RpcTimeout = TimeSpan.FromSeconds(10);
    var measurements = new List<RttMeasurement>(2);
    try
    {
        LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", port);
        using var backend = await LuminNetwork.ConnectAsync("backend", NetworkProtocol.Tcp, "127.0.0.1", port);
        using var client = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", port);
        int op = LuminNetOpCodeHelper.GetRpcOpCodeByShortName<Query, Answer>();
        int responseOp = LuminNetOpCodeHelper.GetRespOpCodeByShortName<Answer>();
        foreach (string? route in new string?[] { null, "backend" })
        {
            const int warmups = 500;
            var samples = new long[10_000];
            for (int i = -warmups; i < samples.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var reply = await client.SendRpc<Query, Answer, ProtocolCodec, ProtocolCodec>(new Query { Id = i }, op, responseOp, route);
                if (reply.Id != i) throw new InvalidDataException("Incorrect RPC response.");
                if (i >= 0) samples[i] = Stopwatch.GetTimestamp() - start;
            }
            Array.Sort(samples);
            double usPerTick = 1_000_000d / Stopwatch.Frequency;
            var result = new RttMeasurement(route == null ? "direct" : "gate", warmups, samples.Length,
                PickPercentile(0.50), PickPercentile(0.99));
            measurements.Add(result);
            Console.WriteLine($"TCP {result.Route} single-flight RTT: p50 {result.P50Microseconds:F1} us, p99 {result.P99Microseconds:F1} us");

            double PickPercentile(double percentile) => samples[(int)Math.Ceiling(percentile * samples.Length) - 1] * usPerTick;
        }
    }
    finally { LuminNetwork.Shutdown(); }
    return measurements;
}

internal sealed record RttMeasurement(string Route, int Warmups, int Samples, double P50Microseconds, double P99Microseconds);

[LuminPackable, LuminNetRpc(typeof(Answer), "backend")]
public partial struct Query { public int Id; }

[LuminPackable]
public partial struct Answer { public int Id; }

[LuminPackable, LuminNetMessage]
public partial class Block { public byte[] Bytes = []; }

public static class Service
{
    [LuminProtocol(typeof(Query), typeof(Answer))]
    public static void Echo(Session session, Query query, ref Answer answer) => answer.Id = query.Id;
}
