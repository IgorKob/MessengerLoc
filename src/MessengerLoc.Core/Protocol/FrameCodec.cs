using System.Buffers.Binary;

namespace MessengerLoc.Core.Protocol;

public readonly record struct WireFrame(PacketType Type, byte[] Payload);

/// <summary>
/// Reads and writes length-prefixed binary frames:
/// [4B Big-Endian total length (1 + payload.Length)][1B PacketType][Payload bytes].
/// </summary>
public static class FrameCodec
{
    public const int MaxFrameBytes = 16 * 1024 * 1024; // 16 MiB safety cap

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        PacketType packetType,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var frameLength = checked(1 + payload.Length);
        if (frameLength > MaxFrameBytes)
        {
            throw new InvalidDataException($"Frame size {frameLength} exceeds limit of {MaxFrameBytes} bytes.");
        }

        var header = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), frameLength);
        header[4] = (byte)packetType;

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<WireFrame?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var lengthBuf = new byte[4];
        var read = await ReadHeaderOrEofAsync(stream, lengthBuf, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        var frameLength = BinaryPrimitives.ReadInt32BigEndian(lengthBuf);
        if (frameLength < 1 || frameLength > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid frame length: {frameLength}.");
        }

        var body = new byte[frameLength];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);

        var packetType = (PacketType)body[0];
        var payload = frameLength == 1 ? [] : body.AsSpan(1).ToArray();
        return new WireFrame(packetType, payload);
    }

    private static async ValueTask<int> ReadHeaderOrEofAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                if (offset == 0)
                {
                    return 0; // Clean EOF between frames
                }

                throw new EndOfStreamException("Unexpected end of stream while reading frame length.");
            }

            offset += bytesRead;
        }

        return offset;
    }
}
