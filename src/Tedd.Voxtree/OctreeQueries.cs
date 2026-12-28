using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

internal static class OctreeQueries
{
    internal enum QueryKind { Any, Count, Collect, Copy, Nearest }

    internal static void Validate(OctreeSpan tree, VoxelBox box)
    {
        if (!tree.IsValid)
            throw new InvalidOperationException("The octree view is not initialized.");
        var side = tree.SideLength;
        if (box.MinX < 0 || box.MinY < 0 || box.MinZ < 0 ||
            box.MaxX > side || box.MaxY > side || box.MaxZ > side)
            throw new ArgumentOutOfRangeException(nameof(box), "Query bounds must lie within the volume.");
    }

    internal static VoxelBox RadiusBox(OctreeSpan tree, int x, int y, int z, int radius)
    {
        if (!tree.IsValid)
            throw new InvalidOperationException("The octree view is not initialized.");
        if (!tree.Contains(x, y, z))
            throw new ArgumentOutOfRangeException(nameof(x), "The query center must lie within the volume.");
        if (radius < 0)
            throw new ArgumentOutOfRangeException(nameof(radius));
        var side = tree.SideLength;
        var r = Math.Min(radius, side);
        return new VoxelBox(Math.Max(0, x - r), Math.Max(0, y - r), Math.Max(0, z - r),
            Math.Min(side, x + r + 1), Math.Min(side, y + r + 1), Math.Min(side, z + r + 1));
    }

    internal static void Run(OctreeSpan tree, ref State state)
    {
        if (state.OutputLayout is not (DenseVoxelLayout.Linear or DenseVoxelLayout.Morton))
            state.Strides = new LinearStrides(state.OutputLayout, state.CopyBounds.MaxX - state.CopyBounds.MinX);
        if (state.Box.IsEmpty)
            return;
        var data = tree.Data;
        var kind = OctreeCodec.GetStorageKindUnchecked(data);
        if (kind == StorageKind.Dense)
        {
            Dense(data, tree.SideLength, ref state);
            return;
        }
        if (kind == StorageKind.Uniform)
        {
            var cursor = OctreeCodec.HeaderSize;
            if (!OctreeCodec.TryReadVarUInt(data, ref cursor, out var value))
                throw new FormatException("Malformed uniform value.");
            if (state.Kind == QueryKind.Copy && state.RingSide == 0 &&
                state.Box.MinX == state.CopyBounds.MinX && state.Box.MinY == state.CopyBounds.MinY &&
                state.Box.MinZ == state.CopyBounds.MinZ && state.Box.MaxX == state.CopyBounds.MaxX &&
                state.Box.MaxY == state.CopyBounds.MaxY && state.Box.MaxZ == state.CopyBounds.MaxZ)
            {
                state.Values[..state.Box.Count].Fill(value); // A constant block has the same dense representation in either order.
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
            VoxelWorkScheduler.ComputeTargetConcurrency(8, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            state.Count += CountWholeParallel8(body, root, tree.Levels, state.Filter);
            return;
        }
        if (state.Kind == QueryKind.Count || state.Kind == QueryKind.Any)
            VisitMatches(body, root, tree.Levels, 0, 0, 0, ref state);
        else
            Visit(body, root, tree.Levels, 0, 0, 0, ref state);
    }

    private readonly unsafe struct ParallelCountState
    {
        public readonly byte* Body;
        public readonly int BodyLength;
        public readonly int RootOffset;
        public readonly int Levels;
        public readonly byte UniformMask;
        public readonly uint* Tokens;
        public readonly VoxelFilter Filter;
        public readonly int* Counts;
        public readonly int* Malformed;

        public ParallelCountState(byte* body, int bodyLength, int rootOffset, int levels,
            byte uniformMask, uint* tokens, VoxelFilter filter, int* counts, int* malformed)
        {
            Body = body; BodyLength = bodyLength; RootOffset = rootOffset; Levels = levels;
            UniformMask = uniformMask; Tokens = tokens; Filter = filter; Counts = counts; Malformed = malformed;
        }
    }

    private static unsafe void CountOctantWorker(object? _, nint statePtr, int child)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelCountState>((void*)statePtr);
        if ((s.UniformMask & (1 << child)) != 0)
        {
            s.Counts[child] = s.Filter.Matches(s.Tokens[child]) ? (1 << ((s.Levels - 1) * 3)) : 0;
            return;
        }
        uint distance = s.Tokens[child];
        if (distance == 0 || distance > (uint)(s.RootOffset - OctreeCodec.HeaderSize))
        {
            Volatile.Write(ref *s.Malformed, 1);
            return;
        }
        try
        {
            var body = new ReadOnlySpan<byte>(s.Body, s.BodyLength);
            s.Counts[child] = CountWhole(body, s.RootOffset - (int)distance, s.Levels - 1, s.Filter);
        }
        catch (FormatException)
        {
            Volatile.Write(ref *s.Malformed, 1);
        }
    }

    private static unsafe int CountWholeParallel8(ReadOnlySpan<byte> body, int rootOffset, int levels, VoxelFilter filter)
    {
        uint* tokens = stackalloc uint[8];
        var mask = ReadNode(body, rootOffset, levels, new Span<uint>(tokens, 8));
        if (mask == byte.MaxValue)
            return filter.CountIn(new ReadOnlySpan<uint>(tokens, 8)) << ((levels - 1) * 3);

        int* counts = stackalloc int[8];
        int malformed = 0;
        fixed (byte* bodyPtr = body)
        {
            var state = new ParallelCountState(bodyPtr, body.Length, rootOffset, levels, mask, tokens, filter, counts, &malformed);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(8, VoxelWorkProfile.ComputeHeavy, &CountOctantWorker, null, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            VoxelWorkScheduler.Execute(8, VoxelWorkProfile.ComputeHeavy, c => CountOctantWorker(null, stateAddr, c));
#endif
        }
        if (malformed != 0)
            throw new FormatException("Malformed child offset.");
        return counts[0] + counts[1] + counts[2] + counts[3] + counts[4] + counts[5] + counts[6] + counts[7];
    }

    // Covered subtrees need values and volumes, not per-child geometry. Keep the
    // boundary walk separate so other query kinds retain their original traversal.
    private static void VisitMatches(ReadOnlySpan<byte> data, int offset, int level,
        int x, int y, int z, ref State state)
    {
        var size = 1 << level;
        if (state.Box.MinX <= x && state.Box.MinY <= y && state.Box.MinZ <= z &&
            state.Box.MaxX >= x + size && state.Box.MaxY >= y + size && state.Box.MaxZ >= z + size)
        {
            if (state.Kind == QueryKind.Count) state.Count += CountWhole(data, offset, level, state.Filter);
            else if (AnyWhole(data, offset, level, state.Filter)) { state.Count = 1; state.Done = true; }
            return;
        }
        Span<uint> tokens = stackalloc uint[8];
        var mask = ReadNode(data, offset, level, tokens);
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
                if (!state.Filter.Matches(tokens[child])) continue;
                if (state.Kind == QueryKind.Any) { state.Count = 1; state.Done = true; }
                else state.Count += (Math.Min(box.MaxX, cx + half) - Math.Max(box.MinX, cx)) *
                                    (Math.Min(box.MaxY, cy + half) - Math.Max(box.MinY, cy)) *
                                    (Math.Min(box.MaxZ, cz + half) - Math.Max(box.MinZ, cz));
            }
            else
            {
                var distance = tokens[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - OctreeCodec.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                VisitMatches(data, offset - (int)distance, level - 1, cx, cy, cz, ref state);
            }
        }
    }

    private static int CountWhole(ReadOnlySpan<byte> data, int offset, int level, VoxelFilter filter)
    {
#if NET10_0_OR_GREATER
        if (PackedVoxelSearch.TryReadNode(data, offset, level, OctreeCodec.HeaderSize, out var packed))
            return filter.CountPacked(packed) << ((level - 1) * 3);
#endif
        Span<uint> tokens = stackalloc uint[8];
        var mask = ReadNode(data, offset, level, tokens);
        var volumeShift = (level - 1) * 3;
        if (mask == byte.MaxValue) return filter.CountIn(tokens) << volumeShift;
        var count = 0;
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (filter.Matches(tokens[child])) count += 1 << volumeShift;
            }
            else
            {
                var distance = tokens[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - OctreeCodec.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                count += CountWhole(data, offset - (int)distance, level - 1, filter);
            }
        }
        return count;
    }

    private static bool AnyWhole(ReadOnlySpan<byte> data, int offset, int level, VoxelFilter filter)
    {
#if NET10_0_OR_GREATER
        if (PackedVoxelSearch.TryReadNode(data, offset, level, OctreeCodec.HeaderSize, out var packed))
            return filter.CountPacked(packed) != 0;
#endif
        Span<uint> tokens = stackalloc uint[8];
        var mask = ReadNode(data, offset, level, tokens);
        if (mask == byte.MaxValue) return filter.AnyIn(tokens);
        for (var child = 0; child < 8; child++)
        {
            if ((mask & (1 << child)) != 0)
            {
                if (filter.Matches(tokens[child])) return true;
            }
            else
            {
                var distance = tokens[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - OctreeCodec.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                if (AnyWhole(data, offset - (int)distance, level - 1, filter)) return true;
            }
        }
        return false;
    }

    private static byte ReadNode(ReadOnlySpan<byte> data, int offset, int level, Span<uint> tokens)
    {
        if (level <= 0 || offset < OctreeCodec.HeaderSize || offset >= data.Length)
            throw new FormatException("Malformed tree node.");
        var cursor = offset;
        var mask = data[cursor++];
        if (data.Length - cursor >= sizeof(ulong))
        {
            var packed = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(cursor, sizeof(ulong)));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                for (var child = 0; child < 8; child++, packed >>= 8) tokens[child] = (byte)packed;
                return mask;
            }
        }
        for (var child = 0; child < 8; child++)
            if (!OctreeCodec.TryReadVarUInt(data, ref cursor, out tokens[child]))
                throw new FormatException("Malformed tree token.");
        return mask;
    }

    private static void Visit(ReadOnlySpan<byte> data, int offset, int level,
        int x, int y, int z, ref State state)
    {
        if (level <= 0 || offset < OctreeCodec.HeaderSize || offset >= data.Length)
            throw new FormatException("Malformed tree node.");
        var size = 1 << level;
        if (state.Kind == QueryKind.Copy && state.RingSide == 0 &&
            state.Box.MinX <= x && state.Box.MinY <= y && state.Box.MinZ <= z &&
            state.Box.MaxX >= x + size && state.Box.MaxY >= y + size && state.Box.MaxZ >= z + size)
        {
            if (state.OutputLayout == DenseVoxelLayout.Morton)
            {
                if ((((x - state.CopyBounds.MinX) | (y - state.CopyBounds.MinY) | (z - state.CopyBounds.MinZ)) & (size - 1)) == 0)
                {
                    var start = DenseVoxel.Index(x - state.CopyBounds.MinX, y - state.CopyBounds.MinY,
                        z - state.CopyBounds.MinZ, state.CopyBounds.MaxX - state.CopyBounds.MinX, DenseVoxelLayout.Morton);
                    if (!OctreeCodec.TryDecodeMortonNode(data, offset, level, state.Values.Slice(start, size * size * size)))
                        throw new FormatException("Malformed tree node.");
                    return;
                }
            }
            else
            {
                int dstSide = state.CopyBounds.MaxX - state.CopyBounds.MinX;
                if (dstSide == state.CopyBounds.MaxY - state.CopyBounds.MinY &&
                    dstSide == state.CopyBounds.MaxZ - state.CopyBounds.MinZ)
                {
                    int dstBase = state.RowOffset(x, y, z);
                    var strides = state.OutputLayout == DenseVoxelLayout.Linear
                        ? new LinearStrides(DenseVoxelLayout.Linear, dstSide)
                        : state.Strides;
                    if (!OctreeCodec.TryDecodeNode(data, offset, level, dstSide, dstBase, in strides, state.Values))
                        throw new FormatException("Malformed tree node.");
                    return;
                }
            }
        }
        Span<uint> tokens = stackalloc uint[8];
        var mask = ReadNode(data, offset, level, tokens);

        var half = 1 << (level - 1);
        // Visit the octant containing the center first to tighten nearest bounds early.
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
                (state.Kind == QueryKind.Nearest && clipped.DistanceSquared(state.X, state.Y, state.Z) > state.BestDistance))
                continue;
            if ((mask & (1 << child)) != 0)
                state.Accept(clipped, tokens[child]);
            else
            {
                var distance = tokens[child];
                if (level == 1 || distance == 0 || distance > (uint)(offset - OctreeCodec.HeaderSize))
                    throw new FormatException("Malformed child offset.");
                Visit(data, offset - (int)distance, level - 1, cx, cy, cz, ref state);
            }
        }
    }

    private static void Dense(ReadOnlySpan<byte> data, int side, ref State state)
    {
        var box = state.Box;
        if (state.Kind == QueryKind.Copy && state.OutputLayout != DenseVoxelLayout.Linear && state.RingSide == 0 &&
            box.MinX == 0 && box.MinY == 0 && box.MinZ == 0 &&
            box.MaxX == side && box.MaxY == side && box.MaxZ == side &&
            state.CopyBounds.MinX == 0 && state.CopyBounds.MinY == 0 && state.CopyBounds.MinZ == 0 &&
            state.CopyBounds.MaxX == side && state.CopyBounds.MaxY == side && state.CopyBounds.MaxZ == side)
        {
            var levels = 0;
            for (var length = side; length > 1; length >>= 1) levels++;
            OctreeCodec.ReadDense(data[OctreeCodec.HeaderSize..], state.Values[..box.Count], levels, state.OutputLayout);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Count)
        {
            state.Count += CountDense(MemoryMarshal.Cast<byte, uint>(data[OctreeCodec.HeaderSize..]),
                side, box, state.Filter);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Nearest)
        {
            var values = MemoryMarshal.Cast<byte, uint>(data[OctreeCodec.HeaderSize..]);
            state.Found = DenseNearestSearch.TryFind(values, side, box, state.X, state.Y, state.Z,
                state.BestDistance, state.Filter.AsGeneric(), out var hit);
            state.Nearest = new VoxelHit(hit.X, hit.Y, hit.Z, hit.Value);
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Any)
        {
            var values = MemoryMarshal.Cast<byte, uint>(data[OctreeCodec.HeaderSize..]);
            // Resolve immediate hits before entering the longer scan.
            if (state.Filter.Matches(values[(box.MinX * side + box.MinY) * side + box.MinZ]) ||
                AnyDense(values, side, box, state.Filter))
            {
                state.Count = 1;
                state.Done = true;
            }
            return;
        }
        if (BitConverter.IsLittleEndian && state.Kind == QueryKind.Collect &&
            box.MinY == 0 && box.MinZ == 0 && box.MaxY == side && box.MaxZ == side &&
            state.Filter.TryGetExactValue(out var expected))
        {
            var start = box.MinX * side * side;
            var values = MemoryMarshal.Cast<byte, uint>(data[OctreeCodec.HeaderSize..]).Slice(start, box.Count);
            while (values.IndexOf(expected) is var match && match >= 0)
            {
                if (state.Count == state.Hits.Length)
                {
                    state.Truncated = true;
                    return;
                }
                var index = start + match;
                state.Hits[state.Count++] = new VoxelHit(index / (side * side), index / side % side, index % side, expected);
                start = index + 1;
                values = values[(match + 1)..];
            }
            return;
        }
        for (var x = box.MinX; x < box.MaxX && !state.Done; x++)
        for (var y = box.MinY; y < box.MaxY && !state.Done; y++)
        {
            var start = OctreeCodec.HeaderSize + (((x * side + y) * side + box.MinZ) * sizeof(uint));
            var rowBytes = data.Slice(start, (box.MaxZ - box.MinZ) * sizeof(uint));
            if (BitConverter.IsLittleEndian)
            {
                var row = MemoryMarshal.Cast<byte, uint>(rowBytes);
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
                        state.Hits[state.Count++] = new VoxelHit(x, y, box.MinZ + i, value);
                    }
                    continue;
                }
            }
            for (var z = box.MinZ; z < box.MaxZ && !state.Done; z++)
            {
                var value = BinaryPrimitives.ReadUInt32LittleEndian(rowBytes.Slice((z - box.MinZ) * sizeof(uint), sizeof(uint)));
                state.Accept(new VoxelBox(x, y, z, x + 1, y + 1, z + 1), value);
            }
        }
    }

    // Coalesce complete rows/planes and dispatch the operation once per query.
    private static int CountDense(ReadOnlySpan<uint> values, int side, VoxelBox box, VoxelFilter filter)
    {
        var width = box.MaxZ - box.MinZ;
        var count = 0;
        if (width == side)
        {
            if (box.MinY == 0 && box.MaxY == side)
                return filter.CountIn(values.Slice(box.MinX * side * side, box.Count));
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

    private static bool AnyDense(ReadOnlySpan<uint> values, int side, VoxelBox box, VoxelFilter filter)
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
        internal VoxelFilter Filter;
        internal Span<VoxelHit> Hits;
        internal Span<uint> Values;
        internal int RingSide;
        internal DenseVoxelLayout OutputLayout;
        internal LinearStrides Strides;
        internal int Count;
        internal bool Done;
        internal bool Truncated;
        internal int X, Y, Z;
        internal long BestDistance;
        internal VoxelHit Nearest;
        internal bool Found;

        internal State(QueryKind kind, VoxelBox box, VoxelFilter filter)
        {
            this = default;
            Kind = kind; Box = box; CopyBounds = box; Filter = filter;
        }

        internal void Accept(VoxelBox box, uint value)
        {
            if (Kind == QueryKind.Copy)
            {
                if (OutputLayout == DenseVoxelLayout.Morton)
                {
                    var side = box.MaxX - box.MinX;
                    var mask = side - 1;
                    if ((side & mask) == 0 && side == box.MaxY - box.MinY && side == box.MaxZ - box.MinZ &&
                        (((box.MinX - CopyBounds.MinX) | (box.MinY - CopyBounds.MinY) | (box.MinZ - CopyBounds.MinZ)) & mask) == 0)
                    {
                        // An aligned octant is one contiguous Morton interval, including within a larger output block.
                        Values.Slice(RowOffset(box.MinX, box.MinY, box.MinZ), box.Count).Fill(value);
                        return;
                    }
                }
                for (var x = box.MinX; x < box.MaxX; x++)
                for (var y = box.MinY; y < box.MaxY; y++)
                    FillRow(x, y, box.MinZ, box.MaxZ - box.MinZ, value);
                return;
            }
            if (!Filter.Matches(value))
                return;
            if (Kind == QueryKind.Any)
            {
                Count = 1; Done = true;
            }
            else if (Kind == QueryKind.Count)
                Count += box.Count;
            else if (Kind == QueryKind.Nearest)
            {
                var x = VoxelBox.Clamp(X, box.MinX, box.MaxX - 1);
                var y = VoxelBox.Clamp(Y, box.MinY, box.MaxY - 1);
                var z = VoxelBox.Clamp(Z, box.MinZ, box.MaxZ - 1);
                var dx = X - x; var dy = Y - y; var dz = Z - z;
                var distance = (long)dx * dx + (long)dy * dy + (long)dz * dz;
                if (distance > BestDistance ||
                    (Found && distance == BestDistance &&
                     (x > Nearest.X || (x == Nearest.X && (y > Nearest.Y || (y == Nearest.Y && z >= Nearest.Z))))))
                    return;
                BestDistance = distance; Nearest = new VoxelHit(x, y, z, value); Found = true;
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
                        Truncated = true; Done = true; return;
                    }
                    Hits[Count++] = new VoxelHit(x, y, z, value);
                }
            }
        }

        internal int RowOffset(int x, int y, int z)
        {
            if (OutputLayout == DenseVoxelLayout.Morton)
                return DenseVoxel.Index(x - CopyBounds.MinX, y - CopyBounds.MinY, z - CopyBounds.MinZ,
                    CopyBounds.MaxX - CopyBounds.MinX, DenseVoxelLayout.Morton);
            if (OutputLayout != DenseVoxelLayout.Linear)
                return Strides.Index(x - CopyBounds.MinX, y - CopyBounds.MinY, z - CopyBounds.MinZ);
            if (RingSide != 0)
            {
                var mask = RingSide - 1;
                return (((x & mask) * RingSide + (y & mask)) * RingSide) + (z & mask);
            }
            return (((x - CopyBounds.MinX) * (CopyBounds.MaxY - CopyBounds.MinY) +
                y - CopyBounds.MinY) * (CopyBounds.MaxZ - CopyBounds.MinZ)) + z - CopyBounds.MinZ;
        }

        private void FillRow(int x, int y, int z, int count, uint value)
        {
            if (OutputLayout == DenseVoxelLayout.Morton)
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
            if (first != count)
                Values.Slice(RowOffset(x, y, z + first), count - first).Fill(value);
        }

        internal void CopyRow(int x, int y, int z, ReadOnlySpan<uint> row)
        {
            if (OutputLayout == DenseVoxelLayout.Morton)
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
