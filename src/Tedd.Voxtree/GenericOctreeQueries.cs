using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

internal static class GenericOctreeQueries<T> where T : unmanaged
{
    internal enum QueryKind { Any, Count, Collect, Copy, Nearest }

    internal static void Validate(OctreeSpan<T> tree, VoxelBox box)
    {
        if (!tree.IsValid) throw new InvalidOperationException("The octree view is not initialized.");
        var side = tree.SideLength;
        if (box.MinX < 0 || box.MinY < 0 || box.MinZ < 0 ||
            box.MaxX > side || box.MaxY > side || box.MaxZ > side)
            throw new ArgumentOutOfRangeException(nameof(box), "Query bounds must lie within the volume.");
    }

    internal static VoxelBox RadiusBox(OctreeSpan<T> tree, int x, int y, int z, int radius)
    {
        if (!tree.IsValid) throw new InvalidOperationException("The octree view is not initialized.");
        if (!tree.Contains(x, y, z))
            throw new ArgumentOutOfRangeException(nameof(x), "The query center must lie within the volume.");
        if (radius < 0) throw new ArgumentOutOfRangeException(nameof(radius));
        var side = tree.SideLength;
        var r = Math.Min(radius, side);
        return new VoxelBox(Math.Max(0, x - r), Math.Max(0, y - r), Math.Max(0, z - r),
            Math.Min(side, x + r + 1), Math.Min(side, y + r + 1), Math.Min(side, z + r + 1));
    }

    internal static void Run(OctreeSpan<T> tree, ref State state)
    {
        if (state.OutputLayout is not (DenseVoxelLayout.Linear or DenseVoxelLayout.Morton or DenseVoxelLayout.Brick4x4x4))
            state.Strides = new LinearStrides(state.OutputLayout, state.CopyBounds.MaxX - state.CopyBounds.MinX);
        switch (Unsafe.SizeOf<T>())
        {
            case 1: RunCore<byte>(tree, ref state); return;
            case 2: RunCore<ushort>(tree, ref state); return;
            case 4: RunCore<uint>(tree, ref state); return;
            case 8: RunCore<ulong>(tree, ref state); return;
            case 16: RunCore<VoxelUInt128>(tree, ref state); return;
            default: VoxelType<T>.Validate(); return;
        }
    }

    private static void RunCore<TStorage>(OctreeSpan<T> tree, ref State state)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        if (state.Box.IsEmpty) return;
        var data = tree.Data;
        var kind = VoxelCodec<T>.GetStorageKindUnchecked(data);
        if (kind == StorageKind.Dense)
        {
            Dense<TStorage>(data, tree.SideLength, ref state);
            return;
        }
        if (kind == StorageKind.Uniform)
        {
            var cursor = GenericOctreeCodec<TStorage>.HeaderSize;
            if (!GenericOctreeCodec<TStorage>.TryReadValue(data, ref cursor, out var storage))
                throw new FormatException("Malformed uniform value.");
            var value = ToValue(storage);
            if (state.Kind == QueryKind.Copy && state.RingSide == 0 &&
                state.Box.MinX == state.CopyBounds.MinX && state.Box.MinY == state.CopyBounds.MinY &&
                state.Box.MinZ == state.CopyBounds.MinZ && state.Box.MaxX == state.CopyBounds.MaxX &&
                state.Box.MaxY == state.CopyBounds.MaxY && state.Box.MaxZ == state.CopyBounds.MaxZ)
            {
                state.Values[..state.Box.Count].Fill(value);
                return;
            }
            state.Accept(state.Box, value);
            return;
        }
        var body = data[..^1];
        var root = body.Length - data[^1];
        if (state.Kind == QueryKind.Count && tree.Levels >= 6 &&
            state.Box.MinX == 0 && state.Box.MinY == 0 && state.Box.MinZ == 0 &&
            state.Box.MaxX == tree.SideLength && state.Box.MaxY == tree.SideLength && state.Box.MaxZ == tree.SideLength &&
            VoxelWorkScheduler.ComputeTargetConcurrency(64, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            state.Count += CountWholeParallel64<TStorage>(body, root, tree.Levels, state.Filter);
            return;
        }
        if (state.Kind == QueryKind.Count || state.Kind == QueryKind.Any)
            VisitMatches<TStorage>(body, root, tree.Levels, 0, 0, 0, ref state);
        else
            Visit<TStorage>(body, root, tree.Levels, 0, 0, 0, ref state);
    }

    private readonly unsafe struct ParallelCount64State
    {
        public readonly byte* Body;
        public readonly int BodyLength;
        public readonly int SubLevel;
        public readonly int* NodeOffsets;
        public readonly VoxelFilter<T> Filter;
        public readonly int* Counts;
        public readonly int* Malformed;

        public ParallelCount64State(byte* body, int bodyLength, int subLevel, int* nodeOffsets,
            VoxelFilter<T> filter, int* counts, int* malformed)
        {
            Body = body; BodyLength = bodyLength; SubLevel = subLevel; NodeOffsets = nodeOffsets;
            Filter = filter; Counts = counts; Malformed = malformed;
        }
    }

    private static unsafe void CountSubOctantWorker<TStorage>(object? _, nint statePtr, int idx)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelCount64State>((void*)statePtr);
        try
        {
            var body = new ReadOnlySpan<byte>(s.Body, s.BodyLength);
            s.Counts[idx] = CountWhole<TStorage>(body, s.NodeOffsets[idx], s.SubLevel, s.Filter);
        }
        catch (FormatException)
        {
            Volatile.Write(ref *s.Malformed, 1);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe int CountWholeParallel64<TStorage>(ReadOnlySpan<byte> body, int rootOffset, int levels, VoxelFilter<T> filter)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        TStorage* rootValues = stackalloc TStorage[8];
        uint* rootDists = stackalloc uint[8];
        var rootMask = ReadNode(body, rootOffset, levels, new Span<TStorage>(rootValues, 8), new Span<uint>(rootDists, 8));
        int depth1Shift = (levels - 1) * 3;
        if (rootMask == byte.MaxValue)
            return filter.CountIn(MemoryMarshal.Cast<TStorage, T>(new ReadOnlySpan<TStorage>(rootValues, 8))) << depth1Shift;

        int depth2Shift = (levels - 2) * 3;
        int depth1Vol = 1 << depth1Shift;
        int depth2Vol = 1 << depth2Shift;
        int uniformTotal = 0;
        int* nodeOffsets = stackalloc int[64];
        int taskCount = 0;
        TStorage* childValues = stackalloc TStorage[8];
        uint* childDists = stackalloc uint[8];

        for (int c0 = 0; c0 < 8; c0++)
        {
            if ((rootMask & (1 << c0)) != 0)
            {
                if (filter.Matches(ToValue(rootValues[c0])))
                    uniformTotal += depth1Vol;
                continue;
            }
            uint dist0 = rootDists[c0];
            if (dist0 == 0 || dist0 > (uint)(rootOffset - GenericOctreeCodec<TStorage>.HeaderSize))
                throw new FormatException("Malformed child offset.");
            int c0Off = rootOffset - (int)dist0;
            var c0Mask = ReadNode(body, c0Off, levels - 1, new Span<TStorage>(childValues, 8), new Span<uint>(childDists, 8));
            if (c0Mask == byte.MaxValue)
            {
                uniformTotal += filter.CountIn(MemoryMarshal.Cast<TStorage, T>(new ReadOnlySpan<TStorage>(childValues, 8))) << depth2Shift;
                continue;
            }
            for (int c1 = 0; c1 < 8; c1++)
            {
                if ((c0Mask & (1 << c1)) != 0)
                {
                    if (filter.Matches(ToValue(childValues[c1])))
                        uniformTotal += depth2Vol;
                }
                else
                {
                    uint dist1 = childDists[c1];
                    if (dist1 == 0 || dist1 > (uint)(c0Off - GenericOctreeCodec<TStorage>.HeaderSize))
                        throw new FormatException("Malformed child offset.");
                    nodeOffsets[taskCount++] = c0Off - (int)dist1;
                }
            }
        }

        if (taskCount == 0)
            return uniformTotal;
        if (taskCount == 1)
            return uniformTotal + CountWhole<TStorage>(body, nodeOffsets[0], levels - 2, filter);

        int* counts = stackalloc int[64];
        int malformed = 0;
        fixed (byte* bodyPtr = body)
        {
            var state = new ParallelCount64State(bodyPtr, body.Length, levels - 2, nodeOffsets, filter, counts, &malformed);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, &CountSubOctantWorker<TStorage>, null, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, i => CountSubOctantWorker<TStorage>(null, stateAddr, i));
#endif
        }
        if (malformed != 0)
            throw new FormatException("Malformed child offset.");
        int total = uniformTotal;
        for (int i = 0; i < taskCount; i++)
            total += counts[i];
        return total;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static void VisitMatches<TStorage>(ReadOnlySpan<byte> data, int offset, int level,
        int x, int y, int z, ref State state)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        var size = 1 << level;
        if (state.Box.MinX <= x && state.Box.MinY <= y && state.Box.MinZ <= z &&
            state.Box.MaxX >= x + size && state.Box.MaxY >= y + size && state.Box.MaxZ >= z + size)
        {
            if (state.Kind == QueryKind.Count) state.Count += CountWhole<TStorage>(data, offset, level, state.Filter);
            else if (AnyWhole<TStorage>(data, offset, level, state.Filter)) { state.Count = 1; state.Done = true; }
            return;
        }
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out GenericOctreeCodec<TStorage>.Storage8Buffer valuesBuf);
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<TStorage> values = valuesBuf;
        Span<uint> distances = distancesBuf;
#else
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
#endif
        var mask = ReadNode(data, offset, level, values, distances);
        var half = 1 << (level - 1);
        var box = state.Box;
        for (var child = 0; child < 8 && !state.Done; child++)
        {
            var cx = x + (child >> 2) * half;
            var cy = y + ((child >> 1) & 1) * half;
            var cz = z + (child & 1) * half;
            if (cx >= box.MaxX || cy >= box.MaxY || cz >= box.MaxZ ||
                cx + half <= box.MinX || cy + half <= box.MinY || cz + half <= box.MinZ) continue;
            if ((mask & (1 << child)) != 0)
            {
                if (!state.Filter.Matches(ToValue(values[child]))) continue;
                if (state.Kind == QueryKind.Any) { state.Count = 1; state.Done = true; }
                else state.Count += (Math.Min(box.MaxX, cx + half) - Math.Max(box.MinX, cx)) *
                                    (Math.Min(box.MaxY, cy + half) - Math.Max(box.MinY, cy)) *
                                    (Math.Min(box.MaxZ, cz + half) - Math.Max(box.MinZ, cz));
            }
            else
            {
                var distance = distances[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - GenericOctreeCodec<TStorage>.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                VisitMatches<TStorage>(data, offset - (int)distance, level - 1, cx, cy, cz, ref state);
            }
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static int CountWhole<TStorage>(ReadOnlySpan<byte> data, int offset, int level, VoxelFilter<T> filter)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
#if NET10_0_OR_GREATER
        if (PackedVoxelSearch.TryReadNode(data, offset, level, GenericOctreeCodec<TStorage>.HeaderSize, out var packed))
            return filter.CountPacked(packed) << ((level - 1) * 3);
        Unsafe.SkipInit(out GenericOctreeCodec<TStorage>.Storage8Buffer valuesBuf);
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<TStorage> values = valuesBuf;
        Span<uint> distances = distancesBuf;
#else
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
#endif
        var mask = ReadNode(data, offset, level, values, distances);
        var volumeShift = (level - 1) * 3;
        if (mask == byte.MaxValue) return filter.CountIn(MemoryMarshal.Cast<TStorage, T>(values)) << volumeShift;
        var count = 0;
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (filter.Matches(ToValue(values[child]))) count += 1 << volumeShift;
            }
            else
            {
                var distance = distances[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - GenericOctreeCodec<TStorage>.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                count += CountWhole<TStorage>(data, offset - (int)distance, level - 1, filter);
            }
        }
        return count;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool AnyWhole<TStorage>(ReadOnlySpan<byte> data, int offset, int level, VoxelFilter<T> filter)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
#if NET10_0_OR_GREATER
        if (PackedVoxelSearch.TryReadNode(data, offset, level, GenericOctreeCodec<TStorage>.HeaderSize, out var packed))
            return filter.CountPacked(packed) != 0;
        Unsafe.SkipInit(out GenericOctreeCodec<TStorage>.Storage8Buffer valuesBuf);
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<TStorage> values = valuesBuf;
        Span<uint> distances = distancesBuf;
#else
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
#endif
        var mask = ReadNode(data, offset, level, values, distances);
        if (mask == byte.MaxValue) return filter.AnyIn(MemoryMarshal.Cast<TStorage, T>(values));
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (filter.Matches(ToValue(values[child]))) return true;
            }
            else
            {
                var distance = distances[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - GenericOctreeCodec<TStorage>.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                if (AnyWhole<TStorage>(data, offset - (int)distance, level - 1, filter)) return true;
            }
        }
        return false;
    }

    private static byte ReadNode<TStorage>(ReadOnlySpan<byte> data, int offset, int level,
        Span<TStorage> values, Span<uint> distances)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        if (level <= 0 || offset < GenericOctreeCodec<TStorage>.HeaderSize || offset >= data.Length)
            throw new FormatException("Malformed tree node.");
        var cursor = offset;
        var mask = data[cursor++];
        if (BitConverter.IsLittleEndian && (uint)(data.Length - cursor) >= sizeof(ulong))
        {
            var packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetReference(data), (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                for (var child = 0; child < 8; child++, packed >>= 8)
                {
                    byte b = (byte)packed;
                    if ((mask & (1 << child)) != 0) values[child] = GenericOctreeCodec<TStorage>.FromSingleByte(b);
                    else distances[child] = b;
                }
                return mask;
            }
        }
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (!GenericOctreeCodec<TStorage>.TryReadValue(data, ref cursor, out values[child]))
                    throw new FormatException("Malformed tree value.");
            }
            else if (!OctreeCodec.TryReadVarUInt(data, ref cursor, out distances[child]))
                throw new FormatException("Malformed tree offset.");
        }
        return mask;
    }

    private static void Visit<TStorage>(ReadOnlySpan<byte> data, int offset, int level,
        int x, int y, int z, ref State state)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        if (level <= 0 || offset < GenericOctreeCodec<TStorage>.HeaderSize || offset >= data.Length)
            throw new FormatException("Malformed tree node.");
        var size = 1 << level;
        if (state.Kind == QueryKind.Copy && state.OutputLayout == DenseVoxelLayout.Morton && state.RingSide == 0 &&
            state.Box.Contains(new VoxelBox(x, y, z, x + size, y + size, z + size)) &&
            (((x - state.CopyBounds.MinX) | (y - state.CopyBounds.MinY) | (z - state.CopyBounds.MinZ)) & (size - 1)) == 0)
        {
            var start = DenseVoxel.Index(x - state.CopyBounds.MinX, y - state.CopyBounds.MinY,
                z - state.CopyBounds.MinZ, state.CopyBounds.MaxX - state.CopyBounds.MinX, DenseVoxelLayout.Morton);
            var output = MemoryMarshal.Cast<T, TStorage>(state.Values.Slice(start, size * size * size));
            if (!GenericOctreeCodec<TStorage>.TryDecodeMortonNode(data, offset, level, output))
                throw new FormatException("Malformed tree node.");
            return;
        }
        var cursor = offset;
        var mask = data[cursor++];
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (!GenericOctreeCodec<TStorage>.TryReadValue(data, ref cursor, out values[child]))
                    throw new FormatException("Malformed tree value.");
            }
            else if (!OctreeCodec.TryReadVarUInt(data, ref cursor, out distances[child]))
                throw new FormatException("Malformed tree offset.");
        }

        var half = 1 << (level - 1);
        var preferred = state.Kind == QueryKind.Nearest
            ? ((state.X >= x + half ? 1 : 0) << 2) |
              ((state.Y >= y + half ? 1 : 0) << 1) | (state.Z >= z + half ? 1 : 0)
            : 0;
        for (var order = 0; order < 8 && !state.Done; order++)
        {
            var child = order ^ preferred;
            var cx = x + ((child >> 2) * half);
            var cy = y + (((child >> 1) & 1) * half);
            var cz = z + ((child & 1) * half);
            var clipped = state.Box.Intersect(new VoxelBox(cx, cy, cz, cx + half, cy + half, cz + half));
            if (clipped.IsEmpty ||
                (state.Kind == QueryKind.Nearest &&
                 clipped.DistanceSquared(state.X, state.Y, state.Z) > state.BestDistance))
                continue;
            if ((mask & (1 << child)) != 0)
                state.Accept(clipped, ToValue(values[child]));
            else
            {
                var distance = distances[child];
                if (level == 1 || distance == 0 ||
                    distance > (uint)(offset - GenericOctreeCodec<TStorage>.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                Visit<TStorage>(data, offset - (int)distance, level - 1, cx, cy, cz, ref state);
            }
        }
    }

    private static void Dense<TStorage>(ReadOnlySpan<byte> data, int side, ref State state)
        where TStorage : unmanaged, IEquatable<TStorage>
    {
        var box = state.Box;
        var valueSize = Unsafe.SizeOf<TStorage>();
        if (state.Kind == QueryKind.Copy && state.OutputLayout != DenseVoxelLayout.Linear && state.RingSide == 0 &&
            box.MinX == 0 && box.MinY == 0 && box.MinZ == 0 &&
            box.MaxX == side && box.MaxY == side && box.MaxZ == side &&
            state.CopyBounds.MinX == 0 && state.CopyBounds.MinY == 0 && state.CopyBounds.MinZ == 0 &&
            state.CopyBounds.MaxX == side && state.CopyBounds.MaxY == side && state.CopyBounds.MaxZ == side)
        {
            var levels = 0;
            for (var length = side; length > 1; length >>= 1) levels++;
            GenericOctreeCodec<TStorage>.ReadDense(data[GenericOctreeCodec<TStorage>.HeaderSize..],
                MemoryMarshal.Cast<T, TStorage>(state.Values[..box.Count]), levels, state.OutputLayout);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Count)
        {
            state.Count += CountDense(MemoryMarshal.Cast<byte, T>(data[GenericOctreeCodec<TStorage>.HeaderSize..]),
                side, box, state.Filter);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Nearest)
        {
            var values = MemoryMarshal.Cast<byte, T>(data[GenericOctreeCodec<TStorage>.HeaderSize..]);
            state.Found = DenseNearestSearch.TryFind(values, side, box, state.X, state.Y, state.Z,
                state.BestDistance, state.Filter, out state.Nearest);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Any)
        {
            var values = MemoryMarshal.Cast<byte, T>(data[GenericOctreeCodec<TStorage>.HeaderSize..]);
            // Resolve immediate hits before entering the longer scan.
            if (state.Filter.Matches(values[(box.MinX * side + box.MinY) * side + box.MinZ]) ||
                AnyDense(values, side, box, state.Filter))
            {
                state.Count = 1;
                state.Done = true;
            }
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Collect && valueSize <= sizeof(ulong) &&
            box.MinY == 0 && box.MinZ == 0 && box.MaxY == side && box.MaxZ == side &&
            state.Filter.TryGetExactValue(out var expected))
        {
            var start = box.MinX * side * side;
            var values = MemoryMarshal.Cast<byte, TStorage>(data[GenericOctreeCodec<TStorage>.HeaderSize..])
                .Slice(start, box.Count);
            var raw = Unsafe.As<T, TStorage>(ref expected);
            while (values.IndexOf(raw) is var match && match >= 0)
            {
                if (state.Count == state.Hits.Length)
                {
                    state.Truncated = true;
                    return;
                }
                var index = start + match;
                state.Hits[state.Count++] = new VoxelHit<T>(index / (side * side), index / side % side, index % side, expected);
                start = index + 1;
                values = values[(match + 1)..];
            }
            return;
        }
        for (var x = box.MinX; x < box.MaxX && !state.Done; x++)
        for (var y = box.MinY; y < box.MaxY && !state.Done; y++)
        {
            var start = GenericOctreeCodec<TStorage>.HeaderSize +
                        (((x * side + y) * side + box.MinZ) * valueSize);
            var rowBytes = data.Slice(start, (box.MaxZ - box.MinZ) * valueSize);
            if (BitConverter.IsLittleEndian)
            {
                var row = MemoryMarshal.Cast<TStorage, T>(MemoryMarshal.Cast<byte, TStorage>(rowBytes));
                if (state.Kind == QueryKind.Copy)
                {
                    state.CopyRow(x, y, box.MinZ, row);
                    continue;
                }
                if (state.Kind == QueryKind.Collect)
                {
                    // Most rows of a sparse result have no hits. The span search can skip
                    // those rows a vector at a time without constructing voxel boxes.
                    if (!state.Filter.AnyIn(row)) continue;
                    for (var i = 0; i < row.Length; i++)
                    {
                        var value = row[i];
                        if (!state.Filter.Matches(value)) continue;
                        if (state.Count == state.Hits.Length)
                        {
                            state.Truncated = true;
                            return;
                        }
                        state.Hits[state.Count++] = new VoxelHit<T>(x, y, box.MinZ + i, value);
                    }
                    continue;
                }
            }
            for (var z = box.MinZ; z < box.MaxZ && !state.Done; z++)
            {
                var valueOffset = (z - box.MinZ) * valueSize;
                if (!GenericOctreeCodec<TStorage>.TryReadFixedValue(rowBytes, valueOffset, out var storage))
                    throw new FormatException("Malformed dense value.");
                state.Accept(new VoxelBox(x, y, z, x + 1, y + 1, z + 1), ToValue(storage));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T ToValue<TStorage>(TStorage value) where TStorage : unmanaged =>
        Unsafe.As<TStorage, T>(ref value);

    // Coalesce complete rows/planes and dispatch the operation once per query.
    private static unsafe int CountDense(ReadOnlySpan<T> values, int side, VoxelBox box, VoxelFilter<T> filter)
    {
        var width = box.MaxZ - box.MinZ;
        var count = 0;
        if (width == side)
        {
            if (box.MinY == 0 && box.MaxY == side)
            {
                var slice = values.Slice(box.MinX * side * side, box.Count);
                if (slice.Length >= 65536 &&
                    VoxelWorkScheduler.ComputeTargetConcurrency(16, VoxelWorkProfile.BandwidthBound) > 1)
                {
                    int slices = Math.Min(32, Math.Max(2, slice.Length >> 14));
                    int* partial = stackalloc int[32];
                    fixed (T* ptr = slice)
                    {
                        var st = new ParallelDenseCountState(ptr, slice.Length, slices, filter, partial);
#if NET10_0_OR_GREATER
                        VoxelWorkScheduler.Execute(slices, VoxelWorkProfile.BandwidthBound, &CountDenseWorker, null, (nint)(&st));
#else
                        nint addr = (nint)(&st);
                        VoxelWorkScheduler.Execute(slices, VoxelWorkProfile.BandwidthBound, i => CountDenseWorker(null, addr, i));
#endif
                    }
                    int sum = 0;
                    for (int i = 0; i < slices; i++) sum += partial[i];
                    return sum;
                }
                return filter.CountIn(slice);
            }
            var length = (box.MaxY - box.MinY) * side;
            for (var x = box.MinX; x < box.MaxX; x++)
                count += filter.CountIn(values.Slice((x * side + box.MinY) * side, length));
        }
        else
        {
            for (var x = box.MinX; x < box.MaxX; x++)
            for (var y = box.MinY; y < box.MaxY; y++)
                count += filter.CountIn(values.Slice((x * side + y) * side + box.MinZ, width));
        }
        return count;
    }

    private readonly unsafe struct ParallelDenseCountState
    {
        public readonly T* Values;
        public readonly int Length;
        public readonly int Slices;
        public readonly VoxelFilter<T> Filter;
        public readonly int* Counts;

        public ParallelDenseCountState(T* values, int length, int slices, VoxelFilter<T> filter, int* counts)
        {
            Values = values; Length = length; Slices = slices; Filter = filter; Counts = counts;
        }
    }

    private static unsafe void CountDenseWorker(object? _, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelDenseCountState>((void*)statePtr);
        int start = (int)((long)idx * s.Length / s.Slices);
        int end = (int)((long)(idx + 1) * s.Length / s.Slices);
        s.Counts[idx] = s.Filter.CountIn(new ReadOnlySpan<T>(s.Values + start, end - start));
    }

    private static bool AnyDense(ReadOnlySpan<T> values, int side, VoxelBox box, VoxelFilter<T> filter)
    {
        var width = box.MaxZ - box.MinZ;
        if (width == side)
        {
            if (box.MinY == 0 && box.MaxY == side)
                return filter.AnyIn(values.Slice(box.MinX * side * side, box.Count));
            var length = (box.MaxY - box.MinY) * side;
            for (var x = box.MinX; x < box.MaxX; x++)
                if (filter.AnyIn(values.Slice((x * side + box.MinY) * side, length))) return true;
        }
        else
        {
            for (var x = box.MinX; x < box.MaxX; x++)
            for (var y = box.MinY; y < box.MaxY; y++)
                if (filter.AnyIn(values.Slice((x * side + y) * side + box.MinZ, width))) return true;
        }
        return false;
    }

    internal ref struct State
    {
        internal QueryKind Kind;
        internal VoxelBox Box;
        internal VoxelBox CopyBounds;
        internal VoxelFilter<T> Filter;
        internal Span<VoxelHit<T>> Hits;
        internal Span<T> Values;
        internal int RingSide;
        internal DenseVoxelLayout OutputLayout;
        internal LinearStrides Strides;
        internal int Count;
        internal bool Done;
        internal bool Truncated;
        internal int X, Y, Z;
        internal long BestDistance;
        internal VoxelHit<T> Nearest;
        internal bool Found;

        internal State(QueryKind kind, VoxelBox box, VoxelFilter<T> filter)
        {
            this = default;
            Kind = kind;
            Box = box;
            CopyBounds = box;
            Filter = filter;
        }

        internal void Accept(VoxelBox box, T value)
        {
            if (Kind == QueryKind.Copy)
            {
                if (OutputLayout == DenseVoxelLayout.Morton)
                {
                    var side = box.MaxX - box.MinX;
                    var mask = side - 1;
                    if ((side & mask) == 0 && side == box.MaxY - box.MinY && side == box.MaxZ - box.MinZ &&
                        (((box.MinX - CopyBounds.MinX) | (box.MinY - CopyBounds.MinY) |
                          (box.MinZ - CopyBounds.MinZ)) & mask) == 0)
                    {
                        Values.Slice(RowOffset(box.MinX, box.MinY, box.MinZ), box.Count).Fill(value);
                        return;
                    }
                }
                for (var x = box.MinX; x < box.MaxX; x++)
                for (var y = box.MinY; y < box.MaxY; y++)
                    FillRow(x, y, box.MinZ, box.MaxZ - box.MinZ, value);
                return;
            }
            if (!Filter.Matches(value)) return;
            if (Kind == QueryKind.Any)
            {
                Count = 1;
                Done = true;
            }
            else if (Kind == QueryKind.Count) Count += box.Count;
            else if (Kind == QueryKind.Nearest)
            {
                var x = VoxelBox.Clamp(X, box.MinX, box.MaxX - 1);
                var y = VoxelBox.Clamp(Y, box.MinY, box.MaxY - 1);
                var z = VoxelBox.Clamp(Z, box.MinZ, box.MaxZ - 1);
                var dx = X - x;
                var dy = Y - y;
                var dz = Z - z;
                var distance = (long)dx * dx + (long)dy * dy + (long)dz * dz;
                if (distance > BestDistance ||
                    (Found && distance == BestDistance &&
                     (x > Nearest.X || (x == Nearest.X &&
                      (y > Nearest.Y || (y == Nearest.Y && z >= Nearest.Z)))))) return;
                BestDistance = distance;
                Nearest = new VoxelHit<T>(x, y, z, value);
                Found = true;
                if (distance == 0) Done = true;
            }
            else
            {
                for (var x = box.MinX; x < box.MaxX; x++)
                for (var y = box.MinY; y < box.MaxY; y++)
                for (var z = box.MinZ; z < box.MaxZ; z++)
                {
                    if (Count == Hits.Length)
                    {
                        Truncated = true;
                        Done = true;
                        return;
                    }
                    Hits[Count++] = new VoxelHit<T>(x, y, z, value);
                }
            }
        }

        private int RowOffset(int x, int y, int z)
        {
            if (OutputLayout is DenseVoxelLayout.Morton or DenseVoxelLayout.Brick4x4x4)
                return DenseVoxel.Index(x - CopyBounds.MinX, y - CopyBounds.MinY, z - CopyBounds.MinZ,
                    CopyBounds.MaxX - CopyBounds.MinX, OutputLayout);
            if (OutputLayout != DenseVoxelLayout.Linear)
                return Strides.Index(x - CopyBounds.MinX, y - CopyBounds.MinY, z - CopyBounds.MinZ);
            if (RingSide != 0)
            {
                var mask = RingSide - 1;
                return (((x & mask) * RingSide + (y & mask)) * RingSide) + (z & mask);
            }
            return (((x - CopyBounds.MinX) * (CopyBounds.MaxY - CopyBounds.MinY) + y - CopyBounds.MinY) *
                    (CopyBounds.MaxZ - CopyBounds.MinZ)) + z - CopyBounds.MinZ;
        }

        private void FillRow(int x, int y, int z, int count, T value)
        {
            if (OutputLayout is DenseVoxelLayout.Morton or DenseVoxelLayout.Brick4x4x4)
            {
                for (var i = 0; i < count; i++) Values[RowOffset(x, y, z + i)] = value;
                return;
            }
            if (Strides.Z > 1)
            {
                var offset = RowOffset(x, y, z);
                for (var i = 0; i < count; i++, offset += Strides.Z) Values[offset] = value;
                return;
            }
            var first = RingSide == 0 ? count : Math.Min(count, RingSide - (z & (RingSide - 1)));
            Values.Slice(RowOffset(x, y, z), first).Fill(value);
            if (first != count) Values.Slice(RowOffset(x, y, z + first), count - first).Fill(value);
        }

        internal void CopyRow(int x, int y, int z, ReadOnlySpan<T> row)
        {
            if (OutputLayout is DenseVoxelLayout.Morton or DenseVoxelLayout.Brick4x4x4)
            {
                for (var i = 0; i < row.Length; i++) Values[RowOffset(x, y, z + i)] = row[i];
                return;
            }
            if (Strides.Z > 1)
            {
                var offset = RowOffset(x, y, z);
                for (var i = 0; i < row.Length; i++, offset += Strides.Z) Values[offset] = row[i];
                return;
            }
            var first = RingSide == 0 ? row.Length : Math.Min(row.Length, RingSide - (z & (RingSide - 1)));
            row[..first].CopyTo(Values.Slice(RowOffset(x, y, z), first));
            if (first != row.Length)
                row[first..].CopyTo(Values.Slice(RowOffset(x, y, z + first), row.Length - first));
        }
    }
}
