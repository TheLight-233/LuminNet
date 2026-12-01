using BenchmarkDotNet.Attributes;
using LuminNet.Generated;

namespace LuminNet.Benchmark;

[MemoryDiagnoser]
[JsonExporterAttribute.Full]
public class FrameBenchmarks
{
    private Block _source = null!;
    private Block _destination = null!;
    private byte[] _payload = null!;

    [Params(32, 4096, 65536)]
    public int Bytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _source = new Block { Bytes = new byte[Bytes] };
        new Random(233).NextBytes(_source.Bytes);
        using var frame = new MemoryStream();
        LuminNetFrameWriter.WriteMessageAsync<Block, ProtocolCodec>(frame, 1, _source).GetAwaiter().GetResult();
        _payload = frame.ToArray()[16..];
        var reuse = new byte[Bytes];
        _destination = new Block { Bytes = reuse };
        DecodeIntoExisting();
        if (!ReferenceEquals(reuse, _destination.Bytes) || !_destination.Bytes.AsSpan().SequenceEqual(_source.Bytes))
            throw new InvalidDataException("Benchmark fixture did not decode into the existing buffer.");
    }

    [Benchmark]
    public void EncodeFrame() =>
        LuminNetFrameWriter.WriteMessageAsync<Block, ProtocolCodec>(Stream.Null, 1, _source).GetAwaiter().GetResult();

    [Benchmark]
    public int DecodeIntoExisting()
    {
        LuminNetCodec<Block>.Read<ProtocolCodec>(_payload, ref _destination);
        return _destination.Bytes.Length;
    }
}
