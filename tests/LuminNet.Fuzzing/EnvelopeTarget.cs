using LuminNet;
using System.Text;
using LuminThread;

namespace LuminNet.Fuzzing;

internal static class EnvelopeTarget
{
    internal const int MaxInputBytes = 16 * 1024;

    // SharpFuzz wires the coverage map before invoking the target callback.
    static EnvelopeTarget() => LuminNetwork.MaxPayloadLength = MaxInputBytes;

    internal static int Check(ReadOnlySpan<byte> input)
    {
        if (input.Length > MaxInputBytes) throw new ArgumentOutOfRangeException(nameof(input));
        byte[] bytes = input.ToArray();
        var contiguous = ReadAsync(bytes, bytes.Length + 1).GetAwaiter().GetResult();
        var fragmented = ReadAsync(bytes, 7).GetAwaiter().GetResult();
        Require(contiguous == fragmented, $"Read boundaries changed the outcome: {contiguous} vs {fragmented}");
        return contiguous.AcceptedFrames;
    }

    private static async LuminTask<Outcome> ReadAsync(byte[] bytes, int fragmentSize)
    {
        using var stream = new FragmentedStream(bytes, fragmentSize);
        var reader = new BufferedFrameReader(stream);
        int offset = 0;
        int frames = 0;
        try
        {
            while (offset < bytes.Length)
            {
                var header = await reader.ReadHeaderAsync(default);
                var actualHeader = new byte[FrameHeader.Size];
                header.Write(actualHeader);
                Require(bytes.AsSpan(offset, FrameHeader.Size).SequenceEqual(actualHeader), "The accepted header did not round-trip.");
                int cursor = offset + FrameHeader.Size;
                if (header.Kind is FrameKind.ForwardMessage or FrameKind.ForwardRequest)
                {
                    byte[] encoded = LuminNetFrameWriter.RouteEncoding.GetBytes(await reader.ReadForwardKeyAsync(default));
                    int declared = WireScalar.Read<int>(bytes.AsSpan(cursor, sizeof(int)));
                    cursor += sizeof(int);
                    Require(declared == encoded.Length && bytes.AsSpan(cursor, declared).SequenceEqual(encoded),
                        "The UTF-8 key did not round-trip.");
                    cursor += declared;
                }
                var payload = new byte[header.Length];
                await reader.ReadAsync(payload, 0, payload.Length, default);
                Require(bytes.AsSpan(cursor, payload.Length).SequenceEqual(payload), "The payload did not round-trip.");
                offset = cursor + payload.Length;
                frames++;
            }
            return new Outcome(offset, frames, Result.Complete);
        }
        catch (EndOfStreamException) { return new Outcome(offset, frames, Result.Truncated); }
        catch (InvalidDataException) { return new Outcome(offset, frames, Result.InvalidHeaderOrLength); }
        catch (DecoderFallbackException) { return new Outcome(offset, frames, Result.InvalidUtf8); }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private enum Result { Complete, Truncated, InvalidHeaderOrLength, InvalidUtf8 }
    private readonly record struct Outcome(int Offset, int AcceptedFrames, Result Result);

    private sealed class FragmentedStream(byte[] bytes, int fragmentSize) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, fragmentSize)], ct);
    }
}
