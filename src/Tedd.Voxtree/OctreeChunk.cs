using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

/// <summary>A chunk with immutable voxel channels and optional mutable chunk-level side channels.</summary>
/// <remarks>
/// Encoded voxel-channel memory is borrowed and must remain alive and immutable. Dense factories own
/// their result arrays. Side channels are owned byte arrays; typed spans directly alias those arrays.
/// This type is not thread-safe while side channels are accessed or changed.
/// </remarks>
public sealed class OctreeChunk
{
    private const int HeaderSize = 12;
    private const int ExtendedHeaderSize = 16;
    private const int ExtendedFormatVersion = 3;
    private const int MaximumContiguousCopyLength = 64 * 1024;
    private readonly ReadOnlyMemory<byte>[] _channels;
    private readonly byte[][]? _directChannelArrays;
    private readonly int _voxelSerializedLength;
    private readonly ReadOnlyMemory<byte> _serializedPacket;
    private SideChannelCollection? _sideChannels;

    /// <summary>Validates and retains channel encodings, copying only the memory descriptors.</summary>
    public OctreeChunk(int levels, ReadOnlySpan<ReadOnlyMemory<byte>> channels)
        : this(levels, ValidateAndCopy(levels, channels)) { }

    private OctreeChunk(int levels, ReadOnlyMemory<byte>[] channels,
        ReadOnlyMemory<byte> serializedPacket = default, bool? isEmpty = null,
        SideChannelCollection? sideChannels = null, byte[][]? directChannelArrays = null)
    {
        Levels = levels;
        _channels = channels;
        _directChannelArrays = directChannelArrays ?? TryExtractDirectArrays(channels);
        _serializedPacket = serializedPacket;
        _voxelSerializedLength = ComputeSerializedLength(channels);
        _sideChannels = sideChannels;
        IsEmpty = isEmpty ?? AreAllChannelsEmpty(channels);
    }

    private SideChannelCollection GetOrCreateSideChannels() => _sideChannels ??= new SideChannelCollection();

    private static byte[][]? TryExtractDirectArrays(ReadOnlyMemory<byte>[] channels)
    {
        for (var i = 0; i < channels.Length; i++)
        {
            if (!MemoryMarshal.TryGetArray(channels[i], out var seg) ||
                seg.Array is null || seg.Offset != 0 || seg.Count != seg.Array.Length)
                return null;
        }
        var arrays = new byte[channels.Length][];
        for (var i = 0; i < channels.Length; i++)
        {
            MemoryMarshal.TryGetArray(channels[i], out var seg);
            arrays[i] = seg.Array!;
        }
        return arrays;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetChannelSpanUnchecked(int channel) =>
        _directChannelArrays is { } direct ? direct[channel] : _channels[channel].Span;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte[]? TryGetDirectChannelArray(int channel) =>
        _directChannelArrays is { } direct ? direct[channel] : null;

    private static int ComputeSerializedLength(ReadOnlySpan<ReadOnlyMemory<byte>> channels)
    {
        var length = HeaderSize;
        foreach (var channel in channels) length = checked(length + sizeof(int) + channel.Length);
        return length;
    }

    private static bool AreAllChannelsEmpty(ReadOnlySpan<ReadOnlyMemory<byte>> channels)
    {
        foreach (var channel in channels)
            if (!OctreeCodec.IsEmpty(channel.Span, OctreeCodec.GetStorageKindUnchecked(channel.Span))) return false;
        return true;
    }

    private static unsafe ReadOnlyMemory<byte>[] ValidateAndCopy(int levels, ReadOnlySpan<ReadOnlyMemory<byte>> channels)
    {
        OctreeCodec.ValidateLevels(levels);
        if (channels.IsEmpty) throw new ArgumentException("At least one channel is required.", nameof(channels));
        var copy = channels.ToArray();
        long totalBytes = 0;
        for (int i = 0; i < copy.Length; i++)
        {
            var span = copy[i].Span;
            if (!OctreeSpan.TryCreate(span, out var view) || view.Levels != levels)
                throw new FormatException("Every channel must be a well-formed encoding with the specified depth.");
            totalBytes += span.Length;
        }
        if (copy.Length >= 2 && totalBytes >= 4096 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(copy.Length, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            int failed = 0;
            var state = new ValidateMemoryArrayState(levels, &failed);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(copy.Length, VoxelWorkProfile.ComputeHeavy, &ValidateMemoryArrayWorker, copy, (nint)(&state));
#else
            nint addr = (nint)(&state);
            VoxelWorkScheduler.Execute(copy.Length, VoxelWorkProfile.ComputeHeavy, i => ValidateMemoryArrayWorker(copy, addr, i));
#endif
            if (failed != 0)
                throw new FormatException("Every channel must be a well-formed encoding with the specified depth.");
            return copy;
        }
        for (int i = 0; i < copy.Length; i++)
        {
            var span = copy[i].Span;
            if (!OctreeCodec.IsWellFormed(span, levels, OctreeCodec.GetStorageKindUnchecked(span)))
                throw new FormatException("Every channel must be a well-formed encoding with the specified depth.");
        }
        return copy;
    }

    private readonly unsafe struct ValidateMemoryArrayState
    {
        public readonly int Levels;
        public readonly int* Failed;
        public ValidateMemoryArrayState(int levels, int* failed) { Levels = levels; Failed = failed; }
    }

    private static unsafe void ValidateMemoryArrayWorker(object? channelsObj, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ValidateMemoryArrayState>((void*)statePtr);
        if (Volatile.Read(ref *s.Failed) != 0) return;
        var span = ((ReadOnlyMemory<byte>[])channelsObj!)[idx].Span;
        if (!OctreeCodec.IsWellFormed(span, s.Levels, OctreeCodec.GetStorageKindUnchecked(span)))
            Volatile.Write(ref *s.Failed, 1);
    }

    private readonly unsafe struct ValidatePacketChannelsState
    {
        public readonly byte* Data;
        public readonly int* Offsets;
        public readonly int* Lengths;
        public readonly int Levels;
        public readonly int* Failed;
        public readonly int* NonEmpty;

        public ValidatePacketChannelsState(byte* data, int* offsets, int* lengths, int levels, int* failed, int* nonEmpty)
        {
            Data = data; Offsets = offsets; Lengths = lengths; Levels = levels; Failed = failed; NonEmpty = nonEmpty;
        }
    }

    private static unsafe void ValidatePacketChannelWorker(object? _, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ValidatePacketChannelsState>((void*)statePtr);
        if (Volatile.Read(ref *s.Failed) != 0) return;
        var slice = new ReadOnlySpan<byte>(s.Data + s.Offsets[idx], s.Lengths[idx]);
        var kind = OctreeCodec.GetStorageKindUnchecked(slice);
        if (!OctreeCodec.IsWellFormed(slice, s.Levels, kind))
        {
            Volatile.Write(ref *s.Failed, 1);
            return;
        }
        if (Volatile.Read(ref *s.NonEmpty) == 0 && !OctreeCodec.IsEmpty(slice, kind))
            Volatile.Write(ref *s.NonEmpty, 1);
    }

    private static unsafe bool ValidatePacketChannels(ReadOnlySpan<byte> data, int levels,
        ReadOnlySpan<int> offsets, ReadOnlySpan<int> lengths, out bool isEmpty)
    {
        int count = offsets.Length;
        int failed = 0;
        int nonEmpty = 0;
        if (count >= 2 && data.Length >= 4096 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(count, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            fixed (byte* dataPtr = data)
            fixed (int* offPtr = offsets)
            fixed (int* lenPtr = lengths)
            {
                var state = new ValidatePacketChannelsState(dataPtr, offPtr, lenPtr, levels, &failed, &nonEmpty);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(count, VoxelWorkProfile.ComputeHeavy, &ValidatePacketChannelWorker, null, (nint)(&state));
#else
                nint addr = (nint)(&state);
                VoxelWorkScheduler.Execute(count, VoxelWorkProfile.ComputeHeavy, i => ValidatePacketChannelWorker(null, addr, i));
#endif
            }
            isEmpty = nonEmpty == 0;
            return failed == 0;
        }
        for (int i = 0; i < count; i++)
        {
            var slice = data.Slice(offsets[i], lengths[i]);
            var kind = OctreeCodec.GetStorageKindUnchecked(slice);
            if (!OctreeCodec.IsWellFormed(slice, levels, kind))
            {
                isEmpty = false;
                return false;
            }
            if (nonEmpty == 0 && !OctreeCodec.IsEmpty(slice, kind))
                nonEmpty = 1;
        }
        isEmpty = nonEmpty == 0;
        return true;
    }

    /// <summary>The chunk depth, in 0..Octree.MaxLevels.</summary>
    public int Levels { get; }
    /// <summary>The chunk side length.</summary>
    public int SideLength => 1 << Levels;
    /// <summary>The number of independent channels.</summary>
    public int ChannelCount => _channels.Length;
    /// <summary>Whether every voxel in every voxel channel is zero.</summary>
    public bool IsEmpty { get; }
    /// <summary>The number of chunk-level side channels.</summary>
    public int SideChannelCount => _sideChannels?.Count ?? 0;
    /// <summary>Creates an exclusively owned, mutable Morton-order copy for intensive editing.</summary>
    public HotOctreeChunk MarkHot() => HotOctreeChunk.FromChunk(this);
    /// <summary>Creates an owned snapshot from channel-major dense data in either order.</summary>
    public static OctreeChunk FromDense(int levels, int channelCount, ReadOnlySpan<uint> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        OctreeCodec.ValidateLevels(levels); DenseVoxel.Validate(layout);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        var count = OctreeCodec.GetVoxelCount(levels);
        if (values.Length != checked(count * channelCount)) throw new ArgumentException("Incorrect dense channel count.", nameof(values));
        var directArrays = new byte[channelCount][];
        if (channelCount >= 2 && (long)count * channelCount >= 32768L &&
            VoxelWorkScheduler.ComputeTargetConcurrency(channelCount, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            BuildChannelsParallel(values, levels, channelCount, count, layout, directArrays);
        }
        else
        {
            for (var i = 0; i < channelCount; i++)
                directArrays[i] = OctreeCodec.BuildOwned(values.Slice(i * count, count), levels, layout);
        }
        var channels = new ReadOnlyMemory<byte>[channelCount];
        bool isEmpty = true;
        for (var i = 0; i < channelCount; i++)
        {
            var arr = directArrays[i];
            channels[i] = arr;
            if (isEmpty && !OctreeCodec.IsEmpty(arr, OctreeCodec.GetStorageKindUnchecked(arr)))
                isEmpty = false;
        }
        return new OctreeChunk(levels, channels, isEmpty: isEmpty, directChannelArrays: directArrays);
    }

    private readonly unsafe struct ChannelBuildState
    {
        public readonly uint* Values;
        public readonly int Levels;
        public readonly int Count;
        public readonly DenseVoxelLayout Layout;

        public ChannelBuildState(uint* values, int levels, int count, DenseVoxelLayout layout)
        {
            Values = values; Levels = levels; Count = count; Layout = layout;
        }
    }

    private static unsafe void BuildChannelWorker(object? arraysObj, nint statePtr, int ch)
    {
        var arrays = (byte[][])arraysObj!;
        ref readonly var s = ref Unsafe.AsRef<ChannelBuildState>((void*)statePtr);
        arrays[ch] = OctreeCodec.BuildOwned(new ReadOnlySpan<uint>(s.Values + (long)ch * s.Count, s.Count), s.Levels, s.Layout);
    }

    private static unsafe void BuildChannelsParallel(ReadOnlySpan<uint> values, int levels, int channelCount,
        int count, DenseVoxelLayout layout, byte[][] directArrays)
    {
        fixed (uint* srcPtr = values)
        {
            var state = new ChannelBuildState(srcPtr, levels, count, layout);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(channelCount, VoxelWorkProfile.ComputeHeavy, &BuildChannelWorker, directArrays, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            VoxelWorkScheduler.Execute(channelCount, VoxelWorkProfile.ComputeHeavy, ch => BuildChannelWorker(directArrays, stateAddr, ch));
#endif
        }
    }
    /// <summary>Creates an owned chunk from one uniform value per channel without a dense source.</summary>
    public static OctreeChunk FromUniform(int levels, ReadOnlySpan<uint> values)
    {
        OctreeCodec.ValidateLevels(levels);
        if (values.IsEmpty) throw new ArgumentException("At least one channel value is required.", nameof(values));
        var channels = new ReadOnlyMemory<byte>[values.Length];
        for (var i = 0; i < values.Length; i++)
            channels[i] = OctreeCodec.BuildUniformOwned(values[i], levels);
        return new OctreeChunk(levels, channels);
    }

    /// <summary>Creates an all-zero chunk without allocating or traversing a dense volume.</summary>
    public static OctreeChunk Empty(int levels, int channelCount)
    {
        OctreeCodec.ValidateLevels(levels);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        ReadOnlyMemory<byte> zero = new byte[] { 0x4f, (byte)(0x41 | (levels << 2)), 0 };
        var channels = new ReadOnlyMemory<byte>[channelCount];
        channels.AsSpan().Fill(zero);
        return new OctreeChunk(levels, channels);
    }
    /// <summary>Gets a zero-copy view of a channel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public OctreeSpan GetChannel(int channel)
    {
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        var data = GetChannelSpanUnchecked(channel);
        return OctreeSpan.CreateTrusted(data, Levels, OctreeCodec.GetStorageKindUnchecked(data));
    }
    /// <summary>Gets a channel's encoded bytes for persistence or caching.</summary>
    public ReadOnlyMemory<byte> GetChannelData(int channel)
    {
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        return _channels[channel];
    }

    /// <summary>Gets a side-channel identifier by ascending index.</summary>
    public int GetSideChannelId(int index)
    {
        if ((uint)index >= (uint)SideChannelCount) throw new ArgumentOutOfRangeException(nameof(index));
        return _sideChannels!.GetId(index);
    }

    /// <summary>Creates an owned zero-initialized byte side channel.</summary>
    public Span<byte> CreateSideChannel(int channelId, int byteLength) =>
        GetOrCreateSideChannels().Create(channelId, byteLength);

    /// <summary>Creates an owned side channel by copying a caller array.</summary>
    public Span<byte> CreateSideChannel(int channelId, byte[] source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return GetOrCreateSideChannels().Create(channelId, source);
    }

    /// <summary>Creates or replaces a byte side channel by copying a caller array.</summary>
    public Span<byte> SetSideChannel(int channelId, byte[] source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return GetOrCreateSideChannels().Set(channelId, source);
    }

    /// <summary>Gets direct mutable access to an owned byte side channel.</summary>
    public Span<byte> GetSideChannel(int channelId)
    {
        if (_sideChannels is null)
        {
            if (channelId < 0) throw new ArgumentOutOfRangeException(nameof(channelId));
            throw new KeyNotFoundException($"Side channel {channelId} does not exist.");
        }
        return _sideChannels.Get(channelId);
    }

    /// <summary>Gets direct mutable typed access to an owned side channel.</summary>
    public Span<T> GetSideChannel<T>(int channelId) where T : unmanaged =>
        MemoryMarshal.Cast<byte, T>(GetSideChannel(channelId));

    /// <summary>Deletes a side channel. Returns false when the identifier does not exist.</summary>
    public bool DeleteSideChannel(int channelId)
    {
        if (_sideChannels is null)
        {
            if (channelId < 0) throw new ArgumentOutOfRangeException(nameof(channelId));
            return false;
        }
        return _sideChannels.Delete(channelId);
    }

    internal void CopySideChannelsTo(OctreeChunk destination)
    {
        if (_sideChannels is null || _sideChannels.Count == 0) return;
        var dst = destination.GetOrCreateSideChannels();
        for (var index = 0; index < _sideChannels.Count; index++)
            dst.Create(_sideChannels.GetId(index), _sideChannels.GetDataAt(index));
    }
    internal OctreeChunk WithPatchedChannels(byte[]?[] patches)
    {
        var channels = (ReadOnlyMemory<byte>[])_channels.Clone();
        byte[][]? direct = _directChannelArrays is { } existing ? (byte[][])existing.Clone() : null;
        for (var channel = 0; channel < channels.Length; channel++)
        {
            if (patches[channel] is { } data)
            {
                channels[channel] = data;
                if (direct is not null) direct[channel] = data;
            }
        }
        return WithOwnedChannels(channels, direct);
    }

    internal OctreeChunk WithOwnedChannels(ReadOnlyMemory<byte>[] channels, byte[][]? directChannelArrays = null) =>
        new(Levels, channels,
            sideChannels: _sideChannels is { Count: > 0 } sc ? sc.Clone() : null,
            directChannelArrays: directChannelArrays);
    /// <summary>Rebuilds only one changed dense channel and returns a new snapshot sharing the other encodings.</summary>
    public OctreeChunk WithDenseChannel(int channel, ReadOnlySpan<uint> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        _ = GetChannelData(channel);
        var encoded = OctreeCodec.BuildOwned(values, Levels, layout);
        var channels = (ReadOnlyMemory<byte>[])_channels.Clone();
        channels[channel] = encoded;
        return WithOwnedChannels(channels);
    }
    /// <summary>Extracts all channels into consecutive dense block slices in the selected order.</summary>
    public void CopyBlockTo(int x, int y, int z, int levels, Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        OctreeCodec.ValidateLevels(levels); DenseVoxel.Validate(layout);
        var side = 1 << levels;
        OctreeQueries.Validate(GetChannel(0), new VoxelBox(x, y, z, checked(x + side), checked(y + side), checked(z + side)));
        var count = OctreeCodec.GetVoxelCount(levels);
        var total = checked(count * ChannelCount);
        if (destination.Length < total) throw new ArgumentException("Destination is too short.", nameof(destination));
        destination = destination[..total];
        foreach (var channel in _channels)
            if (MemoryMarshal.AsBytes(destination).Overlaps(channel.Span)) throw new ArgumentException("Destination overlaps a channel encoding.");
        if (ChannelCount >= 2 && total >= 32768 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(ChannelCount, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            CopyBlockChannelsParallel(x, y, z, levels, count, destination, layout);
            return;
        }
        for (var i = 0; i < ChannelCount; i++) GetChannel(i).CopyBlockTo(x, y, z, levels, destination.Slice(i * count, count), layout);
    }

    private readonly unsafe struct ChannelCopyState
    {
        public readonly uint* Destination;
        public readonly int X, Y, Z, Levels, Count;
        public readonly DenseVoxelLayout Layout;

        public ChannelCopyState(uint* destination, int x, int y, int z, int levels, int count, DenseVoxelLayout layout)
        {
            Destination = destination; X = x; Y = y; Z = z; Levels = levels; Count = count; Layout = layout;
        }
    }

    private static unsafe void CopyChannelWorker(object? chunkObj, nint statePtr, int ch)
    {
        var chunk = (OctreeChunk)chunkObj!;
        ref readonly var s = ref Unsafe.AsRef<ChannelCopyState>((void*)statePtr);
        chunk.GetChannel(ch).CopyBlockTo(s.X, s.Y, s.Z, s.Levels, new Span<uint>(s.Destination + (long)ch * s.Count, s.Count), s.Layout);
    }

    private unsafe void CopyBlockChannelsParallel(int x, int y, int z, int levels, int count,
        Span<uint> destination, DenseVoxelLayout layout)
    {
        fixed (uint* dstPtr = destination)
        {
            var state = new ChannelCopyState(dstPtr, x, y, z, levels, count, layout);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(ChannelCount, VoxelWorkProfile.ComputeHeavy, &CopyChannelWorker, this, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            VoxelWorkScheduler.Execute(ChannelCount, VoxelWorkProfile.ComputeHeavy, ch => CopyChannelWorker(this, stateAddr, ch));
#endif
        }
    }
    /// <summary>Gets the byte count for the versioned chunk packet, including side channels.</summary>
    public int SerializedLength => SideChannelCount == 0
        ? _voxelSerializedLength
        : checked(ExtendedHeaderSize + ChannelCount * 2 * sizeof(int) +
                  SideChannelCount * 3 * sizeof(int) +
                  _voxelSerializedLength - HeaderSize - ChannelCount * sizeof(int) +
                  _sideChannels!.PayloadLength);
    internal int SideChannelSerializedLength => SerializedLength - _voxelSerializedLength;

    /// <summary>Gets the maximum packet capacity for a voxel-only chunk schema.</summary>
    public static int GetMaximumSerializedLength(int levels, int channelCount)
    {
        OctreeCodec.ValidateLevels(levels);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        return checked(HeaderSize + channelCount * (sizeof(int) + Octree.GetMaximumSize(levels)));
    }

    /// <summary>Gets the maximum packet capacity for a schema and a bounded set of side channels.</summary>
    public static int GetMaximumSerializedLength(int levels, int channelCount,
        int sideChannelCount, int sideChannelPayloadLength)
    {
        OctreeCodec.ValidateLevels(levels);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        if (sideChannelCount < 0) throw new ArgumentOutOfRangeException(nameof(sideChannelCount));
        if (sideChannelPayloadLength < 0) throw new ArgumentOutOfRangeException(nameof(sideChannelPayloadLength));
        if (sideChannelCount == 0)
        {
            if (sideChannelPayloadLength != 0)
                throw new ArgumentException("A side-channel payload requires at least one side channel.",
                    nameof(sideChannelPayloadLength));
            return GetMaximumSerializedLength(levels, channelCount);
        }
        return checked(ExtendedHeaderSize + channelCount * 2 * sizeof(int) +
                       sideChannelCount * 3 * sizeof(int) +
                       channelCount * Octree.GetMaximumSize(levels) + sideChannelPayloadLength);
    }

    /// <summary>Gets the original contiguous packet when this chunk was loaded from a legacy voxel-only packet.</summary>
    public bool TryGetSerializedData(out ReadOnlyMemory<byte> packet)
    {
        packet = SideChannelCount == 0 ? _serializedPacket : default;
        return !packet.IsEmpty;
    }
    /// <summary>Saves all channels and their shared depth into caller memory. Returns bytes written.</summary>
    public int CopyEncodedTo(Span<byte> destination)
    {
        if (TryCopyEncodedTo(destination, out var bytesWritten)) return bytesWritten;
        throw new ArgumentException("Destination is too short.", nameof(destination));
    }
    /// <summary>Attempts to save this chunk into reusable caller memory.</summary>
    public bool TryCopyEncodedTo(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        var length = SerializedLength;
        if (destination.Length < length) return false;
        destination = destination[..length];
        if (SideChannelCount == 0 && !_serializedPacket.IsEmpty)
        {
            if (destination.Overlaps(_serializedPacket.Span))
                throw new ArgumentException("Destination overlaps the encoded packet.", nameof(destination));
            if (length <= MaximumContiguousCopyLength)
            {
                _serializedPacket.Span.CopyTo(destination);
                bytesWritten = length;
                return true;
            }
        }
        else
        {
            foreach (var channel in _channels)
                if (destination.Overlaps(channel.Span)) throw new ArgumentException("Destination overlaps a channel encoding.");
        }
        if (SideChannelCount != 0)
        {
            destination[0] = 0x4f; destination[1] = 0x43;
            destination[2] = ExtendedFormatVersion; destination[3] = (byte)Levels;
            BinaryPrimitives.WriteInt32LittleEndian(destination[4..], ChannelCount);
            BinaryPrimitives.WriteInt32LittleEndian(destination[8..], length);
            BinaryPrimitives.WriteInt32LittleEndian(destination[12..], SideChannelCount);

            var channelHeaderOffset = ExtendedHeaderSize;
            var sideHeaderOffset = checked(channelHeaderOffset + ChannelCount * 2 * sizeof(int));
            var payloadOffset = checked(sideHeaderOffset + SideChannelCount * 3 * sizeof(int));
            foreach (var channel in _channels)
            {
                BinaryPrimitives.WriteInt32LittleEndian(destination[channelHeaderOffset..], channel.Length);
                BinaryPrimitives.WriteInt32LittleEndian(destination[(channelHeaderOffset + sizeof(int))..], payloadOffset);
                channelHeaderOffset += 2 * sizeof(int);
                channel.Span.CopyTo(destination[payloadOffset..]);
                payloadOffset += channel.Length;
            }
            for (var index = 0; index < SideChannelCount; index++)
            {
                var data = _sideChannels!.GetDataAt(index);
                BinaryPrimitives.WriteInt32LittleEndian(destination[sideHeaderOffset..], _sideChannels.GetId(index));
                BinaryPrimitives.WriteInt32LittleEndian(destination[(sideHeaderOffset + sizeof(int))..], data.Length);
                BinaryPrimitives.WriteInt32LittleEndian(destination[(sideHeaderOffset + 2 * sizeof(int))..], payloadOffset);
                sideHeaderOffset += 3 * sizeof(int);
                data.CopyTo(destination[payloadOffset..]);
                payloadOffset += data.Length;
            }
            bytesWritten = length;
            return true;
        }

        destination[0] = 0x4f; destination[1] = 0x43; destination[2] = 1; destination[3] = (byte)Levels;
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..], ChannelCount);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], length);
        var offset = HeaderSize;
        foreach (var channel in _channels)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination[offset..], channel.Length);
            offset += sizeof(int); channel.Span.CopyTo(destination[offset..]); offset += channel.Length;
        }
        bytesWritten = length;
        return true;
    }

    /// <summary>Validates and loads a chunk packet without copying its channel payloads.</summary>
    /// <remarks>The exact packet memory must remain immutable and alive until this chunk and its users are released.</remarks>
    public static OctreeChunk FromEncoded(ReadOnlyMemory<byte> encoded)
    {
        var data = encoded.Span;
        if (data.Length < HeaderSize || data[0] != 0x4f || data[1] != 0x43 ||
            data[3] > Octree.MaxLevels || BinaryPrimitives.ReadInt32LittleEndian(data[8..]) != data.Length)
            throw new FormatException("Invalid chunk packet header.");
        if (data[2] == ExtendedFormatVersion) return FromExtendedEncoded(encoded);
        if (data[2] != 1) throw new FormatException("Invalid chunk packet header.");

        var count = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (count <= 0 || count > (data.Length - HeaderSize) / 7) throw new FormatException("Invalid channel count.");
        int levels = data[3];
        int[]? rented = count > 64 ? ArrayPool<int>.Shared.Rent(count * 2) : null;
        try
        {
            Span<int> offsets = rented is not null ? rented.AsSpan(0, count) : stackalloc int[count];
            Span<int> lengths = rented is not null ? rented.AsSpan(count, count) : stackalloc int[count];
            var offset = HeaderSize;
            // Validate framing & headers before allocating descriptors for untrusted input.
            for (var i = 0; i < count; i++)
            {
                if (data.Length - offset < 4) throw new FormatException("Truncated channel header.");
                var length = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]); offset += 4;
                if (length < 3 || length > data.Length - offset ||
                    !OctreeSpan.TryCreate(data.Slice(offset, length), out var channel) || channel.Levels != levels)
                    throw new FormatException("Invalid channel payload.");
                offsets[i] = offset;
                lengths[i] = length;
                offset += length;
            }
            if (offset != data.Length) throw new FormatException("Trailing chunk packet data.");
            if (!ValidatePacketChannels(data, levels, offsets, lengths, out var isEmpty))
                throw new FormatException("Invalid channel payload.");
            var channels = new ReadOnlyMemory<byte>[count];
            for (var i = 0; i < count; i++)
                channels[i] = encoded.Slice(offsets[i], lengths[i]);
            return new OctreeChunk(levels, channels, encoded, isEmpty);
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static OctreeChunk FromExtendedEncoded(ReadOnlyMemory<byte> encoded)
    {
        var data = encoded.Span;
        if (data.Length < ExtendedHeaderSize) throw new FormatException("Invalid chunk packet header.");
        var channelCount = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var sideChannelCount = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
        if (channelCount <= 0 || sideChannelCount < 0) throw new FormatException("Invalid channel count.");

        var directoryLength = (long)ExtendedHeaderSize + (long)channelCount * 2 * sizeof(int) +
                              (long)sideChannelCount * 3 * sizeof(int);
        if (directoryLength > data.Length) throw new FormatException("Truncated chunk directory.");

        int levels = data[3];
        var channelHeaderOffset = ExtendedHeaderSize;
        var sideHeaderOffset = checked(channelHeaderOffset + channelCount * 2 * sizeof(int));
        var expectedPayloadOffset = checked((int)directoryLength);

        int[]? rented = channelCount > 64 ? ArrayPool<int>.Shared.Rent(channelCount * 2) : null;
        try
        {
            Span<int> offsets = rented is not null ? rented.AsSpan(0, channelCount) : stackalloc int[channelCount];
            Span<int> lengths = rented is not null ? rented.AsSpan(channelCount, channelCount) : stackalloc int[channelCount];
            for (var index = 0; index < channelCount; index++)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(data[channelHeaderOffset..]);
                var position = BinaryPrimitives.ReadInt32LittleEndian(data[(channelHeaderOffset + sizeof(int))..]);
                channelHeaderOffset += 2 * sizeof(int);
                if (length < 3 || position != expectedPayloadOffset || length > data.Length - position ||
                    !OctreeSpan.TryCreate(data.Slice(position, length), out var channel) ||
                    channel.Levels != levels)
                    throw new FormatException("Invalid channel payload.");
                offsets[index] = position;
                lengths[index] = length;
                expectedPayloadOffset += length;
            }

            var previousId = -1;
            for (var index = 0; index < sideChannelCount; index++)
            {
                var channelId = BinaryPrimitives.ReadInt32LittleEndian(data[sideHeaderOffset..]);
                var length = BinaryPrimitives.ReadInt32LittleEndian(data[(sideHeaderOffset + sizeof(int))..]);
                var position = BinaryPrimitives.ReadInt32LittleEndian(data[(sideHeaderOffset + 2 * sizeof(int))..]);
                sideHeaderOffset += 3 * sizeof(int);
                if (channelId <= previousId || length < 0 || position != expectedPayloadOffset ||
                    length > data.Length - position)
                    throw new FormatException("Invalid side-channel payload.");
                previousId = channelId;
                expectedPayloadOffset += length;
            }
            if (expectedPayloadOffset != data.Length) throw new FormatException("Trailing chunk packet data.");

            if (!ValidatePacketChannels(data, levels, offsets, lengths, out var isEmpty))
                throw new FormatException("Invalid channel payload.");

            var channels = new ReadOnlyMemory<byte>[channelCount];
            for (var index = 0; index < channelCount; index++)
                channels[index] = encoded.Slice(offsets[index], lengths[index]);

            SideChannelCollection? sideChannels = sideChannelCount > 0 ? new SideChannelCollection() : null;
            sideHeaderOffset = ExtendedHeaderSize + channelCount * 2 * sizeof(int);
            for (var index = 0; index < sideChannelCount; index++)
            {
                var channelId = BinaryPrimitives.ReadInt32LittleEndian(data[sideHeaderOffset..]);
                var length = BinaryPrimitives.ReadInt32LittleEndian(data[(sideHeaderOffset + sizeof(int))..]);
                var position = BinaryPrimitives.ReadInt32LittleEndian(data[(sideHeaderOffset + 2 * sizeof(int))..]);
                sideHeaderOffset += 3 * sizeof(int);
                sideChannels!.Create(channelId, data.Slice(position, length));
            }
            return new OctreeChunk(levels, channels, isEmpty: isEmpty, sideChannels: sideChannels);
        }
        finally
        {
            if (rented is not null) ArrayPool<int>.Shared.Return(rented);
        }
    }
}
