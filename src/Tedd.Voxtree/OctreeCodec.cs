using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

internal static class OctreeCodec
{
    internal const byte Magic = 0x4f; // 'O'
    internal const int HeaderSize = 2;
    internal const int MaximumNodeSize = 1 + (8 * 5);
    internal const int MinimumNodeSize = 1 + 8;

    private const int VersionShift = 6;
    private const byte VersionMask = 0xc0;
    private const int LevelShift = 2;
    private const byte LevelMask = 0x3c;
    private const byte StorageKindMask = 0x03;

    // 512-entry 3-bit-spread table (2 KiB, L1-resident): maps coordinate c in 0..511 to interleaved Z-order bits.
    internal static readonly uint[] Spread3 = CreateSpread3Table();

    private static uint[] CreateSpread3Table()
    {
        var table = new uint[512];
        for (uint i = 0; i < 512; i++)
        {
            uint x = i;
            x = (x | (x << 16)) & 0x030000FFu;
            x = (x | (x << 8)) & 0x0300F00Fu;
            x = (x | (x << 4)) & 0x030C30C3u;
            x = (x | (x << 2)) & 0x09249249u;
            table[i] = x;
        }
        return table;
    }

    internal static void ValidateLevels(int levels)
    {
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(
                nameof(levels),
                levels,
                $"Levels must be in the inclusive range 0 through {Octree.MaxLevels}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetVoxelCount(int levels) => 1 << (levels * 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StorageKind GetStorageKindUnchecked(ReadOnlySpan<byte> data) =>
        (StorageKind)(data[1] & StorageKindMask);

    internal static int GetUniformSize(uint value, int levels)
    {
        ValidateLevels(levels);
        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true);
        writer.WriteVarUInt(value);
        return levels == 0 ? Math.Min(writer.Position, GetDenseSize(1)) : writer.Position;
    }

    internal static byte[] BuildUniformOwned(uint value, int levels)
    {
        var encoded = new byte[GetUniformSize(value, levels)];
        if (!TryBuildUniform(value, levels, encoded, out _))
            throw new InvalidOperationException("The octree encoder produced an inconsistent uniform result.");
        return encoded;
    }

    internal static bool TryBuildUniform(uint value, int levels, Span<byte> destination, out int bytesWritten)
    {
        var required = GetUniformSize(value, levels);
        bytesWritten = 0;
        if (destination.Length < required) return false;

        // At depth zero, a fixed-width cell can be smaller than its varint.
        // Preserve the dense builder's canonical choice, including equal sizes.
        if (levels == 0 && required == GetDenseSize(1))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination[HeaderSize..], value);
            WriteHeader(destination, levels, StorageKind.Dense);
        }
        else
        {
            var writer = new OctreeWriter(destination[..required], measureOnly: false);
            writer.WriteVarUInt(value);
            WriteHeader(destination, levels, StorageKind.Uniform);
        }
        bytesWritten = required;
        return true;
    }

    internal static int GetRequiredSize(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        CreateBuildPlan(source, levels, layout).EncodedLength;

    internal static byte[] BuildOwned(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);

        if (levels == 0)
            return BuildUniformOwned(source[0], 0);

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels == 1)
                return BuildOwned(source, levels, DenseVoxelLayout.Linear);
            var linear = ArrayPool<uint>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return BuildOwned(linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(linear);
            }
        }

        var denseLength = GetDenseSize(source.Length);
        if (ProvesDense32(source))
        {
#if NET10_0_OR_GREATER
            var denseEncoded = GC.AllocateUninitializedArray<byte>(denseLength);
#else
            var denseEncoded = new byte[denseLength];
#endif
            WriteDense(source, denseEncoded.AsSpan(HeaderSize), levels, layout);
            WriteHeader(denseEncoded, levels, StorageKind.Dense);
            return denseEncoded;
        }

        if (levels >= 6 && VoxelWorkScheduler.ComputeTargetConcurrency(64, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            var parallel = TryBuildOwnedParallel64(source, levels, layout, denseLength);
            if (parallel is not null)
                return parallel;
        }

        return BuildOwnedSinglePass(source, levels, layout, denseLength);
    }

    private static byte[] BuildOwnedSinglePass(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout, int denseLength)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(denseLength);
        try
        {
            if (!TryBuildCore(source, levels, scratch.AsSpan(0, denseLength), out var written, layout, skipProvesDense: true))
                throw new InvalidOperationException("The octree encoder produced an inconsistent result.");
#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(written);
#else
            var encoded = new byte[written];
#endif
            scratch.AsSpan(0, written).CopyTo(encoded);
            return encoded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ParallelSubOctantResult
    {
        [FieldOffset(0)] public bool Completed;
        [FieldOffset(1)] public bool IsUniform;
        [FieldOffset(4)] public uint UniformValue;
        [FieldOffset(8)] public int Length;
        [FieldOffset(12)] public int RootOffset;
    }

    private readonly unsafe struct ParallelBuild64State
    {
        public readonly uint* Source;
        public readonly int SourceLength;
        public readonly int Levels;
        public readonly DenseVoxelLayout Layout;
        public readonly byte* Slab;
        public readonly int SlotCap;
        public readonly int ExactSubCap;
        public readonly ParallelSubOctantResult* Results;

        public ParallelBuild64State(uint* source, int sourceLength, int levels, DenseVoxelLayout layout,
            byte* slab, int slotCap, int exactSubCap, ParallelSubOctantResult* results)
        {
            Source = source; SourceLength = sourceLength; Levels = levels; Layout = layout;
            Slab = slab; SlotCap = slotCap; ExactSubCap = exactSubCap; Results = results;
        }
    }

    private static unsafe void BuildSubOctantWorker(object? overflowObj, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelBuild64State>((void*)statePtr);
        int c0 = idx >> 3;
        int c1 = idx & 7;
        int subLevels = s.Levels - 2;
        Span<byte> slot = new Span<byte>(s.Slab + (long)idx * s.SlotCap, s.SlotCap);
        var writer = new OctreeWriter(slot, startPosition: 0, limit: s.SlotCap);
        bool ok;
        SubtreeResult sub;
        int mortonStart = 0;
        int subCount = 0;
        int side = 0;
        LinearStrides strides = default;
        int childBase = 0;

        if (s.Layout == DenseVoxelLayout.Morton)
        {
            subCount = s.SourceLength >> 6;
            mortonStart = ((MortonChild(c0) << 3) | MortonChild(c1)) * subCount;
            ok = BuildMortonSubtree(new ReadOnlySpan<uint>(s.Source + mortonStart, subCount), subLevels, -1, ref writer, out sub);
        }
        else
        {
            side = 1 << s.Levels;
            strides = new LinearStrides(s.Layout, side);
            childBase = strides.ChildOffset(c0, side >> 1) + strides.ChildOffset(c1, side >> 2);
            ok = BuildLinearSubtree(new ReadOnlySpan<uint>(s.Source, s.SourceLength), subLevels,
                childBase, side, side * side, in strides, ref writer, out sub);
        }

        if (!ok && s.ExactSubCap > s.SlotCap)
        {
            var overflow = (byte[]?[])overflowObj!;
            var extra = ArrayPool<byte>.Shared.Rent(s.ExactSubCap);
            var extraWriter = new OctreeWriter(extra.AsSpan(0, s.ExactSubCap), startPosition: 0, limit: s.ExactSubCap);
            ok = s.Layout == DenseVoxelLayout.Morton
                ? BuildMortonSubtree(new ReadOnlySpan<uint>(s.Source + mortonStart, subCount), subLevels, -1, ref extraWriter, out sub)
                : BuildLinearSubtree(new ReadOnlySpan<uint>(s.Source, s.SourceLength), subLevels,
                    childBase, side, side * side, in strides, ref extraWriter, out sub);

            if (!ok || sub.IsUniform)
            {
                ArrayPool<byte>.Shared.Return(extra);
                s.Results[idx] = new ParallelSubOctantResult
                {
                    Completed = ok,
                    IsUniform = sub.IsUniform,
                    UniformValue = sub.Value,
                    Length = 0,
                    RootOffset = 0
                };
                return;
            }

            overflow[idx] = extra;
            s.Results[idx] = new ParallelSubOctantResult
            {
                Completed = true,
                IsUniform = false,
                UniformValue = 0,
                Length = extraWriter.Position,
                RootOffset = sub.NodeOffset
            };
            return;
        }

        s.Results[idx] = new ParallelSubOctantResult
        {
            Completed = ok,
            IsUniform = ok && sub.IsUniform,
            UniformValue = ok && sub.IsUniform ? sub.Value : 0u,
            Length = ok && !sub.IsUniform ? writer.Position : 0,
            RootOffset = ok && !sub.IsUniform ? sub.NodeOffset : 0
        };
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe byte[]? TryBuildOwnedParallel64(ReadOnlySpan<uint> source, int levels,
        DenseVoxelLayout layout, int denseLength)
    {
        // 64 depth-2 sub-octants: at levels=7 each 32^3 sub-volume (128 KiB) fits inside L2 cache
        // and engages all physical/logical cores across dual-CCD topologies with a single pooled slab.
        int subVoxels = 1 << ((levels - 2) * 3);
        int exactSubCap = levels <= 7
            ? Math.Min(denseLength, checked((int)(((long)(subVoxels - 1) / 7L) * MaximumNodeSize + 64L)))
            : (denseLength >> 6) + 4096;
        int slotCap = levels <= 6
            ? ((exactSubCap + 127) & ~127)
            : Math.Min(exactSubCap, 16384);
        var profile = layout == DenseVoxelLayout.Morton && levels <= 7
            ? VoxelWorkProfile.CoherenceSensitive
            : VoxelWorkProfile.ComputeHeavy;

        var slab = ArrayPool<byte>.Shared.Rent(64 * slotCap);
        var overflow = ArrayPool<byte[]?>.Shared.Rent(64);
        Array.Clear(overflow, 0, 64);
        ParallelSubOctantResult* results = stackalloc ParallelSubOctantResult[64];
        try
        {
            fixed (uint* srcPtr = source)
            fixed (byte* slabPtr = slab)
            {
                var state = new ParallelBuild64State(srcPtr, source.Length, levels, layout,
                    slabPtr, slotCap, exactSubCap, results);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(64, profile, &BuildSubOctantWorker, overflow, (nint)(&state));
#else
                nint stateAddr = (nint)(&state);
                VoxelWorkScheduler.Execute(64, profile, i => BuildSubOctantWorker(overflow, stateAddr, i));
#endif
            }

            long payloadEnd = HeaderSize;
            Span<SubtreeResult> depth1Children = stackalloc SubtreeResult[8];
            Span<byte> depth1Headers = stackalloc byte[8 * MaximumNodeSize];
            Span<int> depth1HeaderLens = stackalloc int[8];
            Span<SubtreeResult> depth2Children = stackalloc SubtreeResult[8];
            bool allRootUniform = true;
            uint rootFirstValue = 0;

            for (int c0 = 0; c0 < 8; c0++)
            {
                int baseIdx = c0 << 3;
                bool c0Uniform = true;
                uint c0First = results[baseIdx].UniformValue;
                long c0Start = payloadEnd;

                for (int c1 = 0; c1 < 8; c1++)
                {
                    ref readonly var r = ref results[baseIdx + c1];
                    if (!r.Completed)
                    {
                        if (levels >= 8) return null;
                        return BuildDenseOwned(source, levels, layout, denseLength);
                    }
                    if (r.IsUniform)
                    {
                        depth2Children[c1] = SubtreeResult.Uniform(r.UniformValue);
                        if (r.UniformValue != c0First) c0Uniform = false;
                    }
                    else
                    {
                        c0Uniform = false;
                        depth2Children[c1] = SubtreeResult.Node((int)payloadEnd + r.RootOffset);
                        payloadEnd += r.Length;
                    }
                }

                if (c0Uniform)
                {
                    payloadEnd = c0Start;
                    depth1HeaderLens[c0] = 0;
                    depth1Children[c0] = SubtreeResult.Uniform(c0First);
                    if (c0 == 0) rootFirstValue = c0First;
                    else if (c0First != rootFirstValue) allRootUniform = false;
                }
                else
                {
                    allRootUniform = false;
                    if (payloadEnd + MinimumNodeSize + 1 >= denseLength)
                        return BuildDenseOwned(source, levels, layout, denseLength);

                    int c0NodeOffset = (int)payloadEnd;
                    var hdrSlice = depth1Headers.Slice(c0 * MaximumNodeSize, MaximumNodeSize);
                    var hdrWriter = new OctreeWriter(hdrSlice, startPosition: 0, limit: MaximumNodeSize);
                    byte mask = 0;
                    for (int c1 = 0; c1 < 8; c1++)
                        if (depth2Children[c1].IsUniform) mask |= (byte)(1 << c1);
                    hdrWriter.WriteByte(mask);
                    for (int c1 = 0; c1 < 8; c1++)
                    {
                        uint token = depth2Children[c1].IsUniform
                            ? depth2Children[c1].Value
                            : (uint)(c0NodeOffset - depth2Children[c1].NodeOffset);
                        hdrWriter.WriteVarUInt(token);
                    }
                    int hdrLen = hdrWriter.Position;
                    depth1HeaderLens[c0] = hdrLen;
                    depth1Children[c0] = SubtreeResult.Node(c0NodeOffset);
                    payloadEnd += hdrLen;
                }
            }

            if (allRootUniform)
                return BuildUniformOwned(rootFirstValue, levels);

            if (payloadEnd + MinimumNodeSize + 1 >= denseLength)
                return BuildDenseOwned(source, levels, layout, denseLength);

            Span<byte> rootScratch = stackalloc byte[MaximumNodeSize];
            var rootWriter = new OctreeWriter(rootScratch, startPosition: 0, limit: MaximumNodeSize);
            int rootNodeOffset = (int)payloadEnd;
            byte rootMask = 0;
            for (int c0 = 0; c0 < 8; c0++)
                if (depth1Children[c0].IsUniform) rootMask |= (byte)(1 << c0);
            rootWriter.WriteByte(rootMask);
            for (int c0 = 0; c0 < 8; c0++)
            {
                uint token = depth1Children[c0].IsUniform
                    ? depth1Children[c0].Value
                    : (uint)(rootNodeOffset - depth1Children[c0].NodeOffset);
                rootWriter.WriteVarUInt(token);
            }
            int rootLen = rootWriter.Position;
            int totalLength = rootNodeOffset + rootLen + 1;
            if (totalLength >= denseLength)
                return BuildDenseOwned(source, levels, layout, denseLength);

#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(totalLength);
#else
            var encoded = new byte[totalLength];
#endif
            WriteHeader(encoded, levels, StorageKind.Tree);
            int dstPos = HeaderSize;
            for (int c0 = 0; c0 < 8; c0++)
            {
                int hdrLen = depth1HeaderLens[c0];
                if (hdrLen == 0) continue;
                int baseIdx = c0 << 3;
                for (int c1 = 0; c1 < 8; c1++)
                {
                    int idx = baseIdx + c1;
                    int len = results[idx].Length;
                    if (len > 0)
                    {
                        if (overflow[idx] is { } extra)
                            extra.AsSpan(0, len).CopyTo(encoded.AsSpan(dstPos, len));
                        else
                            slab.AsSpan(idx * slotCap, len).CopyTo(encoded.AsSpan(dstPos, len));
                        dstPos += len;
                    }
                }
                depth1Headers.Slice(c0 * MaximumNodeSize, hdrLen).CopyTo(encoded.AsSpan(dstPos, hdrLen));
                dstPos += hdrLen;
            }
            rootScratch[..rootLen].CopyTo(encoded.AsSpan(dstPos, rootLen));
            encoded[totalLength - 1] = (byte)rootLen;
            return encoded;
        }
        finally
        {
            for (int i = 0; i < 64; i++)
            {
                if (overflow[i] is { } b)
                {
                    ArrayPool<byte>.Shared.Return(b);
                    overflow[i] = null;
                }
            }
            ArrayPool<byte[]?>.Shared.Return(overflow);
            ArrayPool<byte>.Shared.Return(slab);
        }
    }

    private static byte[] BuildDenseOwned(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout, int denseLength)
    {
#if NET10_0_OR_GREATER
        var encoded = GC.AllocateUninitializedArray<byte>(denseLength);
#else
        var encoded = new byte[denseLength];
#endif
        WriteDense(source, encoded.AsSpan(HeaderSize), levels, layout);
        WriteHeader(encoded, levels, StorageKind.Dense);
        return encoded;
    }

    private static BuildPlan CreateBuildPlan(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);
        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return CreateBuildPlan(source, levels, DenseVoxelLayout.Linear);
            var linear = ArrayPool<uint>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return CreateBuildPlan(linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(linear);
            }
        }
        var denseLength = GetDenseSize(source.Length);
        if (ProvesDense32(source))
            return BuildPlan.Dense(denseLength);

        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true, denseLength);
        if (!BuildRoot(source, levels, layout, ref writer, out var root))
        {
            return BuildPlan.Dense(denseLength);
        }

        if (root.IsUniform)
        {
            if (!writer.WriteVarUInt(root.Value))
                return BuildPlan.Dense(denseLength);

            return writer.Position < denseLength
                ? BuildPlan.Uniform(writer.Position, root.Value)
                : BuildPlan.Dense(denseLength);
        }

        var rootLength = writer.Position - root.NodeOffset;
        if ((uint)(rootLength - MinimumNodeSize) > MaximumNodeSize - MinimumNodeSize)
            throw new InvalidOperationException("The octree encoder produced an invalid root node.");
        if (!writer.WriteByte((byte)rootLength))
            return BuildPlan.Dense(denseLength);

        return writer.Position < denseLength
            ? BuildPlan.Tree(writer.Position)
            : BuildPlan.Dense(denseLength);
    }

    internal static int GetMaximumSize(int levels)
    {
        ValidateLevels(levels);
        return GetDenseSize(GetVoxelCount(levels));
    }

    internal static bool TryBuild(
        ReadOnlySpan<uint> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);

        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
            throw new ArgumentException("Source and destination must not overlap.", nameof(destination));

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return TryBuildCore(source, levels, destination, out bytesWritten, DenseVoxelLayout.Linear, skipProvesDense: false);
            var linear = ArrayPool<uint>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return TryBuildCore(linear.AsSpan(0, source.Length), levels, destination, out bytesWritten, DenseVoxelLayout.Linear, skipProvesDense: false);
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(linear);
            }
        }

        return TryBuildCore(source, levels, destination, out bytesWritten, layout, skipProvesDense: false);
    }

    private static bool TryBuildCore(
        ReadOnlySpan<uint> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout,
        bool skipProvesDense)
    {
        bytesWritten = 0;
        if (destination.Length < HeaderSize + 1)
            return false;

        var denseLength = GetDenseSize(source.Length);
        if (!skipProvesDense && destination.Length >= denseLength && ProvesDense32(source))
        {
            WriteDense(source, destination[HeaderSize..denseLength], levels, layout);
            WriteHeader(destination, levels, StorageKind.Dense);
            bytesWritten = denseLength;
            return true;
        }
        var speculativeLength = Math.Min(destination.Length, denseLength);
        var writer = new OctreeWriter(destination[..speculativeLength], measureOnly: false);
        var treeCompleted = BuildRoot(source, levels, layout, ref writer, out var root);

        if (treeCompleted && root.IsUniform)
        {
            if (!writer.WriteVarUInt(root.Value))
                treeCompleted = false;
        }
        else if (treeCompleted)
        {
            var rootLength = writer.Position - root.NodeOffset;
            if ((uint)(rootLength - MinimumNodeSize) > MaximumNodeSize - MinimumNodeSize)
                treeCompleted = false;
            else if (!writer.WriteByte((byte)rootLength))
                treeCompleted = false;
        }

        if (!treeCompleted || writer.Position >= denseLength)
        {
            if (destination.Length < denseLength)
                return false;

            WriteDense(source, destination[HeaderSize..denseLength], levels, layout);
            WriteHeader(destination, levels, StorageKind.Dense);
            bytesWritten = denseLength;
            return true;
        }

        WriteHeader(destination, levels, root.IsUniform ? StorageKind.Uniform : StorageKind.Tree);
        bytesWritten = writer.Position;
        return true;
    }

    internal static bool ProvesDense32(ReadOnlySpan<uint> source)
    {
        // Adjacent pairs are siblings in both input layouts. If they differ,
        // both terminal varints must be written, regardless of their ancestors.
        const uint fourByteMinimum = 1u << 21;
        const uint fiveByteMinimum = 1u << 28;
        if (source.Length < 512 || source[0] == source[1] ||
            Math.Min(source[0], source[1]) < fourByteMinimum)
            return false;
        int middle = source.Length / 2;
        if (source[middle] == source[middle + 1] ||
            Math.Min(source[middle], source[middle + 1]) < fourByteMinimum)
            return false;

        long minimumBytes = 0;
#if NET10_0_OR_GREATER
        if (Vector.IsHardwareAccelerated)
        {
            var packed = MemoryMarshal.Cast<uint, Vector<ulong>>(source);
            var lowMask = new Vector<ulong>(uint.MaxValue);
            var fourBytes = new Vector<ulong>(fourByteMinimum);
            var fiveBytes = new Vector<ulong>(fiveByteMinimum);
            var countFour = Vector<ulong>.Zero;
            var countFive = Vector<ulong>.Zero;
            foreach (var pairVector in packed)
            {
                var first = pairVector & lowMask;
                var second = pairVector >>> 32;
                var minimum = Vector.Min(first, second);
                var different = ~Vector.Equals(first, second);
                // Subtracting a true comparison mask increments the lane.
                countFour -= different & Vector.GreaterThanOrEqual(minimum, fourBytes);
                countFive -= different & Vector.GreaterThanOrEqual(minimum, fiveBytes);
            }
            minimumBytes = (long)(8 * Vector.Sum(countFour) + 2 * Vector.Sum(countFive));
            return minimumBytes >= (long)source.Length * sizeof(uint);
        }
#endif
        for (int i = 0; i < source.Length; i += 2)
        {
            uint a = source[i], b = source[i + 1];
            if (a != b)
            {
                var minimum = Math.Min(a, b);
                if (minimum >= fourByteMinimum) minimumBytes += 8;
                if (minimum >= fiveByteMinimum) minimumBytes += 2;
            }
        }
        return minimumBytes >= (long)source.Length * sizeof(uint);
    }

    internal static bool TryReadHeader(
        ReadOnlySpan<byte> data,
        out int levels,
        out StorageKind storageKind)
    {
        levels = default;
        storageKind = default;

        if (data.Length < HeaderSize + 1 || data[0] != Magic)
            return false;

        var metadata = data[1];
        var version = (metadata & VersionMask) >> VersionShift;
        if (version != Octree.FormatVersion)
            return false;

        levels = (metadata & LevelMask) >> LevelShift;
        if ((uint)levels > Octree.MaxLevels)
            return false;

        storageKind = (StorageKind)(metadata & StorageKindMask);
        if (storageKind > StorageKind.Dense)
            return false;

        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            return TryReadVarUInt(data, ref cursor, out _) && cursor == data.Length;
        }

        if (storageKind == StorageKind.Dense)
            return data.Length == GetDenseSize(GetVoxelCount(levels));

        if (levels == 0 || data.Length < HeaderSize + MinimumNodeSize + 1)
            return false;

        var rootLength = data[^1];
        return rootLength is >= MinimumNodeSize and <= MaximumNodeSize &&
               data.Length - 1 - rootLength >= HeaderSize;
    }

    internal static bool IsWellFormed(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind)
    {
        if (!TryReadHeader(data, out var encodedLevels, out var encodedKind) ||
            encodedLevels != levels ||
            encodedKind != storageKind)
        {
            return false;
        }

        if (storageKind is StorageKind.Uniform or StorageKind.Dense)
            return true;

        var bodyEnd = data.Length - 1;
        var rootLength = data[^1];
        var rootOffset = bodyEnd - rootLength;

        return TryValidateNode(
                   data[..bodyEnd],
                   rootOffset,
                   levels,
                   out var subtreeStart,
                   out var nodeEnd) &&
               subtreeStart == HeaderSize &&
               nodeEnd == bodyEnd &&
               nodeEnd - rootOffset == rootLength;
    }

    internal static bool IsEmpty(ReadOnlySpan<byte> data, StorageKind storageKind)
    {
        // A validated tree is canonical: an all-zero subtree collapses to a
        // uniform encoding, so any surviving tree contains a nonzero leaf.
        if (storageKind == StorageKind.Tree)
            return false;

        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            return TryReadVarUInt(data, ref cursor, out var value) && value == 0;
        }

        var dense = data[HeaderSize..];
#if NET10_0_OR_GREATER
        return dense.IndexOfAnyExcept((byte)0) < 0;
#else
        for (var index = 0; index < dense.Length; index++)
            if (dense[index] != 0) return false;
        return true;
#endif
    }

    internal static bool TryGet(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
    {
        value = default;
        var sideLength = 1 << levels;
        if ((uint)x >= (uint)sideLength ||
            (uint)y >= (uint)sideLength ||
            (uint)z >= (uint)sideLength)
        {
            return false;
        }

        return TryGetUnchecked(data, levels, storageKind, x, y, z, out value);
    }

    internal static bool TryGetUnchecked(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
        => TryGetUnchecked(data, levels, storageKind, x, y, z, out value, out _);

    internal static bool TryGetUnchecked(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;

        if (storageKind != StorageKind.Tree)
        {
            if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
            {
                byte b = data[HeaderSize];
                if ((sbyte)b >= 0) { value = b; lodLevel = levels; return true; }
            }
            return TryGetNonTreeSlow(data, levels, storageKind, x, y, z, out value, out lodLevel);
        }

        int bodyLen = data.Length - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return false;

        ref byte bodyRef = ref MemoryMarshal.GetReference(data);
        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if ((uint)(rootLength - MinimumNodeSize) > (uint)(MaximumNodeSize - MinimumNodeSize) ||
            nodeOffset < HeaderSize)
        {
            return false;
        }

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            int nodeStart = nodeOffset;
            if ((uint)nodeStart >= (uint)bodyLen)
                return false;

            int cursor = nodeStart + 1;
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeStart);
            int child = (((x >> bit) & 1) << 2) |
                        (((y >> bit) & 1) << 1) |
                        ((z >> bit) & 1);

            uint token;
            if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                int shift = child << 3;
                if ((packed & (0x8080808080808080UL >> (56 - shift))) == 0)
                {
                    token = (byte)(packed >> shift);
                    goto HaveToken;
                }
            }

            long slow = ReadChildTokenValidatedSlow(ref bodyRef, bodyLen, cursor, child);
            if (slow < 0) return false;
            token = (uint)slow;

        HaveToken:
            if ((uniformMask & (1 << child)) != 0)
            {
                value = token;
                lodLevel = bit;
                return true;
            }

            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize))
                return false;

            nodeOffset = nodeStart - (int)token;
        }

        return false;
    }

    // 2 KiB L1-resident byte-select LUT: ByteSelect[(k << 8) | b] = 0-based index of k-th set bit in byte b (k in 0..7).
    private static readonly byte[] s_byteSelect = CreateByteSelectTable();

    private static byte[] CreateByteSelectTable()
    {
        var table = new byte[8 * 256];
        for (int b = 0; b < 256; b++)
        {
            int seen = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((b & (1 << bit)) != 0)
                {
                    table[(seen << 8) | b] = (byte)bit;
                    seen++;
                }
            }
        }
        return table;
    }

#if NET10_0_OR_GREATER
    // Single-POPCNT branchless 16-bit nth-set-bit select (~7 cycles, zero mispredictions, zero vzeroupper).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SelectNthBit16(uint m, int k)
    {
        int c = BitOperations.PopCount(m & 0xFFu);
        int pos = 0;
        if (k >= c) { pos = 8; m >>= 8; k -= c; }
        return pos + Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s_byteSelect), (nuint)(uint)((k << 8) | (int)(m & 0xFFu)));
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint GetTrustedArray(byte[] data, int levels, int x, int y, int z)
    {
        var kind = (StorageKind)(data[1] & StorageKindMask);
        if (kind == StorageKind.Tree)
        {
#if NET10_0_OR_GREATER
            return GetTreeTrusted(ref MemoryMarshal.GetArrayDataReference(data), data.Length, levels, x, y, z);
#else
            return GetTreeTrusted(ref MemoryMarshal.GetReference(data.AsSpan()), data.Length, levels, x, y, z);
#endif
        }
        if (kind == StorageKind.Uniform && data.Length == HeaderSize + 1)
        {
            byte b = data[HeaderSize];
            if ((sbyte)b >= 0) return b;
        }
        return GetNonTreeTrusted(data, levels, kind, x, y, z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint GetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z)
    {
        if (storageKind == StorageKind.Tree)
            return GetTreeTrusted(ref MemoryMarshal.GetReference(data), data.Length, levels, x, y, z);
        if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
        {
            byte b = data[HeaderSize];
            if ((sbyte)b >= 0) return b;
        }
        return GetNonTreeTrusted(data, levels, storageKind, x, y, z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint GetNonTreeTrusted(ReadOnlySpan<byte> data, int levels, StorageKind storageKind, int x, int y, int z)
    {
        if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
        {
            byte b = data[HeaderSize];
            if ((sbyte)b >= 0) return b;
        }
        return TryGetNonTreeSlow(data, levels, storageKind, x, y, z, out var v, out _)
            ? v : OctreeThrowHelper.ThrowMalformed();
    }

    // Standalone zero-spill, zero-prolog-zeroing, zero-vzeroupper trusted tree traversal (JIT-03b, SIMD-06).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint GetTreeTrusted(ref byte bodyRef, int dataLength, int levels, int x, int y, int z)
    {
        int bodyLen = dataLength - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return OctreeThrowHelper.ThrowMalformed();

        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if ((uint)(rootLength - MinimumNodeSize) > (uint)(MaximumNodeSize - MinimumNodeSize) ||
            nodeOffset < HeaderSize)
            return OctreeThrowHelper.ThrowMalformed();

#if NET10_0_OR_GREATER
        ref uint spread = ref MemoryMarshal.GetArrayDataReference(Spread3);
        uint path = ((Unsafe.Add(ref spread, (nuint)(uint)x) << 2) |
                     (Unsafe.Add(ref spread, (nuint)(uint)y) << 1) |
                      Unsafe.Add(ref spread, (nuint)(uint)z)) << (32 - levels * 3);
#else
        var spread = Spread3;
        uint path = ((spread[x] << 2) | (spread[y] << 1) | spread[z]) << (32 - levels * 3);
#endif

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
            int cursor = nodeOffset + 1;
            int child = (int)(path >> 29);
            path <<= 3;

            if (uniformMask == byte.MaxValue && BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                if ((packed & 0x8080808080808080UL) == 0)
                    return (byte)(packed >> (child << 3));
            }

            uint token;
            if (child == 0)
            {
                byte b0 = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor);
                if ((sbyte)b0 >= 0) { token = b0; goto HaveToken; }
                byte b1 = Unsafe.Add(ref bodyRef, (nuint)(uint)(cursor + 1));
                if ((sbyte)b1 >= 0) { token = (uint)(b0 & 0x7fu) | ((uint)b1 << 7); goto HaveToken; }
                long wide = ReadVarUIntAtSlow(ref bodyRef, bodyLen, cursor);
                if (wide < 0) return OctreeThrowHelper.ThrowMalformed();
                token = (uint)wide;
                goto HaveToken;
            }

#if NET10_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                int avail = bodyLen - cursor;
                uint termMask;
                if (avail >= 16)
                    termMask = (~Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)cursor).ExtractMostSignificantBits()) & 0xFFFFu;
                else if (bodyLen >= 16)
                {
                    uint cont = Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)(bodyLen - 16)).ExtractMostSignificantBits() >> (16 - avail);
                    termMask = (~cont) & ((1u << avail) - 1u);
                }
                else
                    termMask = 0;

                if (BitOperations.PopCount(termMask) > child)
                {
                    int tokOff = cursor + SelectNthBit16((termMask << 1) | 1u, child);
                    byte b0 = Unsafe.Add(ref bodyRef, (nuint)(uint)tokOff);
                    if ((sbyte)b0 >= 0) { token = b0; goto HaveToken; }
                    byte b1 = Unsafe.Add(ref bodyRef, (nuint)(uint)(tokOff + 1));
                    if ((sbyte)b1 >= 0) { token = (uint)(b0 & 0x7fu) | ((uint)b1 << 7); goto HaveToken; }
                    long wide = ReadVarUIntAtSlow(ref bodyRef, bodyLen, tokOff);
                    if (wide < 0) return OctreeThrowHelper.ThrowMalformed();
                    token = (uint)wide;
                    goto HaveToken;
                }
            }
#endif

            long slow = ReadChildTokenTrustedSlow(ref bodyRef, bodyLen, cursor, child);
            if (slow < 0) return OctreeThrowHelper.ThrowMalformed();
            token = (uint)slow;

        HaveToken:
            if ((uniformMask & (1 << child)) != 0)
                return token;

            if (bit == 0 || token == 0 || token > (uint)(nodeOffset - HeaderSize))
                return OctreeThrowHelper.ThrowMalformed();

            nodeOffset -= (int)token;
        }

        return OctreeThrowHelper.ThrowMalformed();
    }

    internal static bool TryGetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
        => TryGetTrusted(data, levels, storageKind, x, y, z, out value, out _);

    internal static bool TryGetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;

        if (storageKind != StorageKind.Tree)
        {
            if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
            {
                byte b = data[HeaderSize];
                if ((sbyte)b >= 0) { value = b; lodLevel = levels; return true; }
            }
            return TryGetNonTreeSlow(data, levels, storageKind, x, y, z, out value, out lodLevel);
        }

        int bodyLen = data.Length - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return false;

        ref byte bodyRef = ref MemoryMarshal.GetReference(data);
        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if ((uint)(rootLength - MinimumNodeSize) > (uint)(MaximumNodeSize - MinimumNodeSize) ||
            nodeOffset < HeaderSize)
        {
            return false;
        }

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            int nodeStart = nodeOffset;
            if ((uint)nodeStart >= (uint)bodyLen)
                return false;

            int cursor = nodeStart + 1;
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeStart);
            int child = (((x >> bit) & 1) << 2) |
                        (((y >> bit) & 1) << 1) |
                        ((z >> bit) & 1);

            uint token;
            if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                int shift = child << 3;
                if ((packed & (0x8080808080808080UL >> (56 - shift))) == 0)
                {
                    token = (byte)(packed >> shift);
                    goto HaveToken;
                }
            }

#if NET10_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                int avail = bodyLen - cursor;
                uint termMask;
                if (avail >= 16)
                {
                    termMask = (~Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)cursor).ExtractMostSignificantBits()) & 0xFFFFu;
                }
                else if (bodyLen >= 16)
                {
                    uint cont = Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)(bodyLen - 16)).ExtractMostSignificantBits() >> (16 - avail);
                    termMask = (~cont) & ((1u << avail) - 1u);
                }
                else
                {
                    termMask = 0;
                }

                if (BitOperations.PopCount(termMask) > child)
                {
                    int tokOff = cursor;
                    if (child != 0)
                    {
                        uint m = termMask;
                        for (int s = child - 1; s > 0; s--)
                            m &= m - 1;
                        tokOff += BitOperations.TrailingZeroCount(m) + 1;
                    }
                    byte b0 = Unsafe.Add(ref bodyRef, (nuint)(uint)tokOff);
                    if ((sbyte)b0 >= 0)
                    {
                        token = b0;
                        goto HaveToken;
                    }
                    byte b1 = Unsafe.Add(ref bodyRef, (nuint)(uint)(tokOff + 1));
                    if ((sbyte)b1 >= 0)
                    {
                        token = (uint)(b0 & 0x7f) | ((uint)b1 << 7);
                        goto HaveToken;
                    }
                    long wide = ReadVarUIntAtSlow(ref bodyRef, bodyLen, tokOff);
                    if (wide < 0) return false;
                    token = (uint)wide;
                    goto HaveToken;
                }
            }
#endif

            long slow = ReadChildTokenTrustedSlow(ref bodyRef, bodyLen, cursor, child);
            if (slow < 0) return false;
            token = (uint)slow;

        HaveToken:
            if ((uniformMask & (1 << child)) != 0)
            {
                value = token;
                lodLevel = bit;
                return true;
            }

            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize))
                return false;

            nodeOffset = nodeStart - (int)token;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryGetNonTreeSlow(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;
        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            if (!TryReadVarUInt(data, ref cursor, out value) || cursor != data.Length)
                return false;
            lodLevel = levels;
            return true;
        }

        var flatIndex = (((x << levels) + y) << levels) + z;
        var byteOffset = HeaderSize + (flatIndex << 2);
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(byteOffset, sizeof(uint)));
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadVarUIntAtSlow(ref byte bodyRef, int bodyLen, int offset)
    {
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        return TryReadVarUInt(body, ref offset, out var value) ? value : -1L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadChildTokenTrustedSlow(ref byte bodyRef, int bodyLen, int cursor, int child)
    {
        for (int index = 0; index < child; index++)
        {
            if ((uint)cursor >= (uint)bodyLen) return -1L;
            byte b = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);
            if ((sbyte)b < 0)
            {
                while (true)
                {
                    if ((uint)cursor >= (uint)bodyLen) return -1L;
                    if ((sbyte)Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++) >= 0) break;
                }
            }
        }
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        return TryReadVarUInt(body, ref cursor, out var token) ? token : -1L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadChildTokenValidatedSlow(ref byte bodyRef, int bodyLen, int cursor, int child)
    {
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        for (int index = 0; index < child; index++)
        {
            if (!TryReadVarUInt(body, ref cursor, out _)) return -1L;
        }
        return TryReadVarUInt(body, ref cursor, out var token) ? token : -1L;
    }

    // A uniform child at the final level represents exactly one voxel. Its
    // varint can be replaced without changing any node offsets when widths match.
    internal static bool TryPatchSingleLeaf(ReadOnlySpan<byte> data, Span<byte> destination,
        int levels, int x, int y, int z, uint value)
    {
        if (levels == 0 || GetStorageKindUnchecked(data) != StorageKind.Tree) return false;
        var body = (ReadOnlySpan<byte>)data[..^1];
        var nodeOffset = body.Length - data[^1];
        for (var bit = levels - 1; bit >= 0; bit--)
        {
            var nodeStart = nodeOffset;
            var cursor = nodeStart;
            var mask = body[cursor++];
            var child = (((x >> bit) & 1) << 2) | (((y >> bit) & 1) << 1) | ((z >> bit) & 1);
            for (var index = 0; index < child; index++)
                if (!TryReadVarUInt(body, ref cursor, out _)) return false;
            var valueOffset = cursor;
            if (!TryReadVarUInt(body, ref cursor, out var token)) return false;
            if ((mask & (1 << child)) != 0)
            {
                if (bit != 0) return false;
                var width = cursor - valueOffset;
                var remaining = value;
                var newWidth = 1;
                while (remaining >= 0x80) { remaining >>= 7; newWidth++; }
                if (newWidth != width) return false;
                if (destination.IsEmpty) return true;
                for (var index = 0; index < width - 1; index++)
                {
                    destination[valueOffset + index] = (byte)(value | 0x80);
                    value >>= 7;
                }
                destination[valueOffset + width - 1] = (byte)value;
                return true;
            }
            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize)) return false;
            nodeOffset = nodeStart - (int)token;
        }
        return false;
    }

    // Incremental O(edits * levels) post-order subtree patcher (ALG-01, ALG-06):
    // Unchanged child subtrees are contiguous byte ranges with strictly relative backward offsets,
    // so they are blitted verbatim via memcpy while only edited root-to-leaf paths are rewritten.
    internal static byte[]? TryPatchSparse(ReadOnlySpan<byte> source, int levels,
        SparseVoxelEdits<uint> edits, int channel)
    {
        if (GetStorageKindUnchecked(source) != StorageKind.Tree ||
            levels < 3 || edits.Count == 0 || edits.Count > 256 ||
            edits.Count > GetVoxelCount(levels) / 32)
            return null;

        Span<int> paths = stackalloc int[edits.Count];
        Span<uint> values = stackalloc uint[edits.Count];
        var spread = Spread3;
        int mask = (1 << levels) - 1;
        int shiftX = levels * 2;
        int count = 0;

        for (int i = 0; i < edits.Count; i++)
        {
            if (!edits.HasValue(channel, i)) continue;
            int key = edits.Key(i);
            int path = (int)((spread[key >> shiftX] << 2) | (spread[(key >> levels) & mask] << 1) | spread[key & mask]);
            uint val = edits.Value(channel, i);
            int j = count++;
            while (j > 0 && paths[j - 1] > path)
            {
                paths[j] = paths[j - 1];
                values[j] = values[j - 1];
                j--;
            }
            paths[j] = path;
            values[j] = val;
        }

        if (count == 0)
            return null;

        int denseLength = GetDenseSize(GetVoxelCount(levels));
        int cap = Math.Min(denseLength, checked(source.Length + count * levels * MaximumNodeSize + 64));
        byte[]? rented = null;
        Span<byte> scratch = cap <= 1024
            ? stackalloc byte[cap]
            : (rented = ArrayPool<byte>.Shared.Rent(cap));
        try
        {
            var body = source[..^1];
            int rootOffset = body.Length - source[^1];
            var writer = new OctreeWriter(scratch.Slice(0, cap), startPosition: HeaderSize, limit: Math.Min(cap, denseLength));

            if (!PatchTreeSubtree(body, rootOffset, HeaderSize, levels, paths[..count], values[..count],
                    ref writer, out var root))
                return null;

            if (root.IsUniform)
            {
                if (!writer.WriteVarUInt(root.Value) || writer.Position >= denseLength)
                    return null;
                WriteHeader(scratch, levels, StorageKind.Uniform);
            }
            else
            {
                int rootLen = writer.Position - root.NodeOffset;
                if ((uint)(rootLen - MinimumNodeSize) > MaximumNodeSize - MinimumNodeSize ||
                    !writer.WriteByte((byte)rootLen) || writer.Position >= denseLength)
                    return null;
                WriteHeader(scratch, levels, StorageKind.Tree);
            }

            int total = writer.Position;
#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(total);
#else
            var encoded = new byte[total];
#endif
            scratch[..total].CopyTo(encoded);
            return encoded;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipNodeHeader(ReadOnlySpan<byte> body, int nodeOffset)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int cursor = nodeOffset + 1;
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
                return cursor + 8;
        }
        for (int c = 0; c < 8; c++)
        {
            while ((sbyte)Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++) < 0) { }
        }
        return cursor;
    }

    private static bool PatchTreeSubtree(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int subtreeStart,
        int level,
        scoped ReadOnlySpan<int> paths,
        scoped ReadOnlySpan<uint> values,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int cursor = nodeOffset;
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);
        Span<uint> tokens = stackalloc uint[8];
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                tokens[0] = (byte)packed;
                tokens[1] = (byte)(packed >> 8);
                tokens[2] = (byte)(packed >> 16);
                tokens[3] = (byte)(packed >> 24);
                tokens[4] = (byte)(packed >> 32);
                tokens[5] = (byte)(packed >> 40);
                tokens[6] = (byte)(packed >> 48);
                tokens[7] = (byte)(packed >> 56);
                goto TokensReady;
            }
        }
        for (int c = 0; c < 8; c++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[c]))
            {
                result = default;
                return false;
            }
        }

    TokensReady:
        int outSubtreeStart = writer.Position;
        int childStart = subtreeStart;
        int editCursor = 0;
        int shift = (level - 1) * 3;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];

        for (int c = 0; c < 8; c++)
        {
            int editStart = editCursor;
            while (editCursor < paths.Length && ((paths[editCursor] >> shift) & 7) == c)
                editCursor++;
            int editLen = editCursor - editStart;

            if ((uniformMask & (1 << c)) != 0)
            {
                if (editLen == 0)
                {
                    children[c] = SubtreeResult.Uniform(tokens[c]);
                }
                else if (level == 1)
                {
                    children[c] = SubtreeResult.Uniform(values[editStart]);
                }
                else if (!BuildSparseSubtree(paths.Slice(editStart, editLen), values.Slice(editStart, editLen),
                             tokens[c], level - 1, ref writer, out children[c]))
                {
                    result = default;
                    return false;
                }
                continue;
            }

            int childNodeOffset = nodeOffset - (int)tokens[c];
            int childEnd = SkipNodeHeader(body, childNodeOffset);

            if (editLen == 0)
            {
                int sliceLen = childEnd - childStart;
                int dstSubStart = writer.Position;
                if (!writer.WriteBytes(body.Slice(childStart, sliceLen)))
                {
                    result = default;
                    return false;
                }
                children[c] = SubtreeResult.Node(dstSubStart + (childNodeOffset - childStart));
            }
            else if (!PatchTreeSubtree(body, childNodeOffset, childStart, level - 1,
                         paths.Slice(editStart, editLen), values.Slice(editStart, editLen),
                         ref writer, out children[c]))
            {
                result = default;
                return false;
            }

            childStart = childEnd;
        }

        // Canonical collapse check: edits may have made all 8 children uniform with the same value.
        if (children[0].IsUniform)
        {
            uint v0 = children[0].Value;
            if (children[1].IsUniform && children[1].Value == v0 &&
                children[2].IsUniform && children[2].Value == v0 &&
                children[3].IsUniform && children[3].Value == v0 &&
                children[4].IsUniform && children[4].Value == v0 &&
                children[5].IsUniform && children[5].Value == v0 &&
                children[6].IsUniform && children[6].Value == v0 &&
                children[7].IsUniform && children[7].Value == v0)
            {
                writer.Rewind(outSubtreeStart);
                result = SubtreeResult.Uniform(v0);
                return true;
            }
        }

        return WriteNode(children, ref writer, out result);
    }

    private static bool BuildSparseSubtree(
        scoped ReadOnlySpan<int> paths,
        scoped ReadOnlySpan<uint> values,
        uint background,
        int level,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        if (paths.IsEmpty)
        {
            result = SubtreeResult.Uniform(background);
            return true;
        }
        if (level == 0)
        {
            result = SubtreeResult.Uniform(values[0]);
            return true;
        }

        // Fast check if every edit matches background.
        bool anyDiff = false;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] != background) { anyDiff = true; break; }
        }
        if (!anyDiff)
        {
            result = SubtreeResult.Uniform(background);
            return true;
        }

        int outSubtreeStart = writer.Position;
        int shift = (level - 1) * 3;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        children.Fill(SubtreeResult.Uniform(background));

        int start = 0;
        while (start < paths.Length)
        {
            int c = (paths[start] >> shift) & 7;
            int end = start + 1;
            while (end < paths.Length && ((paths[end] >> shift) & 7) == c) end++;
            if (!BuildSparseSubtree(paths.Slice(start, end - start), values.Slice(start, end - start),
                    background, level - 1, ref writer, out children[c]))
            {
                result = default;
                return false;
            }
            start = end;
        }

        if (children[0].IsUniform)
        {
            uint v0 = children[0].Value;
            if (children[1].IsUniform && children[1].Value == v0 &&
                children[2].IsUniform && children[2].Value == v0 &&
                children[3].IsUniform && children[3].Value == v0 &&
                children[4].IsUniform && children[4].Value == v0 &&
                children[5].IsUniform && children[5].Value == v0 &&
                children[6].IsUniform && children[6].Value == v0 &&
                children[7].IsUniform && children[7].Value == v0)
            {
                writer.Rewind(outSubtreeStart);
                result = SubtreeResult.Uniform(v0);
                return true;
            }
        }

        return WriteNode(children, ref writer, out result);
    }

    internal static bool TryCopyTo(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        Span<uint> destination,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        bool trusted = false)
    {
        DenseVoxel.Validate(layout);
        var count = GetVoxelCount(levels);
        if (destination.Length < count ||
            MemoryMarshal.AsBytes(destination[..count]).Overlaps(data) ||
            (!trusted && !IsWellFormed(data, levels, storageKind)))
            return false;

        destination = destination[..count];
        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            if (!TryReadVarUInt(data, ref cursor, out var value))
                return false;
            destination.Fill(value);
            return true;
        }

        if (storageKind == StorageKind.Dense)
        {
            ReadDense(data[HeaderSize..], destination, levels, layout);
            return true;
        }

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return TryCopyTo(data, levels, storageKind, destination, DenseVoxelLayout.Linear, trusted: true);
            var linear = ArrayPool<uint>.Shared.Rent(count);
            try
            {
                if (!TryCopyTo(data, levels, storageKind, linear.AsSpan(0, count), DenseVoxelLayout.Linear, trusted: true))
                    return false;
                DenseVoxel.ConvertLayout(linear.AsSpan(0, count), destination, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4);
                return true;
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(linear);
            }
        }

        var body = data[..^1];
        var rootOffset = body.Length - data[^1];
        if (levels >= 6 && VoxelWorkScheduler.ComputeTargetConcurrency(8, VoxelWorkProfile.ComputeHeavy) > 1)
            return TryDecodeRootParallel8(body, rootOffset, levels, layout, destination);

        if (layout == DenseVoxelLayout.Morton)
            return TryDecodeMortonNode(body, rootOffset, levels, destination);
        return TryDecodeNode(
            body,
            rootOffset,
            levels,
            1 << levels,
            0,
            new LinearStrides(layout, 1 << levels),
            destination);
    }

    private readonly unsafe struct ParallelDecodeState
    {
        public readonly byte* Body;
        public readonly int BodyLength;
        public readonly uint* Destination;
        public readonly int DestinationLength;
        public readonly int RootOffset;
        public readonly int Levels;
        public readonly DenseVoxelLayout Layout;
        public readonly byte UniformMask;
        public readonly uint* Tokens;
        public readonly int* Failed;

        public ParallelDecodeState(byte* body, int bodyLength, uint* destination, int destinationLength,
            int rootOffset, int levels, DenseVoxelLayout layout, byte uniformMask, uint* tokens, int* failed)
        {
            Body = body; BodyLength = bodyLength; Destination = destination; DestinationLength = destinationLength;
            RootOffset = rootOffset; Levels = levels; Layout = layout; UniformMask = uniformMask;
            Tokens = tokens; Failed = failed;
        }
    }

    private static unsafe void DecodeOctantWorker(object? _, nint statePtr, int index)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelDecodeState>((void*)statePtr);
        var body = new ReadOnlySpan<byte>(s.Body, s.BodyLength);
        if (s.Layout == DenseVoxelLayout.Morton)
        {
            int child = MortonChild(index);
            int childCount = s.DestinationLength >> 3;
            var output = new Span<uint>(s.Destination + index * childCount, childCount);
            if ((s.UniformMask & (1 << child)) != 0)
            {
                output.Fill(s.Tokens[child]);
            }
            else
            {
                uint distance = s.Tokens[child];
                if (distance == 0 || distance > (uint)(s.RootOffset - HeaderSize) ||
                    !TryDecodeMortonNode(body, s.RootOffset - (int)distance, s.Levels - 1, output))
                {
                    Volatile.Write(ref *s.Failed, 1);
                }
            }
        }
        else
        {
            int side = 1 << s.Levels;
            int half = side >> 1;
            var strides = new LinearStrides(s.Layout, side);
            int childBase = strides.ChildOffset(index, half);
            var dst = new Span<uint>(s.Destination, s.DestinationLength);
            if ((s.UniformMask & (1 << index)) != 0)
            {
                FillRegion(dst, side, childBase, half, s.Tokens[index]);
            }
            else
            {
                uint distance = s.Tokens[index];
                if (distance == 0 || distance > (uint)(s.RootOffset - HeaderSize) ||
                    !TryDecodeNode(body, s.RootOffset - (int)distance, s.Levels - 1, side, childBase, in strides, dst))
                {
                    Volatile.Write(ref *s.Failed, 1);
                }
            }
        }
    }

    private static unsafe bool TryDecodeRootParallel8(ReadOnlySpan<byte> body, int rootOffset, int levels,
        DenseVoxelLayout layout, Span<uint> destination)
    {
        if ((uint)rootOffset >= (uint)body.Length) return false;
        int cursor = rootOffset;
        byte uniformMask = body[cursor++];
        uint* tokens = stackalloc uint[8];
        for (int child = 0; child < 8; child++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[child]))
                return false;
        }
        int failed = 0;
        fixed (byte* bodyPtr = body)
        fixed (uint* dstPtr = destination)
        {
            var state = new ParallelDecodeState(bodyPtr, body.Length, dstPtr, destination.Length,
                rootOffset, levels, layout, uniformMask, tokens, &failed);
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(8, VoxelWorkProfile.ComputeHeavy, &DecodeOctantWorker, null, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            VoxelWorkScheduler.Execute(8, VoxelWorkProfile.ComputeHeavy, idx => DecodeOctantWorker(null, stateAddr, idx));
#endif
        }
        return failed == 0;
    }

    private static void ValidateSource(ReadOnlySpan<uint> source, int levels)
    {
        ValidateLevels(levels);
        var expected = GetVoxelCount(levels);
        if (source.Length != expected)
            throw new ArgumentException(
                $"Source must contain exactly {expected} elements for {levels} levels; it contains {source.Length}.",
                nameof(source));
    }

    private static int GetDenseSize(int valueCount) =>
        checked(HeaderSize + (valueCount * sizeof(uint)));

    private static void WriteHeader(Span<byte> destination, int levels, StorageKind storageKind)
    {
        destination[0] = Magic;
        destination[1] = (byte)(
            (Octree.FormatVersion << VersionShift) |
            (levels << LevelShift) |
            (byte)storageKind);
    }

    private static void WriteDense(ReadOnlySpan<uint> source, Span<byte> destination, int levels, DenseVoxelLayout layout)
    {
        if (layout != DenseVoxelLayout.Linear)
        {
            if (BitConverter.IsLittleEndian)
            {
                DenseVoxel.Convert(source, MemoryMarshal.Cast<byte, uint>(destination), levels,
                    layout, DenseVoxelLayout.Linear);
                return;
            }
            var side = 1 << levels;
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(((x * side + y) * side + z) * sizeof(uint), sizeof(uint)),
                    source[DenseVoxel.Index(x, y, z, side, layout)]);
            return;
        }
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(source).CopyTo(destination);
            return;
        }

        for (var index = 0; index < source.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(index * sizeof(uint), sizeof(uint)), source[index]);
    }

    internal static void ReadDense(ReadOnlySpan<byte> source, Span<uint> destination, int levels, DenseVoxelLayout layout)
    {
        if (BitConverter.IsLittleEndian)
        {
            DenseVoxel.Convert(MemoryMarshal.Cast<byte, uint>(source), destination, levels,
                DenseVoxelLayout.Linear, layout);
            return;
        }

        if (layout != DenseVoxelLayout.Linear)
        {
            var side = 1 << levels;
            var index = 0;
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                destination[DenseVoxel.Index(x, y, z, side, layout)] =
                    BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(index++ * sizeof(uint), sizeof(uint)));
            return;
        }
        for (var index = 0; index < destination.Length; index++)
            destination[index] = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(index * sizeof(uint), sizeof(uint)));
    }

    private static bool BuildRoot(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout,
        ref OctreeWriter writer, out SubtreeResult result) => layout == DenseVoxelLayout.Morton
        ? BuildMortonSubtree(source, levels, -1, ref writer, out result)
        : BuildLinearSubtree(source, levels, 0, 1 << levels, 1 << (levels * 2),
            new LinearStrides(layout, 1 << levels), ref writer, out result);

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildLinearSubtree(
        ReadOnlySpan<uint> source,
        int level,
        int baseIndex,
        int rowStride,
        int planeStride,
        in LinearStrides strides,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        if (level == 1)
        {
            ref uint srcRef = ref MemoryMarshal.GetReference(source);
            int sx = strides.X, sy = strides.Y, sz = strides.Z;
            if (sz == 1 && BitConverter.IsLittleEndian)
            {
                ulong r0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref srcRef, (nuint)(uint)baseIndex)));
                ulong r1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sy))));
                int xBase = baseIndex + sx;
                ulong r2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref srcRef, (nuint)(uint)xBase)));
                ulong r3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref srcRef, (nuint)(uint)(xBase + sy))));
                uint lv0 = (uint)r0;
                ulong v0Pair = (ulong)lv0 | ((ulong)lv0 << 32);
                if (((r0 ^ v0Pair) | (r1 ^ v0Pair) | (r2 ^ v0Pair) | (r3 ^ v0Pair)) == 0)
                {
                    result = SubtreeResult.Uniform(lv0);
                    return true;
                }
                if (((r0 | r1 | r2 | r3) & ~0x0000007F_0000007FUL) == 0)
                {
                    ulong packed = (ushort)(r0 | (r0 >> 24))
                        | ((ulong)(ushort)(r1 | (r1 >> 24)) << 16)
                        | ((ulong)(ushort)(r2 | (r2 >> 24)) << 32)
                        | ((ulong)(ushort)(r3 | (r3 >> 24)) << 48);
                    int nodeOffset = writer.Position;
                    if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                    {
                        result = default;
                        return false;
                    }
                    result = SubtreeResult.Node(nodeOffset);
                    return true;
                }
                return WriteLeafWide((uint)r0, (uint)(r0 >> 32), (uint)r1, (uint)(r1 >> 32),
                    (uint)r2, (uint)(r2 >> 32), (uint)r3, (uint)(r3 >> 32), ref writer, out result);
            }
            return BuildLinearLeafStrided(source, baseIndex, in strides, ref writer, out result);
        }

        if (level == 0)
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

#if NET10_0_OR_GREATER
        // Runtime span searches select the supported SIMD width. Collapse a
        // uniform region before visiting its descendants.
        if (IsUniformRegion(source, baseIndex, 1 << level, rowStride, planeStride))
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }
#endif

        var subtreeStart = writer.Position;
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out SubtreeResult8 childrenBuf);
        Span<SubtreeResult> children = childrenBuf;
#else
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
#endif
        var half = 1 << (level - 1);
        var allUniform = true;
        var firstValue = 0u;

        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);

            if (!BuildLinearSubtree(
                    source,
                    level - 1,
                    childBase,
                    rowStride,
                    planeStride,
                    strides,
                    ref writer,
                    out children[child]))
            {
                result = default;
                return false;
            }

            if (child == 0)
                firstValue = children[child].Value;

            if (!children[child].IsUniform || children[child].Value != firstValue)
                allUniform = false;
        }

        if (allUniform)
        {
            writer.Rewind(subtreeStart);
            result = SubtreeResult.Uniform(firstValue);
            return true;
        }

        return WriteNode(children, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool BuildLinearLeafStrided(ReadOnlySpan<uint> source, int baseIndex,
        in LinearStrides strides, ref OctreeWriter writer, out SubtreeResult result)
    {
        ref uint srcRef = ref MemoryMarshal.GetReference(source);
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        uint v0 = Unsafe.Add(ref srcRef, (nuint)(uint)baseIndex);
        uint v1 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sz));
        uint v2 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sy));
        uint v3 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sy + sz));
        uint v4 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sx));
        uint v5 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sx + sz));
        uint v6 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sx + sy));
        uint v7 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sx + sy + sz));
        if (((v0 ^ v1) | (v0 ^ v2) | (v0 ^ v3) | (v0 ^ v4) | (v0 ^ v5) | (v0 ^ v6) | (v0 ^ v7)) == 0)
        {
            result = SubtreeResult.Uniform(v0);
            return true;
        }
        if (((v0 | v1 | v2 | v3 | v4 | v5 | v6 | v7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
        {
            int nodeOffset = writer.Position;
            if (!writer.WriteSingleByteNode(byte.MaxValue, v0, v1, v2, v3, v4, v5, v6, v7))
            {
                result = default;
                return false;
            }
            result = SubtreeResult.Node(nodeOffset);
            return true;
        }
        return WriteLeafWide(v0, v1, v2, v3, v4, v5, v6, v7, ref writer, out result);
    }

    // The wire format numbers children Z-first; the Morton package numbers them X-first.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int MortonChild(int child) => (child >> 2) | (child & 2) | ((child & 1) << 2);

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildMortonSubtree(ReadOnlySpan<uint> source, int level, int uniformPrefix,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        if (level == 1)
        {
            ref uint srcRef = ref MemoryMarshal.GetReference(source);
#if NET10_0_OR_GREATER
            if (Avx2.IsSupported)
            {
                Vector256<uint> v = Vector256.LoadUnsafe(ref srcRef);
                uint first = v.GetElement(0);
                if (Vector256.EqualsAll(v, Vector256.Create(first)))
                {
                    result = SubtreeResult.Uniform(first);
                    return true;
                }
                if (Avx.TestZ(v, Vector256.Create(~0x7Fu)))
                {
                    var wire = Avx2.PermuteVar8x32(v, Vector256.Create(0u, 4u, 2u, 6u, 1u, 5u, 3u, 7u));
                    var p16 = Sse2.PackSignedSaturate(wire.GetLower().AsInt32(), wire.GetUpper().AsInt32());
                    ulong packed = Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar();
                    int nodeOffset = writer.Position;
                    if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                    {
                        result = default;
                        return false;
                    }
                    result = SubtreeResult.Node(nodeOffset);
                    return true;
                }
                return WriteLeafWide(
                    v.GetElement(0), v.GetElement(4), v.GetElement(2), v.GetElement(6),
                    v.GetElement(1), v.GetElement(5), v.GetElement(3), v.GetElement(7),
                    ref writer, out result);
            }
#endif
            uint m0 = srcRef;
            uint m1 = Unsafe.Add(ref srcRef, 1);
            uint m2 = Unsafe.Add(ref srcRef, 2);
            uint m3 = Unsafe.Add(ref srcRef, 3);
            uint m4 = Unsafe.Add(ref srcRef, 4);
            uint m5 = Unsafe.Add(ref srcRef, 5);
            uint m6 = Unsafe.Add(ref srcRef, 6);
            uint m7 = Unsafe.Add(ref srcRef, 7);
            if (((m0 ^ m1) | (m0 ^ m2) | (m0 ^ m3) | (m0 ^ m4) | (m0 ^ m5) | (m0 ^ m6) | (m0 ^ m7)) == 0)
            {
                result = SubtreeResult.Uniform(m0);
                return true;
            }
            if (((m0 | m1 | m2 | m3 | m4 | m5 | m6 | m7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
            {
                int nodeOffset = writer.Position;
                if (!writer.WriteSingleByteNode(byte.MaxValue, m0, m4, m2, m6, m1, m5, m3, m7))
                {
                    result = default;
                    return false;
                }
                result = SubtreeResult.Node(nodeOffset);
                return true;
            }
            return WriteLeafWide(m0, m4, m2, m6, m1, m5, m3, m7, ref writer, out result);
        }

        var value = source[0];
        if (uniformPrefix < 0)
        {
#if NET10_0_OR_GREATER
            uniformPrefix = source.IndexOfAnyExcept(value);
            if (uniformPrefix < 0) uniformPrefix = source.Length;
#else
            uniformPrefix = 1;
            while (uniformPrefix < source.Length && source[uniformPrefix] == value) uniformPrefix++;
#endif
        }
        if (uniformPrefix == source.Length)
        {
            result = SubtreeResult.Uniform(value);
            return true;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out SubtreeResult8 childrenBuf);
        Span<SubtreeResult> children = childrenBuf;
#else
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
#endif
        var childCount = source.Length >> 3;
        for (var child = 0; child < 8; child++)
        {
            var start = MortonChild(child) * childCount;
            if (start + childCount <= uniformPrefix)
                children[child] = SubtreeResult.Uniform(value);
            else if (!BuildMortonSubtree(source.Slice(start, childCount), level - 1,
                         start < uniformPrefix ? uniformPrefix - start : -1, ref writer, out children[child]))
            {
                result = default;
                return false;
            }
        }
        // The prefix's terminating mismatch proves this node cannot collapse.
        return WriteNode(children, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteLeafWide(uint v0, uint v1, uint v2, uint v3, uint v4, uint v5, uint v6, uint v7,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        int nodeOffset = writer.Position;
        if (!writer.WriteByte(byte.MaxValue) ||
            !writer.WriteVarUInt(v0) || !writer.WriteVarUInt(v1) ||
            !writer.WriteVarUInt(v2) || !writer.WriteVarUInt(v3) ||
            !writer.WriteVarUInt(v4) || !writer.WriteVarUInt(v5) ||
            !writer.WriteVarUInt(v6) || !writer.WriteVarUInt(v7))
        {
            result = default;
            return false;
        }
        result = SubtreeResult.Node(nodeOffset);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteNode(scoped ReadOnlySpan<SubtreeResult> children,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        var nodeOffset = writer.Position;
        byte uniformMask = 0;
        uint t0 = children[0].IsUniform ? children[0].Value : (uint)(nodeOffset - children[0].NodeOffset);
        uint t1 = children[1].IsUniform ? children[1].Value : (uint)(nodeOffset - children[1].NodeOffset);
        uint t2 = children[2].IsUniform ? children[2].Value : (uint)(nodeOffset - children[2].NodeOffset);
        uint t3 = children[3].IsUniform ? children[3].Value : (uint)(nodeOffset - children[3].NodeOffset);
        uint t4 = children[4].IsUniform ? children[4].Value : (uint)(nodeOffset - children[4].NodeOffset);
        uint t5 = children[5].IsUniform ? children[5].Value : (uint)(nodeOffset - children[5].NodeOffset);
        uint t6 = children[6].IsUniform ? children[6].Value : (uint)(nodeOffset - children[6].NodeOffset);
        uint t7 = children[7].IsUniform ? children[7].Value : (uint)(nodeOffset - children[7].NodeOffset);
        if (children[0].IsUniform) uniformMask |= 1;
        if (children[1].IsUniform) uniformMask |= 2;
        if (children[2].IsUniform) uniformMask |= 4;
        if (children[3].IsUniform) uniformMask |= 8;
        if (children[4].IsUniform) uniformMask |= 16;
        if (children[5].IsUniform) uniformMask |= 32;
        if (children[6].IsUniform) uniformMask |= 64;
        if (children[7].IsUniform) uniformMask |= 128;

        if (((t0 | t1 | t2 | t3 | t4 | t5 | t6 | t7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
        {
            if (!writer.WriteSingleByteNode(uniformMask, t0, t1, t2, t3, t4, t5, t6, t7))
            {
                result = default;
                return false;
            }
            result = SubtreeResult.Node(nodeOffset);
            return true;
        }

        return WriteNodeWide(uniformMask, children, nodeOffset, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteNodeWide(byte uniformMask, scoped ReadOnlySpan<SubtreeResult> children,
        int nodeOffset, ref OctreeWriter writer, out SubtreeResult result)
    {
        if (!writer.WriteByte(uniformMask))
        {
            result = default;
            return false;
        }
        for (int child = 0; child < 8; child++)
        {
            uint token = children[child].IsUniform
                ? children[child].Value
                : (uint)(nodeOffset - children[child].NodeOffset);
            if (!writer.WriteVarUInt(token))
            {
                result = default;
                return false;
            }
        }
        result = SubtreeResult.Node(nodeOffset);
        return true;
    }

#if NET10_0_OR_GREATER
    private static bool IsUniformRegion(ReadOnlySpan<uint> source, int start, int size, int rowStride, int planeStride)
    {
        ref uint srcRef = ref MemoryMarshal.GetReference(source);
        var value = Unsafe.Add(ref srcRef, (nuint)(uint)start);
        int last = size - 1;
        // O(1) corner/diagonal rejection avoids rescanning thousands of matching rows on non-uniform regions.
        if (Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * planeStride + last * rowStride + last)) != value ||
            Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * rowStride)) != value ||
            Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * planeStride + last)) != value ||
            Unsafe.Add(ref srcRef, (nuint)(uint)(start + (size >> 1) * planeStride + (size >> 1) * rowStride + (size >> 1))) != value)
            return false;

        if (size == rowStride)
            return source.Slice(start, size * size * size).IndexOfAnyExcept(value) < 0;
        if (size == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128<uint> target = Vector128.Create(value);
            for (int x = 0; x < 4; x++)
            {
                int plane = start + x * planeStride;
                Vector128<uint> diff =
                    (Vector128.LoadUnsafe(ref srcRef, (nuint)(uint)plane) ^ target) |
                    (Vector128.LoadUnsafe(ref srcRef, (nuint)(uint)(plane + rowStride)) ^ target) |
                    (Vector128.LoadUnsafe(ref srcRef, (nuint)(uint)(plane + rowStride * 2)) ^ target) |
                    (Vector128.LoadUnsafe(ref srcRef, (nuint)(uint)(plane + rowStride * 3)) ^ target);
                if (diff != Vector128<uint>.Zero)
                    return false;
            }
            return true;
        }
        if (size == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> target = Vector256.Create(value);
            for (int x = 0; x < 8; x++)
            {
                int plane = start + x * planeStride;
                for (int y = 0; y < 8; y += 4)
                {
                    int row = plane + y * rowStride;
                    Vector256<uint> diff =
                        (Vector256.LoadUnsafe(ref srcRef, (nuint)(uint)row) ^ target) |
                        (Vector256.LoadUnsafe(ref srcRef, (nuint)(uint)(row + rowStride)) ^ target) |
                        (Vector256.LoadUnsafe(ref srcRef, (nuint)(uint)(row + rowStride * 2)) ^ target) |
                        (Vector256.LoadUnsafe(ref srcRef, (nuint)(uint)(row + rowStride * 3)) ^ target);
                    if (diff != Vector256<uint>.Zero)
                        return false;
                }
            }
            return true;
        }
        for (var x = 0; x < size; x++)
        {
            var plane = start + x * planeStride;
            for (var y = 0; y < size; y++)
                if (source.Slice(plane + y * rowStride, size).IndexOfAnyExcept(value) >= 0)
                    return false;
        }
        return true;
    }
#endif

    // A clear continuation bit in every byte proves there are eight complete, canonical varints.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSingleByteTokens(ReadOnlySpan<byte> source, out ulong packed) =>
        BinaryPrimitives.TryReadUInt64LittleEndian(source, out packed) &&
        (packed & 0x8080808080808080UL) == 0;

    private static bool TryValidateNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int level,
        out int subtreeStart,
        out int nodeEnd)
    {
        if (level <= 0 || (uint)nodeOffset >= (uint)body.Length)
        {
            subtreeStart = default;
            nodeEnd = default;
            return false;
        }

        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int cursor = nodeOffset + 1;
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);

        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                nodeEnd = cursor + 8;
                if (uniformMask == byte.MaxValue)
                {
                    subtreeStart = nodeOffset;
                    // Eight identical values must be encoded as one uniform region.
                    return packed != (packed & 0xff) * 0x0101010101010101UL;
                }
                if (level == 1)
                {
                    subtreeStart = default;
                    return false;
                }
                int expectedEnd = nodeOffset;
                for (int child = 7; child >= 0; child--)
                {
                    if ((uniformMask & (1 << child)) != 0)
                        continue;
                    uint distance = (byte)(packed >> (child << 3));
                    if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize))
                    {
                        subtreeStart = default;
                        return false;
                    }
                    int childOffset = nodeOffset - (int)distance;
                    if (!TryValidateNode(body, childOffset, level - 1, out int childStart, out int childEnd) ||
                        childEnd != expectedEnd)
                    {
                        subtreeStart = default;
                        return false;
                    }
                    expectedEnd = childStart;
                }
                subtreeStart = expectedEnd;
                return true;
            }
        }

        return TryValidateNodeSlow(body, nodeOffset, cursor, uniformMask, level, out subtreeStart, out nodeEnd);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryValidateNodeSlow(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int cursor,
        byte uniformMask,
        int level,
        out int subtreeStart,
        out int nodeEnd)
    {
        subtreeStart = default;
        nodeEnd = default;

        if (level == 1 && uniformMask != byte.MaxValue)
            return false;

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out UInt8Buffer tokensBuf);
        Span<uint> tokens = tokensBuf;
#else
        Span<uint> tokens = stackalloc uint[8];
#endif
        for (var child = 0; child < 8; child++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[child]))
                return false;
        }

        nodeEnd = cursor;
        if (uniformMask == byte.MaxValue)
        {
            var value = tokens[0];
            var collapsible = true;
            for (var child = 1; child < 8; child++)
                collapsible &= tokens[child] == value;
            if (collapsible)
                return false;
            subtreeStart = nodeOffset;
            return true;
        }

        var expectedEnd = nodeOffset;
        for (var child = 7; child >= 0; child--)
        {
            if ((uniformMask & (1 << child)) != 0)
                continue;

            var distance = tokens[child];
            if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize))
                return false;

            var childOffset = nodeOffset - (int)distance;
            if (!TryValidateNode(
                    body,
                    childOffset,
                    level - 1,
                    out var childStart,
                    out var childEnd) ||
                childEnd != expectedEnd)
            {
                return false;
            }

            expectedEnd = childStart;
        }

        subtreeStart = expectedEnd;
        return true;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static bool TryDecodeNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int level,
        int sideLength,
        int baseIndex,
        in LinearStrides strides,
        Span<uint> destination)
    {
        var cursor = nodeOffset;
        if ((uint)cursor >= (uint)body.Length)
            return false;

        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        var uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);

        if (level == 1)
        {
            if (uniformMask != byte.MaxValue) return false;
            ref uint dstRef = ref MemoryMarshal.GetReference(destination);
            int sx = strides.X, sy = strides.Y, sz = strides.Z;
            if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                if ((packed & 0x8080808080808080UL) == 0)
                {
                    if (sz == 1)
                    {
                        Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex)),
                            (ulong)(byte)packed | ((ulong)(byte)(packed >> 8) << 32));
                        Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy))),
                            (ulong)(byte)(packed >> 16) | ((ulong)(byte)(packed >> 24) << 32));
                        int xBase = baseIndex + sx;
                        Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)xBase)),
                            (ulong)(byte)(packed >> 32) | ((ulong)(byte)(packed >> 40) << 32));
                        Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)(xBase + sy))),
                            (ulong)(byte)(packed >> 48) | ((ulong)(byte)(packed >> 56) << 32));
                        return true;
                    }
                    Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex) = (byte)packed;
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sz)) = (byte)(packed >> 8);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy)) = (byte)(packed >> 16);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy + sz)) = (byte)(packed >> 24);
                    int xb = baseIndex + sx;
                    Unsafe.Add(ref dstRef, (nuint)(uint)xb) = (byte)(packed >> 32);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sz)) = (byte)(packed >> 40);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy)) = (byte)(packed >> 48);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy + sz)) = (byte)(packed >> 56);
                    return true;
                }
            }
            if (!TryReadVarUInt(body, ref cursor, out var v0) || !TryReadVarUInt(body, ref cursor, out var v1) ||
                !TryReadVarUInt(body, ref cursor, out var v2) || !TryReadVarUInt(body, ref cursor, out var v3) ||
                !TryReadVarUInt(body, ref cursor, out var v4) || !TryReadVarUInt(body, ref cursor, out var v5) ||
                !TryReadVarUInt(body, ref cursor, out var v6) || !TryReadVarUInt(body, ref cursor, out var v7))
                return false;
            Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex) = v0;
            Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sz)) = v1;
            Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy)) = v2;
            Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy + sz)) = v3;
            int bx = baseIndex + sx;
            Unsafe.Add(ref dstRef, (nuint)(uint)bx) = v4;
            Unsafe.Add(ref dstRef, (nuint)(uint)(bx + sz)) = v5;
            Unsafe.Add(ref dstRef, (nuint)(uint)(bx + sy)) = v6;
            Unsafe.Add(ref dstRef, (nuint)(uint)(bx + sy + sz)) = v7;
            return true;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out UInt8Buffer tokensBuf);
        Span<uint> tokens = tokensBuf;
#else
        Span<uint> tokens = stackalloc uint[8];
#endif
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                tokens[0] = (byte)packed;
                tokens[1] = (byte)(packed >> 8);
                tokens[2] = (byte)(packed >> 16);
                tokens[3] = (byte)(packed >> 24);
                tokens[4] = (byte)(packed >> 32);
                tokens[5] = (byte)(packed >> 40);
                tokens[6] = (byte)(packed >> 48);
                tokens[7] = (byte)(packed >> 56);
                goto HaveTokens;
            }
        }
        for (var child = 0; child < 8; child++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[child]))
                return false;
        }

    HaveTokens:
        var half = 1 << (level - 1);
        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);

            if ((uniformMask & (1 << child)) != 0)
            {
                FillRegion(destination, sideLength, childBase, half, tokens[child]);
                continue;
            }

            uint distance = tokens[child];
            if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                !TryDecodeNode(
                    body,
                    nodeOffset - (int)distance,
                    level - 1,
                    sideLength,
                    childBase,
                    in strides,
                    destination))
            {
                return false;
            }
        }

        return true;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static bool TryDecodeMortonNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        Span<uint> destination)
    {
        if (level <= 0 || nodeOffset < HeaderSize || nodeOffset >= body.Length)
            return false;
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        var cursor = nodeOffset;
        var uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);

        if (level == 1)
        {
            if (uniformMask != byte.MaxValue) return false;
            ref uint dstRef = ref MemoryMarshal.GetReference(destination);
            if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                if ((packed & 0x8080808080808080UL) == 0)
                {
#if NET10_0_OR_GREATER
                    if (Avx2.IsSupported)
                    {
                        var wire = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(packed).AsByte()).AsUInt32();
                        var perm = Avx2.PermuteVar8x32(wire, Vector256.Create(0u, 4u, 2u, 6u, 1u, 5u, 3u, 7u));
                        perm.StoreUnsafe(ref dstRef);
                        return true;
                    }
#endif
                    dstRef = (byte)packed;
                    Unsafe.Add(ref dstRef, 1) = (byte)(packed >> 32);
                    Unsafe.Add(ref dstRef, 2) = (byte)(packed >> 16);
                    Unsafe.Add(ref dstRef, 3) = (byte)(packed >> 48);
                    Unsafe.Add(ref dstRef, 4) = (byte)(packed >> 8);
                    Unsafe.Add(ref dstRef, 5) = (byte)(packed >> 40);
                    Unsafe.Add(ref dstRef, 6) = (byte)(packed >> 24);
                    Unsafe.Add(ref dstRef, 7) = (byte)(packed >> 56);
                    return true;
                }
            }
            if (!TryReadVarUInt(body, ref cursor, out var t0) || !TryReadVarUInt(body, ref cursor, out var t1) ||
                !TryReadVarUInt(body, ref cursor, out var t2) || !TryReadVarUInt(body, ref cursor, out var t3) ||
                !TryReadVarUInt(body, ref cursor, out var t4) || !TryReadVarUInt(body, ref cursor, out var t5) ||
                !TryReadVarUInt(body, ref cursor, out var t6) || !TryReadVarUInt(body, ref cursor, out var t7))
                return false;
            dstRef = t0;
            Unsafe.Add(ref dstRef, 1) = t4;
            Unsafe.Add(ref dstRef, 2) = t2;
            Unsafe.Add(ref dstRef, 3) = t6;
            Unsafe.Add(ref dstRef, 4) = t1;
            Unsafe.Add(ref dstRef, 5) = t5;
            Unsafe.Add(ref dstRef, 6) = t3;
            Unsafe.Add(ref dstRef, 7) = t7;
            return true;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out UInt8Buffer tokensBuf);
        Span<uint> tokens = tokensBuf;
#else
        Span<uint> tokens = stackalloc uint[8];
#endif
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                tokens[0] = (byte)packed;
                tokens[1] = (byte)(packed >> 8);
                tokens[2] = (byte)(packed >> 16);
                tokens[3] = (byte)(packed >> 24);
                tokens[4] = (byte)(packed >> 32);
                tokens[5] = (byte)(packed >> 40);
                tokens[6] = (byte)(packed >> 48);
                tokens[7] = (byte)(packed >> 56);
                goto HaveMortonTokens;
            }
        }
        for (var child = 0; child < 8; child++)
            if (!TryReadVarUInt(body, ref cursor, out tokens[child])) return false;

    HaveMortonTokens:
        var childCount = destination.Length >> 3;
        // Write forward through the destination. Every octant is a contiguous Morton interval.
        for (var morton = 0; morton < 8; morton++)
        {
            var child = MortonChild(morton);
            var output = destination.Slice(morton * childCount, childCount);
            if ((uniformMask & (1 << child)) != 0)
                output.Fill(tokens[child]);
            else
            {
                var distance = tokens[child];
                if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                    !TryDecodeMortonNode(body, nodeOffset - (int)distance, level - 1, output))
                    return false;
            }
        }
        return true;
    }

    private static void FillRegion(
        Span<uint> destination,
        int sideLength,
        int baseIndex,
        int size,
        uint value)
    {
        if (size == 2 && BitConverter.IsLittleEndian)
        {
            ulong pair = (ulong)value | ((ulong)value << 32);
            ref uint dstRef = ref MemoryMarshal.GetReference(destination);
            int planeStride = sideLength * sideLength;
            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex)), pair);
            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sideLength))), pair);
            int p1 = baseIndex + planeStride;
            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)p1)), pair);
            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref dstRef, (nuint)(uint)(p1 + sideLength))), pair);
            return;
        }
        if (size == 1)
        {
            destination[baseIndex] = value;
            return;
        }
        // A cube spans the same physical rows under every axis permutation.
        var pStride = sideLength * sideLength;
        for (var offsetX = 0; offsetX < size; offsetX++)
        {
            var plane = baseIndex + offsetX * pStride;
            for (var offsetY = 0; offsetY < size; offsetY++)
            {
                var start = plane + offsetY * sideLength;
                destination.Slice(start, size).Fill(value);
            }
        }
    }

    internal static bool TryReadVarUInt(
        ReadOnlySpan<byte> data,
        ref int offset,
        out uint value)
    {
        value = default;
        var start = offset;
        var shift = 0;

        while (shift <= 28)
        {
            if ((uint)offset >= (uint)data.Length)
                return false;

            var current = data[offset++];
            if (shift == 28 && (current & 0xf0) != 0)
                return false;

            value |= (uint)(current & 0x7f) << shift;
            if ((current & 0x80) == 0)
            {
                // Reject overlong encodings so the byte representation is deterministic.
                return offset - start == 1 || (current & 0x7f) != 0;
            }

            shift += 7;
        }

        return false;
    }

#if NET10_0_OR_GREATER
    [InlineArray(8)]
    internal struct UInt8Buffer
    {
        private uint _e0;
    }

    [InlineArray(8)]
    private struct SubtreeResult8
    {
        private SubtreeResult _e0;
    }
#endif

    private readonly struct SubtreeResult
    {
        private SubtreeResult(bool isUniform, uint value, int nodeOffset)
        {
            IsUniform = isUniform;
            Value = value;
            NodeOffset = nodeOffset;
        }

        internal bool IsUniform { get; }
        internal uint Value { get; }
        internal int NodeOffset { get; }

        internal static SubtreeResult Uniform(uint value) => new(true, value, default);
        internal static SubtreeResult Node(int offset) => new(false, default, offset);
    }

    private readonly struct BuildPlan
    {
        private BuildPlan(int encodedLength, StorageKind storageKind, uint uniformValue)
        {
            EncodedLength = encodedLength;
            StorageKind = storageKind;
            UniformValue = uniformValue;
        }

        internal int EncodedLength { get; }
        internal StorageKind StorageKind { get; }
        internal uint UniformValue { get; }

        internal static BuildPlan Uniform(int encodedLength, uint value) =>
            new(encodedLength, StorageKind.Uniform, value);

        internal static BuildPlan Tree(int encodedLength) =>
            new(encodedLength, StorageKind.Tree, default);

        internal static BuildPlan Dense(int encodedLength) =>
            new(encodedLength, StorageKind.Dense, default);
    }

    private ref struct OctreeWriter
    {
        private readonly Span<byte> _destination;
        private readonly bool _measureOnly;
        private readonly int _limit;

        internal OctreeWriter(Span<byte> destination, bool measureOnly, int limit = int.MaxValue)
        {
            _destination = destination;
            _measureOnly = measureOnly;
            _limit = measureOnly ? limit : destination.Length;
            Position = HeaderSize;
        }

        internal OctreeWriter(Span<byte> destination, int startPosition, int limit)
        {
            _destination = destination;
            _measureOnly = false;
            _limit = limit;
            Position = startPosition;
        }

        internal int Position { get; private set; }

        internal void Rewind(int position) => Position = position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteBytes(ReadOnlySpan<byte> bytes)
        {
            int pos = Position;
            int len = bytes.Length;
            if ((long)pos + len > _limit)
                return false;
            if (!_measureOnly && len > 0)
                bytes.CopyTo(_destination.Slice(pos, len));
            Position = pos + len;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteByte(byte value)
        {
            int pos = Position;
            if ((uint)pos >= (uint)_limit)
                return false;
            if (!_measureOnly)
                Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos) = value;
            Position = pos + 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteSingleByteNodePacked(byte uniformMask, ulong packed)
        {
            int pos = Position;
            if ((uint)pos + 9u > (uint)_limit)
                return false;
            if (!_measureOnly)
            {
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                dst = uniformMask;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), packed);
            }
            Position = pos + 9;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteSingleByteNode(byte uniformMask,
            uint t0, uint t1, uint t2, uint t3, uint t4, uint t5, uint t6, uint t7)
        {
            int pos = Position;
            if ((uint)pos + 9u > (uint)_limit)
                return false;
            if (!_measureOnly)
            {
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                dst = uniformMask;
                ulong packed = (ulong)t0 | ((ulong)t1 << 8) | ((ulong)t2 << 16) | ((ulong)t3 << 24) |
                               ((ulong)t4 << 32) | ((ulong)t5 << 40) | ((ulong)t6 << 48) | ((ulong)t7 << 56);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), packed);
            }
            Position = pos + 9;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteVarUInt(uint value)
        {
            int pos = Position;
            if (value < 0x80u)
            {
                if ((uint)pos >= (uint)_limit) return false;
                if (!_measureOnly)
                    Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos) = (byte)value;
                Position = pos + 1;
                return true;
            }
            if (value < 0x4000u)
            {
                if ((long)pos + 2L > _limit) return false;
                if (!_measureOnly)
                {
                    ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                    dst = (byte)(value | 0x80u);
                    Unsafe.Add(ref dst, 1) = (byte)(value >> 7);
                }
                Position = pos + 2;
                return true;
            }
            return WriteVarUIntWide(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WriteVarUIntWide(uint value)
        {
            while (value >= 0x80)
            {
                if (!WriteByte((byte)(value | 0x80)))
                    return false;
                value >>= 7;
            }
            return WriteByte((byte)value);
        }
    }
}

internal enum StorageKind : byte
{
    Tree = 0,
    Uniform = 1,
    Dense = 2
}
