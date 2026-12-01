using LuminNet;
using LuminNet.Fuzzing;
using SharpFuzz;

if (args is ["--libfuzzer"] || (args.Length == 0 &&
    Environment.GetEnvironmentVariable("LUMINNET_LIBFUZZER") == "1"))
{
    Fuzzer.LibFuzzer.Run(input =>
    {
        if (input.Length <= EnvelopeTarget.MaxInputBytes) EnvelopeTarget.Check(input);
    });
    return 0;
}

var seeds = Enum.GetValues<FrameKind>().ToDictionary(kind => kind.ToString(), MakeFrame);
seeds.Add("Coalesced", [.. seeds["ForwardMessage"], .. seeds["ForwardRequest"], .. seeds["Ping"]]);
seeds.Add("ChangedRoute", [.. seeds["ForwardMessage"], .. MakeWithKey(FrameKind.ForwardMessage, "other"u8)]);
foreach (var (name, bytes) in seeds)
{
    int count = name switch { "Coalesced" => 3, "ChangedRoute" => 2, _ => 1 };
    EnvelopeTarget.Require(EnvelopeTarget.Check(bytes) == count, $"Positive seed {name} did not reach the full reader.");
}

switch (args)
{
    case ["--seed", var corpus]:
        Directory.CreateDirectory(corpus);
        foreach (var (name, bytes) in seeds)
            File.WriteAllBytes(Path.Combine(corpus, name + ".bin"), bytes);
        return 0;
    case ["--replay", var path]:
        if (new FileInfo(path).Length > EnvelopeTarget.MaxInputBytes) throw new ArgumentException("Input exceeds the fuzz limit.");
        Console.WriteLine($"Accepted frames: {EnvelopeTarget.Check(File.ReadAllBytes(path))}");
        return 0;
    case ["--smoke", var output, var iterationsArg, var seedArg]:
        int iterations = int.Parse(iterationsArg, System.Globalization.CultureInfo.InvariantCulture);
        int seed = int.Parse(seedArg, System.Globalization.CultureInfo.InvariantCulture);
        if (iterations < 1) throw new ArgumentOutOfRangeException(nameof(iterations));
        Directory.CreateDirectory(output);
        var random = new Random(seed);
        int checkedInputs = 0;
        foreach (var (name, bytes) in seeds)
            for (int length = 0; length <= bytes.Length; length++)
                Check(bytes[..length], $"prefix {name}/{length}");
        var entries = seeds.Values.ToArray();
        for (int i = 0; i < iterations; i++)
        {
            byte[] input = Mutate(entries[random.Next(entries.Length)], entries[random.Next(entries.Length)], random);
            Check(input, $"mutation {i}");
        }
        Console.WriteLine($"Checked {checkedInputs} inputs with seed {seed}.");
        return 0;

        void Check(byte[] input, string description)
        {
            try { EnvelopeTarget.Check(input); }
            catch (Exception error)
            {
                string failure = Path.Combine(output, "failure.bin");
                File.WriteAllBytes(failure, input);
                File.WriteAllText(Path.Combine(output, "failure.txt"), $"seed={seed}\ncase={description}\n{error}");
                throw;
            }
            checkedInputs++;
        }
    default:
        Console.Error.WriteLine("Usage: --seed <directory> | --replay <file> | --smoke <output> <iterations> <seed> | --libfuzzer");
        return 2;
}

static byte[] MakeFrame(FrameKind kind) => MakeWithKey(kind, "北/backend"u8);

static byte[] MakeWithKey(FrameKind kind, ReadOnlySpan<byte> key)
{
    bool forwarded = kind is FrameKind.ForwardMessage or FrameKind.ForwardRequest;
    bool control = kind is FrameKind.Ping or FrameKind.Pong;
    int rpcId = kind is FrameKind.Request or FrameKind.Response or FrameKind.ForwardRequest or FrameKind.Error ? 17 : 0;
    int payloadLength = control || kind == FrameKind.Error ? 0 : 4;
    int prefix = FrameHeader.Size + (forwarded ? sizeof(int) + key.Length : 0);
    var bytes = new byte[prefix + payloadLength];
    new FrameHeader(kind, control ? 0 : 1337, rpcId, payloadLength).Write(bytes);
    if (forwarded)
    {
        WireScalar.Write(bytes.AsSpan(FrameHeader.Size), key.Length);
        key.CopyTo(bytes.AsSpan(FrameHeader.Size + sizeof(int)));
    }
    bytes.AsSpan(prefix).Fill(42);
    return bytes;
}

static byte[] Mutate(byte[] left, byte[] right, Random random)
{
    switch (random.Next(5))
    {
        case 0:
            return left[..random.Next(left.Length + 1)];
        case 1:
            return [.. left.AsSpan(0, random.Next(left.Length + 1)), .. right.AsSpan(random.Next(right.Length + 1))];
        case 2:
            var noise = new byte[random.Next(256)];
            random.NextBytes(noise);
            return noise;
        default:
            var bytes = (byte[])left.Clone();
            for (int count = random.Next(1, 5); count > 0; count--)
            {
                int offset = random.Next(bytes.Length);
                bytes[offset] ^= (byte)(1 << random.Next(8));
            }
            return bytes;
    }
}
