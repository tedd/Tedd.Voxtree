using System;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

/// <summary>A mutable, Morton-ordered dense chunk for edit-intensive workloads.</summary>
/// <remarks>
/// A hot chunk is exclusively owned and is not thread-safe. Worlds continue exposing the
/// immutable source snapshot until this editor is committed back to them. Commit encodes
/// every channel once and closes the editor; the resulting <see cref="OctreeChunk"/> has immutable voxel channels.
/// </remarks>
public sealed class HotOctreeChunk
{
    private uint[]? _values;
    private readonly int _channelStride;
    private OctreeChunk? _committed;

    private HotOctreeChunk(int levels, int channelCount, uint[] values,
        OctreeChunk? sourceChunk, bool sourceWasKnownEmpty)
    {
        Levels = levels;
        SideLength = 1 << levels;
        _channelStride = OctreeCodec.GetVoxelCount(levels);
        ChannelCount = channelCount;
        _values = values;
        SourceChunk = sourceChunk;
        SourceWasKnownEmpty = sourceWasKnownEmpty;
    }

    /// <summary>The chunk depth.</summary>
    public int Levels { get; }
    /// <summary>The chunk side length.</summary>
    public int SideLength { get; }
    /// <summary>The channel count.</summary>
    public int ChannelCount { get; }
    /// <summary>The fixed dense storage order.</summary>
    public DenseVoxelLayout Layout => DenseVoxelLayout.Morton;
    /// <summary>Whether this editor still owns mutable dense storage.</summary>
    public bool IsHot => _values is not null;
    /// <summary>The immutable result after commit; null while the chunk remains hot.</summary>
    public OctreeChunk? CommittedChunk => _committed;

    internal OctreeChunk? SourceChunk { get; }
    internal bool SourceWasKnownEmpty { get; }

    /// <summary>Creates a mutable Morton-ordered copy of an immutable chunk.</summary>
    public static HotOctreeChunk FromChunk(OctreeChunk chunk)
    {
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        var values = new uint[checked(OctreeCodec.GetVoxelCount(chunk.Levels) * chunk.ChannelCount)];
        chunk.CopyBlockTo(0, 0, 0, chunk.Levels, values, DenseVoxelLayout.Morton);
        return new HotOctreeChunk(chunk.Levels, chunk.ChannelCount, values, chunk, false);
    }

    internal static HotOctreeChunk FromChunkReplacingChannels(OctreeChunk chunk, uint[]?[] replacements)
    {
        var count = OctreeCodec.GetVoxelCount(chunk.Levels);
        var values = new uint[checked(count * chunk.ChannelCount)];
        for (var channel = 0; channel < chunk.ChannelCount; channel++)
        {
            var destination = values.AsSpan(channel * count, count);
            if (replacements[channel] is { } replacement)
                replacement.AsSpan(0, count).CopyTo(destination);
            else
                chunk.GetChannel(channel).CopyBlockTo(0, 0, 0, chunk.Levels,
                    destination, DenseVoxelLayout.Morton);
        }
        return new HotOctreeChunk(chunk.Levels, chunk.ChannelCount, values, chunk, false);
    }

    /// <summary>Creates a mutable all-zero chunk in Morton order.</summary>
    public static HotOctreeChunk Empty(int levels, int channelCount)
    {
        OctreeCodec.ValidateLevels(levels);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        return new HotOctreeChunk(levels, channelCount,
            new uint[checked(OctreeCodec.GetVoxelCount(levels) * channelCount)], null, false);
    }

    internal static HotOctreeChunk FromKnownEmpty(int levels, int channelCount) =>
        new(levels, channelCount,
            new uint[checked(OctreeCodec.GetVoxelCount(levels) * channelCount)], null, true);

    /// <summary>Reads or writes a chunk-local voxel.</summary>
    public uint this[int channel, int x, int y, int z]
    {
        get => GetVoxel(channel, x, y, z);
        set => GetVoxel(channel, x, y, z) = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref uint GetVoxel(int channel, int x, int y, int z)
    {
        var values = GetValues();
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        var index = DenseVoxel.CheckedIndex(x, y, z, SideLength, DenseVoxelLayout.Morton);
        return ref values[channel * _channelStride + index];
    }

    /// <summary>Returns the mutable Morton-ordered slice for one channel.</summary>
    public Span<uint> GetChannelSpan(int channel)
    {
        var values = GetValues();
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        return values.AsSpan(channel * _channelStride, _channelStride);
    }

    /// <summary>Returns a mutable multi-channel Morton-order view.</summary>
    public DenseVoxelBlockSpan AsSpan() =>
        new(GetValues(), Levels, ChannelCount, DenseVoxelLayout.Morton);

    /// <summary>Encodes the dense channels into an immutable octree chunk and closes this editor.</summary>
    public OctreeChunk Commit()
    {
        if (_committed is not null) return _committed;
        var chunk = BuildSnapshot();
        Complete(chunk);
        return chunk;
    }

    /// <summary>Equivalent to <see cref="Commit"/>.</summary>
    public OctreeChunk UnmarkHot() => Commit();

    internal OctreeChunk BuildSnapshot()
    {
        if (_committed is not null) return _committed;
        var snapshot = OctreeChunk.FromDense(Levels, ChannelCount, GetValues(), DenseVoxelLayout.Morton);
        SourceChunk?.CopySideChannelsTo(snapshot);
        return snapshot;
    }

    internal void Complete(OctreeChunk chunk)
    {
        _committed = chunk;
        _values = null;
    }

    private uint[] GetValues() => _values ??
        throw new InvalidOperationException("The hot chunk has already been committed.");
}
