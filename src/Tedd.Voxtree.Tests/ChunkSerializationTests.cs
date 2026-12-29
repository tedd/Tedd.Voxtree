namespace Tedd.Voxtree.Tests;

public sealed class ChunkSerializationTests
{
    [Fact]
    public void ReusableBufferSerializationReportsCapacityAndPreservesFailureDestination()
    {
        var values = TestData.Coordinates(3);
        var chunk = OctreeChunk.FromDense(3, 1, values);
        var capacity = OctreeChunk.GetMaximumSerializedLength(3, 1);
        Assert.True(capacity >= chunk.SerializedLength);

        var destination = Enumerable.Repeat((byte)0xa5, capacity).ToArray();
        Assert.True(chunk.TryCopyEncodedTo(destination, out var written));
        Assert.Equal(chunk.SerializedLength, written);
        Assert.All(destination.AsSpan(written).ToArray(), value => Assert.Equal(0xa5, value));

        var tooShort = Enumerable.Repeat((byte)0x5a, chunk.SerializedLength - 1).ToArray();
        Assert.False(chunk.TryCopyEncodedTo(tooShort, out written));
        Assert.Equal(0, written);
        Assert.All(tooShort, value => Assert.Equal(0x5a, value));
    }

    [Fact]
    public void LoadedChunkRetainsAndCopiesTheOriginalContiguousPacket()
    {
        var source = OctreeChunk.FromDense(3, 1, TestData.Coordinates(3));
        var packet = new byte[source.SerializedLength];
        source.CopyEncodedTo(packet);

        var loaded = OctreeChunk.FromEncoded(packet);
        Assert.True(loaded.TryGetSerializedData(out var retained));
        Assert.True(retained.Span.Overlaps(packet));

        var copy = new byte[packet.Length];
        Assert.True(loaded.TryCopyEncodedTo(copy, out var written));
        Assert.Equal(packet.Length, written);
        Assert.Equal(packet, copy);
        Assert.Throws<ArgumentException>(() => loaded.CopyEncodedTo(packet));
    }

    [Fact]
    public void LoadedLargeChunkUsesReusableDestinationWithoutChangingPacketBytes()
    {
        var values = TestData.Coordinates(5);
        var source = OctreeChunk.FromDense(5, 1, values);
        var packet = new byte[source.SerializedLength];
        source.CopyEncodedTo(packet);
        Assert.True(packet.Length > 64 * 1024);

        var loaded = OctreeChunk.FromEncoded(packet);
        var copy = new byte[packet.Length];
        Assert.True(loaded.TryCopyEncodedTo(copy, out var written));
        Assert.Equal(packet.Length, written);
        Assert.Equal(packet, copy);
        Assert.Throws<ArgumentException>(() => loaded.CopyEncodedTo(packet));
    }

    [Fact]
    public void ChunkSpanParsesCallerMemoryWithoutAllocationAndValidatesOnDemand()
    {
        var values = new uint[2 * 512];
        values[123] = 17;
        values[512 + 456] = 29;
        var source = OctreeChunk.FromDense(3, 2, values);
        var packet = new byte[source.SerializedLength];
        source.CopyEncodedTo(packet);

        Assert.True(OctreeChunkSpan.TryCreate(packet, out var view));
        Assert.Equal(3, view.Levels);
        Assert.Equal(2, view.ChannelCount);
        Assert.Equal(packet.Length, view.SerializedLength);
        Assert.True(view.IsWellFormed());
        Assert.True(OctreeChunkSpan.TryCreateValidated(packet, out var validated));
        Assert.Equal(view.ChannelCount, validated.ChannelCount);
        Assert.Equal(17u, view.GetChannel(0).Get(1, 7, 3));
        Assert.Equal(29u, view.GetChannel(1).Get(7, 1, 0));
        Assert.True(view.Data.Overlaps(packet));

        var channelIndex = 0;
        foreach (var channel in view.EnumerateChannelData())
        {
            Assert.True(channel.SequenceEqual(view.GetChannelData(channelIndex)));
            channelIndex++;
        }
        Assert.Equal(view.ChannelCount, channelIndex);

        var expectedChecksum = ParseRepeatedly(packet);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var checksum = ParseRepeatedly(packet);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(expectedChecksum, checksum);

        Assert.False(OctreeChunkSpan.TryCreate(packet.AsSpan(0, packet.Length - 1), out _));
        Assert.False(OctreeChunkSpan.TryCreateValidated(packet.AsSpan(0, packet.Length - 1), out _));
    }

    [Fact]
    public void GenericChunkSpanAndReusableSerializationPreserveExactValues()
    {
        var values = Enumerable.Range(0, 128).Select(value => (ulong)value << 32).ToArray();
        var source = OctreeChunk<ulong>.FromDense(2, 2, values);
        var packet = new byte[OctreeChunk<ulong>.GetMaximumSerializedLength(2, 2)];
        Assert.True(source.TryCopyEncodedTo(packet, out var written));

        Assert.True(OctreeChunkSpan<ulong>.TryCreate(packet.AsSpan(0, written), out var view));
        Assert.True(view.IsWellFormed());
        Assert.True(OctreeChunkSpan<ulong>.TryCreateValidated(packet.AsSpan(0, written), out var validated));
        Assert.Equal(view.ChannelCount, validated.ChannelCount);
        Assert.Equal(values[64 + 27], view.GetChannel(1).Get(1, 2, 3));

        var channelIndex = 0;
        foreach (var channel in view.EnumerateChannelData())
        {
            Assert.True(channel.SequenceEqual(view.GetChannelData(channelIndex)));
            channelIndex++;
        }
        Assert.Equal(view.ChannelCount, channelIndex);

        var loaded = OctreeChunk<ulong>.FromEncoded(packet.AsMemory(0, written));
        Assert.True(loaded.TryGetSerializedData(out var retained));
        Assert.Equal(written, retained.Length);
    }

    [Fact]
    public void ParallelMultiChannelFromEncoded_LoadsValidPacketsAndRejectsCorruptedChannels()
    {
        const int levels = 5;
        const int channels = 8;
        int voxelsPerChannel = 1 << (levels * 3);
        var dense = new uint[voxelsPerChannel * channels];
        for (int c = 0; c < channels; c++)
        for (int i = 0; i < voxelsPerChannel; i += 13 + c)
            dense[c * voxelsPerChannel + i] = (uint)(1 + ((i + c) & 127));

        var source = OctreeChunk.FromDense(levels, channels, dense);
        var packet = new byte[source.SerializedLength];
        source.CopyEncodedTo(packet);
        Assert.True(packet.Length > 4096);

        var loaded = OctreeChunk.FromEncoded(packet);
        Assert.Equal(levels, loaded.Levels);
        Assert.Equal(channels, loaded.ChannelCount);
        Assert.False(loaded.IsEmpty);
        for (int c = 0; c < channels; c++)
            Assert.True(loaded.GetChannelData(c).Span.SequenceEqual(source.GetChannelData(c).Span));

        // Extended v3 packet with side channels also exercises parallel validation.
        source.CreateSideChannel(7, new byte[] { 1, 2, 3, 4 });
        var extPacket = new byte[source.SerializedLength];
        source.CopyEncodedTo(extPacket);
        var loadedExt = OctreeChunk.FromEncoded(extPacket);
        Assert.Equal(1, loadedExt.SideChannelCount);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, loadedExt.GetSideChannel(7).ToArray());

        // Corrupt channel 0, middle channel 4, and last channel 7 inside v1 packet; every case must fail.
        int[] offsets = new int[channels];
        int[] lengths = new int[channels];
        int cursor = 12;
        for (int c = 0; c < channels; c++)
        {
            lengths[c] = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(cursor));
            cursor += 4;
            offsets[c] = cursor;
            cursor += lengths[c];
        }
        foreach (int targetCh in new[] { 0, 4, 7 })
        {
            var bad = (byte[])packet.Clone();
            // Corrupt interior body byte near root (not header magic/root length) to exercise TryValidateNode rejection.
            bad[offsets[targetCh] + lengths[targetCh] - 2] ^= 0xFF;
            Assert.Throws<FormatException>(() => OctreeChunk.FromEncoded(bad));

            var mems = Enumerable.Range(0, channels)
                .Select(c => c == targetCh ? (ReadOnlyMemory<byte>)bad.AsMemory(offsets[c], lengths[c]) : source.GetChannelData(c))
                .ToArray();
            Assert.Throws<FormatException>(() => new OctreeChunk(levels, mems));
        }

        // Generic v2 and v4 multi-channel parallel validation parity.
        var denseBytes = new byte[voxelsPerChannel * channels];
        for (int c = 0; c < channels; c++)
        for (int i = 0; i < voxelsPerChannel; i += 11 + c)
            denseBytes[c * voxelsPerChannel + i] = (byte)(1 + ((i + c * 7) & 254));
        var gSource = OctreeChunk<byte>.FromDense(levels, channels, denseBytes);
        var gPacket = new byte[gSource.SerializedLength];
        gSource.CopyEncodedTo(gPacket);
        Assert.True(gPacket.Length > 4096);
        var gLoaded = OctreeChunk<byte>.FromEncoded(gPacket);
        Assert.False(gLoaded.IsEmpty);
        for (int c = 0; c < channels; c++)
            Assert.True(gLoaded.GetChannelData(c).Span.SequenceEqual(gSource.GetChannelData(c).Span));

        var gBad = (byte[])gPacket.Clone();
        gBad[^2] ^= 0xFF;
        Assert.Throws<FormatException>(() => OctreeChunk<byte>.FromEncoded(gBad));
    }

    private static int ParseRepeatedly(byte[] packet)
    {
        var checksum = 0;
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var view = new OctreeChunkSpan(packet);
            checksum += view.ChannelCount + view.GetChannelData(0).Length;
        }
        return checksum;
    }
}
