using System.Buffers.Binary;
using System.Text;
using MessengerLoc.Core.Protocol;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class FrameCodecTests
{
    [Fact]
    public async Task WriteAndReadFrame_RoundTripsPayload()
    {
        await using var ms = new MemoryStream();
        var payload = Encoding.UTF8.GetBytes("{\"text\":\"hello lan\"}");

        await FrameCodec.WriteFrameAsync(ms, PacketType.ChatMessage, payload);
        ms.Position = 0;

        var frame = await FrameCodec.ReadFrameAsync(ms);
        Assert.NotNull(frame);
        Assert.Equal(PacketType.ChatMessage, frame.Value.Type);
        Assert.Equal(payload, frame.Value.Payload);
    }

    [Fact]
    public async Task WriteAndReadFrame_EmptyPayload_RoundTrips()
    {
        await using var ms = new MemoryStream();

        await FrameCodec.WriteFrameAsync(ms, PacketType.Ping, ReadOnlyMemory<byte>.Empty);
        ms.Position = 0;

        var frame = await FrameCodec.ReadFrameAsync(ms);
        Assert.NotNull(frame);
        Assert.Equal(PacketType.Ping, frame.Value.Type);
        Assert.Empty(frame.Value.Payload);
    }

    [Fact]
    public async Task ReadFrame_SupportsChunkedSingleByteReads()
    {
        await using var raw = new MemoryStream();
        var payload = Encoding.UTF8.GetBytes("Привет из локальной сети!");
        await FrameCodec.WriteFrameAsync(raw, PacketType.ChatMessage, payload);

        await using var trickle = new SingleByteReadStream(raw.ToArray());
        var frame = await FrameCodec.ReadFrameAsync(trickle);

        Assert.NotNull(frame);
        Assert.Equal(PacketType.ChatMessage, frame.Value.Type);
        Assert.Equal(payload, frame.Value.Payload);
        Assert.Null(await FrameCodec.ReadFrameAsync(trickle));
    }

    [Fact]
    public async Task ReadFrame_CleanEof_ReturnsNull()
    {
        await using var empty = new MemoryStream();
        var frame = await FrameCodec.ReadFrameAsync(empty);
        Assert.Null(frame);
    }

    [Fact]
    public async Task ReadFrame_TruncatedLength_ThrowsEndOfStream()
    {
        await using var ms = new MemoryStream([0x00, 0x00]);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public async Task ReadFrame_ExceedingMaxFrameSize_ThrowsInvalidData()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, FrameCodec.MaxFrameBytes + 1);
        await using var ms = new MemoryStream(header);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await FrameCodec.ReadFrameAsync(ms));
    }

    private sealed class SingleByteReadStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_pos++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_pos++];
            return ValueTask.FromResult(1);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
