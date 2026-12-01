using BenchmarkDotNet.Attributes;
using System.Text;

namespace LuminNet.Benchmark;

[MemoryDiagnoser]
public class GateRoutingBenchmarks
{
    private const int Frames = 256;
    private MemoryStream _wire = null!;
    private BufferedFrameReader _reader = null!;

    [GlobalSetup]
    public void Setup()
    {
        _wire = new MemoryStream();
        using var writer = new BinaryWriter(_wire, Encoding.UTF8, leaveOpen: true);
        byte[] header = new byte[FrameHeader.Size];
        new FrameHeader(FrameKind.ForwardMessage, 1, 0, 0).Write(header);
        byte[] key = Encoding.UTF8.GetBytes("Server");
        for (int i = 0; i < Frames; i++)
        {
            writer.Write(header);
            writer.Write(key.Length);
            writer.Write(key);
        }
        _reader = new BufferedFrameReader(_wire);
        if (ReadRepeatedRoute() != Frames * key.Length)
            throw new InvalidDataException("Incorrect route in benchmark fixture.");
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public int ReadRepeatedRoute()
    {
        _wire.Position = 0;
        int total = 0;
        for (int i = 0; i < Frames; i++)
        {
            _reader.ReadHeaderAsync(default).GetAwaiter().GetResult();
            total += _reader.ReadForwardKeyAsync(default).GetAwaiter().GetResult().Length;
        }
        return total;
    }
}
