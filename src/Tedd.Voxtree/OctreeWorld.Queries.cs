using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

public sealed partial class OctreeWorld
{
    private void ValidateBox(VoxelBox box)
    {
        if (box.MinX < 0 || box.MinY < 0 || box.MinZ < 0 || box.MaxX > SideLength || box.MaxY > SideLength || box.MaxZ > SideLength)
            throw new ArgumentOutOfRangeException(nameof(box));
    }
    /// <summary>Reads a channel voxel; false means outside the world or unloaded. Known-empty regions return zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(int channel, int x, int y, int z, out uint value)
    {
        if (_lock.TryBeginOptimisticRead(out var seq))
        {
            ValidateChannel(channel);
            value = 0;
            if ((uint)(x | y | z) >= (uint)SideLength) return false;
            var cache = _chunkCache;
            if (cache is not null)
            {
                int cl = ChunkLevels;
                int cx = x >> cl, cy = y >> cl, cz = z >> cl;
                int idx = ChunkCacheIndex(cx, cy, cz);
#if NET10_0_OR_GREATER
                ref readonly var entry = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cache), (nuint)(uint)idx);
#else
                ref readonly var entry = ref cache[idx];
#endif
                if (entry.Key == MakeChunkCacheKey(cx, cy, cz))
                {
                    var cached = entry.Chunk;
                    if (cached is not null && _lock.ValidateOptimisticRead(seq))
                    {
                        int mask = (1 << cl) - 1;
                        var data = cached.GetChannelSpanUnchecked(channel);
                        value = OctreeCodec.GetTrusted(data, cl, OctreeCodec.GetStorageKindUnchecked(data),
                            x & mask, y & mask, z & mask);
                        return true;
                    }
                }
            }
            if (TryFindOptimistic(x, y, z, out var link, out _, out var chunk) &&
                _lock.ValidateOptimisticRead(seq))
            {
                if (link == 0) return false;
                if (link == -1) return true;
                var mask = ChunkSideLength - 1;
                var data = chunk!.GetChannelSpanUnchecked(channel);
                value = OctreeCodec.GetTrusted(data, ChunkLevels, OctreeCodec.GetStorageKindUnchecked(data),
                    x & mask, y & mask, z & mask);
                return true;
            }
        }
        return TryGetSlow(channel, x, y, z, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetSlow(int channel, int x, int y, int z, out uint value)
    {
        OctreeChunk? chunk;
        int link;
        using (ReadLock())
        {
            ValidateChannel(channel); value = 0;
            if ((uint)(x | y | z) >= (uint)SideLength) return false;
            link = Find(x, y, z, out _);
            if (link == 0) return false;
            if (link == -1) return true;
            chunk = _chunks.Span[-link - 2]!;
        }
        var mask = ChunkSideLength - 1;
        var data = chunk.GetChannelSpanUnchecked(channel);
        value = OctreeCodec.GetTrusted(data, ChunkLevels, OctreeCodec.GetStorageKindUnchecked(data),
            x & mask, y & mask, z & mask);
        return true;
    }

    /// <summary>Reads a channel voxel, throwing for out-of-bounds or unloaded data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Get(int channel, int x, int y, int z)
    {
        if ((uint)(x | y | z) >= (uint)_sideLength)
            ThrowPointOutOfRange();
        long seq = Volatile.Read(ref _lockState.WriteSeq);
        if ((seq & 1L) == 0)
        {
            if ((uint)channel >= (uint)ChannelCount)
                ThrowChannelOutOfRange();
            var cache = _chunkCache;
            if (cache is not null)
            {
                int cl = ChunkLevels;
                int cx = x >> cl, cy = y >> cl, cz = z >> cl;
                int idx = ChunkCacheIndex(cx, cy, cz);
#if NET10_0_OR_GREATER
                ref readonly var entry = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(cache), (nuint)(uint)idx);
#else
                ref readonly var entry = ref cache[idx];
#endif
                if (entry.Key == MakeChunkCacheKey(cx, cy, cz))
                {
                    if (channel == 0 && entry.Channel0 is { } ch0)
                    {
                        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.X86))
                            Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref _lockState.WriteSeq) == seq)
                        {
                            int mask = _chunkMask;
                            return OctreeCodec.GetTrustedArray(ch0, cl, x & mask, y & mask, z & mask);
                        }
                    }
                    else if (entry.Chunk is { } cached)
                    {
                        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.X86))
                            Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref _lockState.WriteSeq) == seq)
                        {
                            int mask = _chunkMask;
                            var data = cached.GetChannelSpanUnchecked(channel);
                            return OctreeCodec.GetTrusted(data, cl, OctreeCodec.GetStorageKindUnchecked(data),
                                x & mask, y & mask, z & mask);
                        }
                    }
                }
            }
        }
        return GetSlow(channel, x, y, z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint GetSlow(int channel, int x, int y, int z)
    {
        if (TryGet(channel, x, y, z, out var value)) return value;
        ThrowUnloadedVoxel();
        return 0;
    }
    /// <summary>Reads a channel value and its stored leaf LOD level.</summary>
    /// <remarks>LOD zero is one voxel; LOD N covers an aligned cube with side 2^N.
    /// Known-empty regions return their collapsed outer region level. Resident chunks return
    /// the selected channel's leaf level, with dense channels returning zero.</remarks>
    public uint Get(int channel, int x, int y, int z, out int lodLevel)
    {
        ValidatePoint(x, y, z);
        if (TryGet(channel, x, y, z, out var value, out lodLevel)) return value;
        throw new InvalidOperationException("The queried voxel is unloaded.");
    }

    /// <summary>Gets the selected channel's stored leaf LOD level and returns its voxel value.</summary>
    public int GetLod(int channel, int x, int y, int z, out uint value)
    {
        value = Get(channel, x, y, z, out var lodLevel);
        return lodLevel;
    }

    /// <summary>Reads a channel value and leaf LOD; false means outside the world or unloaded, with zero outputs.</summary>
    public bool TryGet(int channel, int x, int y, int z, out uint value, out int lodLevel)
    {
        if (_lock.TryBeginOptimisticRead(out var seq))
        {
            ValidateChannel(channel);
            value = default;
            lodLevel = 0;
            if ((uint)(x | y | z) >= (uint)SideLength)
                return false;
            if (TryFindOptimistic(x, y, z, out var link, out var regionLevel, out var chunk) &&
                _lock.ValidateOptimisticRead(seq))
            {
                if (link == 0) return false;
                if (link == -1) { lodLevel = regionLevel; return true; }
                var mask = ChunkSideLength - 1;
                var data = chunk!.GetChannelSpanUnchecked(channel);
                if (!OctreeCodec.TryGetTrusted(data, ChunkLevels, OctreeCodec.GetStorageKindUnchecked(data),
                        x & mask, y & mask, z & mask, out value, out lodLevel))
                    OctreeThrowHelper.ThrowMalformed();
                return true;
            }
        }
        return TryGetLodSlow(channel, x, y, z, out value, out lodLevel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetLodSlow(int channel, int x, int y, int z, out uint value, out int lodLevel)
    {
        OctreeChunk? chunk;
        using (ReadLock())
        {
            ValidateChannel(channel);
            value = default;
            lodLevel = 0;
            if ((uint)(x | y | z) >= (uint)SideLength)
                return false;
            var link = Find(x, y, z, out var regionLevel);
            if (link == 0) return false;
            if (link == -1) { lodLevel = regionLevel; return true; }
            chunk = _chunks.Span[-link - 2]!;
        }
        var mask = ChunkSideLength - 1;
        var data = chunk.GetChannelSpanUnchecked(channel);
        if (!OctreeCodec.TryGetTrusted(data, ChunkLevels, OctreeCodec.GetStorageKindUnchecked(data),
                x & mask, y & mask, z & mask, out value, out lodLevel))
            OctreeThrowHelper.ThrowMalformed();
        return true;
    }

    /// <summary>Determines occupancy. False means unloaded data prevents a conclusive answer.</summary>
    /// <remarks>A known match is conclusive even if other cells are unloaded. A false match result requires all intersecting data to be known.</remarks>
    public bool TryAny(VoxelBox box, int channel, VoxelFilter filter, out bool any)
    {
        using var scope = ReadLock();
        ValidateBox(box); ValidateChannel(channel);
        var state = new WorldQuery { Channel = channel, Filter = filter };
        Visit(_root, Levels, 0, 0, 0, box, ref state);
        any = state.Found; return state.Found || !state.Unknown;
    }
    /// <summary>Tests occupancy, throwing only when unloaded data prevents a conclusive result.</summary>
    public bool Any(VoxelBox box, int channel, VoxelFilter filter)
    {
        if (TryAny(box, channel, filter, out var any)) return any;
        throw new InvalidOperationException("Unloaded data prevents an occupancy decision.");
    }
    /// <summary>True only if the complete queried channel region is known zero. Unloaded is not treated as air.</summary>
    public bool IsKnownEmpty(VoxelBox box, int channel = 0) => TryAny(box, channel, VoxelFilter.NonZero, out var any) && !any;
    /// <summary>Counts matching voxels in Int64. False means the returned count excludes unknown cells.</summary>
    public bool TryCountMatches(VoxelBox box, int channel, VoxelFilter filter, out long count)
    {
        using var scope = ReadLock();
        ValidateBox(box); ValidateChannel(channel);
        long volume = (long)(box.MaxX - box.MinX) * (box.MaxY - box.MinY) * (box.MaxZ - box.MinZ);
        if (filter.MatchesAll)
        {
            // A match-all filter only depends on which regions are loaded.
            count = volume == 0 ? 0 : volume - CountUnloaded(_nodes.Span, _root, Levels, 0, 0, 0, box);
            return count == volume;
        }
        if (_residentChunkCount >= 2 && volume >= 32768L &&
            VoxelWorkScheduler.ComputeTargetConcurrency(_residentChunkCount, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            return TryCountMatchesParallel(box, channel, filter, out count);
        }
        var state = new WorldQuery { Channel = channel, Filter = filter, Counting = true };
        Visit(_root, Levels, 0, 0, 0, box, ref state);
        count = state.Count; return !state.Unknown;
    }

    internal static long CountUnloaded(ReadOnlySpan<int> nodes, int link, int level, int x, int y, int z,
        VoxelBox box)
    {
        if (link < 0) return 0;
        var bounds = NodeBox(x, y, z, level);
        if (box.Contains(bounds)) return CountUnloaded(nodes, link, level);
        if (!box.Intersects(bounds)) return 0;
        if (link == 0)
        {
            var clipped = box.Intersect(bounds);
            return (long)(clipped.MaxX - clipped.MinX) * (clipped.MaxY - clipped.MinY) * (clipped.MaxZ - clipped.MinZ);
        }

        int half = 1 << (level - 1);
        long count = 0;
        var children = nodes.Slice(link - 1, 8);
        for (int i = 0; i < children.Length; i++)
            count += CountUnloaded(nodes, children[i], level - 1, x + (i >> 2) * half,
                y + ((i >> 1) & 1) * half, z + (i & 1) * half, box);
        return count;
    }

    private static long CountUnloaded(ReadOnlySpan<int> nodes, int link, int level)
    {
        if (link <= 0) return link == 0 ? 1L << (3 * level) : 0;
        long count = 0;
        foreach (int child in nodes.Slice(link - 1, 8))
            count += CountUnloaded(nodes, child, level - 1);
        return count;
    }

    private readonly struct ChunkLeafTask
    {
        public readonly OctreeChunk Chunk;
        public readonly VoxelBox Clipped;
        public readonly int OriginX, OriginY, OriginZ;

        public ChunkLeafTask(OctreeChunk chunk, VoxelBox clipped, int ox, int oy, int oz)
        {
            Chunk = chunk; Clipped = clipped; OriginX = ox; OriginY = oy; OriginZ = oz;
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private unsafe bool TryCountMatchesParallel(VoxelBox box, int channel, VoxelFilter filter, out long count)
    {
        var tasks = ArrayPool<ChunkLeafTask>.Shared.Rent(Math.Max(8, _residentChunkCount));
        int taskCount = 0;
        long emptyCount = 0;
        bool unknown = false;
        try
        {
            CollectCountTasks(_root, Levels, 0, 0, 0, box, filter, ref tasks, ref taskCount, ref emptyCount, ref unknown);
            if (taskCount <= 1)
            {
                if (taskCount == 1)
                {
                    ref readonly var t = ref tasks[0];
                    emptyCount += t.Chunk.GetChannel(channel).CountMatches(Translate(t.Clipped, t.OriginX, t.OriginY, t.OriginZ), filter);
                }
                count = emptyCount;
                return !unknown;
            }

            long parallelTotal = emptyCount;
            var localTasks = tasks;
            int[]? rentedCounts = null;
#if NET10_0_OR_GREATER
            int stride = taskCount <= 64 ? 16 : 1;
            int totalSlots = taskCount * stride;
            Span<int> countsSpan = totalSlots <= 1024
                ? stackalloc int[totalSlots]
                : (rentedCounts = ArrayPool<int>.Shared.Rent(totalSlots)).AsSpan(0, totalSlots);
            try
            {
                fixed (int* countsPtr = countsSpan)
                {
                    var workState = new CountParallelState(channel, filter, countsPtr, stride);
                    VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.BandwidthBound, &CountParallelWorker, localTasks, (nint)(&workState));
                }
                for (int i = 0; i < taskCount; i++)
                    parallelTotal += countsSpan[i * stride];
            }
            finally
            {
                if (rentedCounts is not null) ArrayPool<int>.Shared.Return(rentedCounts);
            }
#else
            rentedCounts = ArrayPool<int>.Shared.Rent(taskCount);
            try
            {
                var localCounts = rentedCounts;
                VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, idx =>
                {
                    ref readonly var t = ref localTasks[idx];
                    localCounts[idx] = t.Chunk.GetChannel(channel).CountMatches(Translate(t.Clipped, t.OriginX, t.OriginY, t.OriginZ), filter);
                });
                for (int i = 0; i < taskCount; i++)
                    parallelTotal += localCounts[i];
            }
            finally
            {
                ArrayPool<int>.Shared.Return(rentedCounts);
            }
#endif
            count = parallelTotal;
            return !unknown;
        }
        finally
        {
            Array.Clear(tasks, 0, taskCount);
            ArrayPool<ChunkLeafTask>.Shared.Return(tasks);
        }
    }

#if NET10_0_OR_GREATER
    private readonly unsafe struct CountParallelState
    {
        public readonly int Channel;
        public readonly VoxelFilter Filter;
        public readonly int* Counts;
        public readonly int Stride;

        public CountParallelState(int channel, VoxelFilter filter, int* counts, int stride)
        {
            Channel = channel; Filter = filter; Counts = counts; Stride = stride;
        }
    }

    private static unsafe void CountParallelWorker(object? tasksObj, nint statePtr, int idx)
    {
        var tasks = (ChunkLeafTask[])tasksObj!;
        ref readonly var s = ref Unsafe.AsRef<CountParallelState>((void*)statePtr);
        ref readonly var t = ref tasks[idx];
        s.Counts[idx * s.Stride] = t.Chunk.GetChannel(s.Channel).CountMatches(Translate(t.Clipped, t.OriginX, t.OriginY, t.OriginZ), s.Filter);
    }
#endif

    private void CollectCountTasks(int link, int level, int x, int y, int z, VoxelBox box, VoxelFilter filter,
        ref ChunkLeafTask[] tasks, ref int taskCount, ref long emptyCount, ref bool unknown)
    {
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty) return;
        if (link > 0)
        {
            var half = 1 << (level - 1);
            for (var i = 0; i < 8; i++)
                CollectCountTasks(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                    y + ((i >> 1) & 1) * half, z + (i & 1) * half, clipped, filter,
                    ref tasks, ref taskCount, ref emptyCount, ref unknown);
            return;
        }
        if (link == 0) { unknown = true; return; }
        if (link == -1)
        {
            if (filter.Matches(0))
                emptyCount += (long)(clipped.MaxX - clipped.MinX) * (clipped.MaxY - clipped.MinY) * (clipped.MaxZ - clipped.MinZ);
            return;
        }
        if (taskCount == tasks.Length)
        {
            var grown = ArrayPool<ChunkLeafTask>.Shared.Rent(tasks.Length * 2);
            Array.Copy(tasks, grown, taskCount);
            Array.Clear(tasks, 0, taskCount);
            ArrayPool<ChunkLeafTask>.Shared.Return(tasks);
            tasks = grown;
        }
        tasks[taskCount++] = new ChunkLeafTask(_chunks.Span[-link - 2]!, clipped, x, y, z);
    }
    private struct WorldQuery
    {
        internal int Channel;
        internal VoxelFilter Filter;
        internal bool Counting, Unknown, Found;
        internal long Count;
    }
    private static VoxelBox NodeBox(int x, int y, int z, int level)
    {
        var side = 1 << level; return new VoxelBox(x, y, z, x + side, y + side, z + side);
    }
    private void Visit(int link, int level, int x, int y, int z, VoxelBox box, ref WorldQuery state)
    {
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty) return;
        if (link > 0)
        {
            var half = 1 << (level - 1);
            for (var i = 0; i < 8 && (state.Counting || !state.Found); i++)
                Visit(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                    y + ((i >> 1) & 1) * half, z + (i & 1) * half, clipped, ref state);
            return;
        }
        if (link == 0) { state.Unknown = true; return; }
        if (link == -1)
        {
            if (state.Filter.Matches(0))
            {
                state.Found = true;
                state.Count += (long)(clipped.MaxX - clipped.MinX) * (clipped.MaxY - clipped.MinY) * (clipped.MaxZ - clipped.MinZ);
            }
            return;
        }
        var channel = _chunks.Span[-link - 2]!.GetChannel(state.Channel);
        var local = Translate(clipped, x, y, z);
        if (state.Counting) state.Count += channel.CountMatches(local, state.Filter);
        else state.Found = channel.Any(local, state.Filter);
    }
    private static VoxelBox Translate(VoxelBox box, int x, int y, int z) =>
        new(box.MinX - x, box.MinY - y, box.MinZ - z, box.MaxX - x, box.MaxY - y, box.MaxZ - z);

    /// <summary>Copies stored regions intersecting a box into caller storage; false indicates truncation.</summary>
    /// <remarks>Returned regions are not clipped and may be larger than the query. Uniform outer levels are never expanded into individual chunks.</remarks>
    public bool QueryRegions(VoxelBox box, Span<OctreeWorldRegion> destination, out int written)
    {
        using var scope = ReadLock();
        ValidateBox(box); written = 0;
        return Collect(_root, Levels, 0, 0, 0, box, destination, ref written);
    }
    private bool Collect(int link, int level, int x, int y, int z, VoxelBox box, Span<OctreeWorldRegion> destination, ref int written)
    {
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty) return true;
        if (link <= 0)
        {
            if (written == destination.Length) return false;
            destination[written++] = Region(link, x, y, z, level); return true;
        }
        var half = 1 << (level - 1);
        for (var i = 0; i < 8; i++)
            if (!Collect(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                y + ((i >> 1) & 1) * half, z + (i & 1) * half, clipped, destination, ref written)) return false;
        return true;
    }
    /// <summary>Extracts all channels of a dense cubic block, crossing chunk boundaries as necessary.</summary>
    /// <remarks>Levels is 0..9; destination is channel-major. Any unloaded cell or overlap is rejected before writes.</remarks>
    public void CopyBlockTo(int x, int y, int z, int levels, Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        using var scope = ReadLock();
        var box = DenseBox(x, y, z, levels, layout);
        var count = OctreeCodec.GetVoxelCount(levels);
        var totalCount = checked(count * ChannelCount);
        PrepareCopy(box, destination, 0, ChannelCount, totalCount);
        if (totalCount >= 32768 && (ChannelCount > 1 || _residentChunkCount > 1) &&
            VoxelWorkScheduler.ComputeTargetConcurrency(Math.Max(ChannelCount, _residentChunkCount), VoxelWorkProfile.ComputeHeavy) > 1)
        {
            CopyChannelsParallel(box, 0, ChannelCount, count, destination[..totalCount], layout);
            return;
        }
        for (var channel = 0; channel < ChannelCount; channel++)
            CopyChannel(box, channel, destination.Slice(channel * count, count), layout);
    }
    /// <summary>Extracts one selected channel in linear or Morton order, crossing chunk boundaries.</summary>
    public void CopyChannelBlockTo(int channel, int x, int y, int z, int levels, Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        using var scope = ReadLock();
        ValidateChannel(channel); var box = DenseBox(x, y, z, levels, layout);
        var count = OctreeCodec.GetVoxelCount(levels);
        PrepareCopy(box, destination, channel, 1, count);
        if (count >= 32768 && _residentChunkCount > 1 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(_residentChunkCount, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            CopyChannelsParallel(box, channel, 1, count, destination[..count], layout);
            return;
        }
        CopyChannel(box, channel, destination[..count], layout);
    }

    private unsafe void CopyChannelsParallel(VoxelBox box, int firstChannel, int channelCount, int channelVoxelCount,
        Span<uint> destination, DenseVoxelLayout layout)
    {
        var tasks = ArrayPool<ChunkLeafTask>.Shared.Rent(Math.Max(8, _residentChunkCount));
        int taskCount = 0;
        bool hasEmpty = false;
        try
        {
            CollectCopyTasks(_root, Levels, 0, 0, 0, box, ref tasks, ref taskCount, ref hasEmpty);
            if (hasEmpty || taskCount == 0)
            {
                // Parallelize zero-fill across channels when large, or clear directly.
                if (channelCount > 1)
                {
                    fixed (uint* dstPtr = destination)
                    {
#if NET10_0_OR_GREATER
                        var clearState = new ClearChannelState(dstPtr, channelVoxelCount);
                        VoxelWorkScheduler.Execute(channelCount, VoxelWorkProfile.BandwidthBound, &ClearChannelWorker, null, (nint)(&clearState));
#else
                        var p = dstPtr;
                        VoxelWorkScheduler.Execute(channelCount, VoxelWorkProfile.BandwidthBound, c =>
                            new Span<uint>(p + c * channelVoxelCount, channelVoxelCount).Clear());
#endif
                    }
                }
                else
                {
                    destination.Clear();
                }
            }
            if (taskCount == 0) return;

            int totalWork = taskCount * channelCount;
            var localTasks = tasks;
            fixed (uint* dstPtr = destination)
            {
#if NET10_0_OR_GREATER
                var copyState = new CopyParallelState(taskCount, firstChannel, channelVoxelCount, dstPtr, box, layout);
                VoxelWorkScheduler.Execute(totalWork, VoxelWorkProfile.ComputeHeavy, &CopyParallelWorker, localTasks, (nint)(&copyState));
#else
                var p = dstPtr;
                VoxelWorkScheduler.Execute(totalWork, VoxelWorkProfile.ComputeHeavy, workIdx =>
                {
                    int cOffset = workIdx / taskCount;
                    int tIdx = workIdx - cOffset * taskCount;
                    ref readonly var t = ref localTasks[tIdx];
                    var dstSlice = new Span<uint>(p + cOffset * channelVoxelCount, channelVoxelCount);
                    var state = new OctreeQueries.State(OctreeQueries.QueryKind.Copy,
                        Translate(t.Clipped, t.OriginX, t.OriginY, t.OriginZ), default)
                    {
                        Values = dstSlice,
                        CopyBounds = Translate(box, t.OriginX, t.OriginY, t.OriginZ),
                        OutputLayout = layout
                    };
                    OctreeQueries.Run(t.Chunk.GetChannel(firstChannel + cOffset), ref state);
                });
#endif
            }
        }
        finally
        {
            Array.Clear(tasks, 0, taskCount);
            ArrayPool<ChunkLeafTask>.Shared.Return(tasks);
        }
    }

#if NET10_0_OR_GREATER
    private readonly unsafe struct ClearChannelState
    {
        public readonly uint* DstPtr;
        public readonly int ChannelVoxelCount;
        public ClearChannelState(uint* dstPtr, int channelVoxelCount)
        {
            DstPtr = dstPtr; ChannelVoxelCount = channelVoxelCount;
        }
    }

    private static unsafe void ClearChannelWorker(object? _, nint statePtr, int c)
    {
        ref readonly var s = ref Unsafe.AsRef<ClearChannelState>((void*)statePtr);
        new Span<uint>(s.DstPtr + (long)c * s.ChannelVoxelCount, s.ChannelVoxelCount).Clear();
    }

    private readonly unsafe struct CopyParallelState
    {
        public readonly int TaskCount;
        public readonly int FirstChannel;
        public readonly int ChannelVoxelCount;
        public readonly uint* DstPtr;
        public readonly VoxelBox Box;
        public readonly DenseVoxelLayout Layout;

        public CopyParallelState(int taskCount, int firstChannel,
            int channelVoxelCount, uint* dstPtr, VoxelBox box, DenseVoxelLayout layout)
        {
            TaskCount = taskCount; FirstChannel = firstChannel;
            ChannelVoxelCount = channelVoxelCount; DstPtr = dstPtr; Box = box; Layout = layout;
        }
    }

    private static unsafe void CopyParallelWorker(object? tasksObj, nint statePtr, int workIdx)
    {
        var tasks = (ChunkLeafTask[])tasksObj!;
        ref readonly var s = ref Unsafe.AsRef<CopyParallelState>((void*)statePtr);
        int cOffset = workIdx / s.TaskCount;
        int tIdx = workIdx - cOffset * s.TaskCount;
        ref readonly var t = ref tasks[tIdx];
        var dstSlice = new Span<uint>(s.DstPtr + cOffset * s.ChannelVoxelCount, s.ChannelVoxelCount);
        var state = new OctreeQueries.State(OctreeQueries.QueryKind.Copy,
            Translate(t.Clipped, t.OriginX, t.OriginY, t.OriginZ), default)
        {
            Values = dstSlice,
            CopyBounds = Translate(s.Box, t.OriginX, t.OriginY, t.OriginZ),
            OutputLayout = s.Layout
        };
        OctreeQueries.Run(t.Chunk.GetChannel(s.FirstChannel + cOffset), ref state);
    }
#endif

    private void CollectCopyTasks(int link, int level, int x, int y, int z, VoxelBox box,
        ref ChunkLeafTask[] tasks, ref int taskCount, ref bool hasEmpty)
    {
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty) return;
        if (link == -1 || link == 0) { hasEmpty = true; return; }
        if (link < -1)
        {
            if (taskCount == tasks.Length)
            {
                var grown = ArrayPool<ChunkLeafTask>.Shared.Rent(tasks.Length * 2);
                Array.Copy(tasks, grown, taskCount);
                Array.Clear(tasks, 0, taskCount);
                ArrayPool<ChunkLeafTask>.Shared.Return(tasks);
                tasks = grown;
            }
            tasks[taskCount++] = new ChunkLeafTask(_chunks.Span[-link - 2]!, clipped, x, y, z);
            return;
        }
        var half = 1 << (level - 1);
        for (var i = 0; i < 8; i++)
            CollectCopyTasks(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                y + ((i >> 1) & 1) * half, z + (i & 1) * half, box, ref tasks, ref taskCount, ref hasEmpty);
    }
    /// <summary>Extracts an arbitrary box in one channel into packed linear X/Y/Z-major storage.</summary>
    public void CopyRegionTo(int channel, VoxelBox box, Span<uint> destination)
    {
        using var scope = ReadLock();
        ValidateChannel(channel); ValidateBox(box); var count = box.Count;
        PrepareCopy(box, destination, channel, 1, count);
        CopyChannel(box, channel, destination[..count], DenseVoxelLayout.Linear);
    }
    private VoxelBox DenseBox(int x, int y, int z, int levels, DenseVoxelLayout layout)
    {
        OctreeCodec.ValidateLevels(levels); DenseVoxel.Validate(layout); var side = 1 << levels;
        var box = new VoxelBox(x, y, z, checked(x + side), checked(y + side), checked(z + side));
        ValidateBox(box); return box;
    }
    private void PrepareCopy(VoxelBox box, Span<uint> destination, int channel, int channels, int count)
    {
        if (destination.Length < count) throw new ArgumentException("Destination is too short.", nameof(destination));
        var bytes = MemoryMarshal.AsBytes(destination[..count]);
        if (bytes.Overlaps(MemoryMarshal.AsBytes(_nodes.Span)) || bytes.Overlaps(MemoryMarshal.AsBytes(_slotNext.Span)))
            throw new ArgumentException("Destination overlaps world workspace.");
        CheckReadable(_root, Levels, 0, 0, 0, box, bytes, channel, channels);
    }
    private void CheckReadable(int link, int level, int x, int y, int z, VoxelBox box, ReadOnlySpan<byte> destination, int channel, int channels)
    {
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty || link == -1) return;
        if (link == 0) throw new InvalidOperationException("Cannot extract unloaded voxel data.");
        if (link < -1)
        {
            var chunk = _chunks.Span[-link - 2]!;
            for (var i = channel; i < channel + channels; i++)
                if (destination.Overlaps(chunk.GetChannelData(i).Span)) throw new ArgumentException("Destination overlaps a channel encoding.");
            return;
        }
        var half = 1 << (level - 1);
        for (var i = 0; i < 8; i++)
            CheckReadable(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                y + ((i >> 1) & 1) * half, z + (i & 1) * half, clipped, destination, channel, channels);
    }
    private void CopyChannel(VoxelBox box, int channel, Span<uint> destination, DenseVoxelLayout layout)
    {
        destination.Clear(); // Known empty outer regions require no traversal or retained chunk bytes.
        CopyLeaves(_root, Levels, 0, 0, 0, box, channel, destination, layout);
    }
    private void CopyLeaves(int link, int level, int x, int y, int z, VoxelBox box, int channel, Span<uint> destination, DenseVoxelLayout layout)
    {
        if (link >= -1 && link <= 0) return;
        var clipped = box.Intersect(NodeBox(x, y, z, level));
        if (clipped.IsEmpty) return;
        if (link < -1)
        {
            var state = new OctreeQueries.State(OctreeQueries.QueryKind.Copy, Translate(clipped, x, y, z), default)
            { Values = destination, CopyBounds = Translate(box, x, y, z), OutputLayout = layout };
            OctreeQueries.Run(_chunks.Span[-link - 2]!.GetChannel(channel), ref state);
            return;
        }
        var half = 1 << (level - 1);
        for (var i = 0; i < 8; i++)
            CopyLeaves(_nodes.Span[link - 1 + i], level - 1, x + (i >> 2) * half,
                y + ((i >> 1) & 1) * half, z + (i & 1) * half, box, channel, destination, layout);
    }
}
