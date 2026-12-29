using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

internal static class Tree64LookupTables
{
    // Maps Tree64 slot index b = (cx<<4)|(cy<<2)|cz (0..63) to 6-bit Morton index (cz1 cy1 cx1 cz0 cy0 cx0) within a 4x4x4 block (ALG-08).
    internal static ReadOnlySpan<byte> Tree64ToMorton64 =>
    [
        0,  4, 32, 36,  2,  6, 34, 38, 16, 20, 48, 52, 18, 22, 50, 54,
        1,  5, 33, 37,  3,  7, 35, 39, 17, 21, 49, 53, 19, 23, 51, 55,
        8, 12, 40, 44, 10, 14, 42, 46, 24, 28, 56, 60, 26, 30, 58, 62,
        9, 13, 41, 45, 11, 15, 43, 47, 25, 29, 57, 61, 27, 31, 59, 63
    ];

    // Odd-depth 2x2x2 active slot indices in Tree64 order (cx, cy, cz in 0..1):
    // slot b -> Morton index (cz<<2)|(cy<<1)|cx.
    internal static ReadOnlySpan<byte> OddRootSlots => [0, 1, 4, 5, 16, 17, 20, 21];
    internal static ReadOnlySpan<byte> OddRootMorton => [0, 4, 2, 6, 1, 5, 3, 7];
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateShellConnectivity(Tree64ShellConnectivity connectivity)
    {
        if ((uint)connectivity > (uint)Tree64ShellConnectivity.TwentySixConnected)
            throw new ArgumentOutOfRangeException(nameof(connectivity), connectivity, "Unsupported shell connectivity.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetMaximumWordCount(int levels) => GetMaximumSize(levels) >> 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int InitialNodeCapacity(int levels) => levels switch
    {
        <= 3 => 16,
        4 => 128,
        5 => 512,
        6 => 4096,
        _ => 16384
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int InitialValueCapacity(int levels) => levels switch
    {
        <= 3 => 64,
        4 => 2048,
        5 => 16384,
        6 => 131072,
        _ => 262144
    };

    // -------------------------------------------------------------------------
    // Pass 1: Direct SIMD Full-density Dense -> Tree64 (direct buffer & owned)
    // -------------------------------------------------------------------------

    internal static unsafe byte[] BuildFromDenseOwnedFast(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
    {
        VoxelType<T>.Validate();
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), "Dense builds require levels in 0..9.");
        DenseVoxel.Validate(layout);
        if (minLeafLevel < 0 || minLeafLevel > levels)
            throw new ArgumentOutOfRangeException(nameof(minLeafLevel));

        int expectedCount = 1 << (levels * 3);
        if (source.Length != expectedCount)
            throw new ArgumentException($"Expected {expectedCount} values for levels={levels}.", nameof(source));

        if (levels == 0)
            return BuildUniformOwned(source[0], 0);

        int rootShift = Tree64Codec.RootShift(levels);
        int stopShift = minLeafLevel <= 1 ? 0 : Math.Min(rootShift, minLeafLevel & ~1);
        if (stopShift > 0)
        {
            int effLevels = levels - stopShift;
            var lodScratch = new TopDownScratch(InitialNodeCapacity(effLevels), InitialValueCapacity(effLevels));
            try
            {
                var root = BuildDenseCoarseLodRoot(source, levels, layout, stopShift, ref lodScratch);
                return FinalizeOwned(ref lodScratch, levels, in root);
            }
            finally
            {
                lodScratch.Dispose();
            }
        }

        if (ShouldUseParallel(levels))
        {
            ExecuteDenseFullParallel(source, levels, layout, Span<byte>.Empty, out _, out var owned, allocateOwned: true);
            return owned!;
        }

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildDenseFullRoot(source, levels, layout, ref scratch);
            return FinalizeOwned(ref scratch, levels, in root);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    internal static unsafe bool TryBuildFromDense(
        ReadOnlySpan<T> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
    {
        VoxelType<T>.Validate();
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), "Dense builds require levels in 0..9.");
        DenseVoxel.Validate(layout);
        if (minLeafLevel < 0 || minLeafLevel > levels)
            throw new ArgumentOutOfRangeException(nameof(minLeafLevel));

        int expectedCount = 1 << (levels * 3);
        if (source.Length != expectedCount)
            throw new ArgumentException($"Expected {expectedCount} values for levels={levels}.", nameof(source));
        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source values.", nameof(destination));

        if (levels == 0)
            return TryBuildUniform(source[0], 0, destination, out bytesWritten);

        int rootShift = Tree64Codec.RootShift(levels);
        int stopShift = minLeafLevel <= 1 ? 0 : Math.Min(rootShift, minLeafLevel & ~1);
        if (stopShift > 0)
        {
            int effLevels = levels - stopShift;
            var lodScratch = new TopDownScratch(InitialNodeCapacity(effLevels), InitialValueCapacity(effLevels));
            try
            {
                var root = BuildDenseCoarseLodRoot(source, levels, layout, stopShift, ref lodScratch);
                return FinalizeTry(ref lodScratch, levels, in root, destination, out bytesWritten);
            }
            finally
            {
                lodScratch.Dispose();
            }
        }

        if (ShouldUseParallel(levels))
            return ExecuteDenseFullParallel(source, levels, layout, destination, out bytesWritten, out _, allocateOwned: false);

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildDenseFullRoot(source, levels, layout, ref scratch);
            return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static byte[] FinalizeOwned(ref TopDownScratch scratch, int levels, in SubtreeOutcome root)
    {
        if (root.Kind == SubtreeKind.Empty)
            return BuildUniformOwned(default, levels);
        if (root.Kind == SubtreeKind.Uniform)
            return BuildUniformOwned(root.UniformValue, levels);

        scratch.Nodes[0] = root.Node;
        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
        {
            TrySerializeNodesAndValuesV2(
                scratch.Nodes.AsSpan(0, scratch.NodeCount),
                scratch.Values.AsSpan(0, scratch.ValueCount),
                levels, Span<byte>.Empty, out _, out byte[]? ownedV2, allocateOwned: true);
            return ownedV2!;
        }

        int totalBytes = ComputeTreeByteLength(scratch.NodeCount, scratch.ValueCount, out int valuesOffset);
#if NET10_0_OR_GREATER
        var encoded = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
        var encoded = new byte[totalBytes];
#endif
        SerializeScratch(ref scratch, levels, valuesOffset, encoded);
        return encoded;
    }

    private static bool FinalizeTry(
        ref TopDownScratch scratch,
        int levels,
        in SubtreeOutcome root,
        Span<byte> destination,
        out int bytesWritten)
    {
        if (root.Kind == SubtreeKind.Empty)
            return TryBuildUniform(default, levels, destination, out bytesWritten);
        if (root.Kind == SubtreeKind.Uniform)
            return TryBuildUniform(root.UniformValue, levels, destination, out bytesWritten);

        scratch.Nodes[0] = root.Node;
        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
        {
            return TrySerializeNodesAndValuesV2(
                scratch.Nodes.AsSpan(0, scratch.NodeCount),
                scratch.Values.AsSpan(0, scratch.ValueCount),
                levels, destination, out bytesWritten, out _, allocateOwned: false);
        }

        int totalBytes = ComputeTreeByteLength(scratch.NodeCount, scratch.ValueCount, out int valuesOffset);
        if (destination.Length < totalBytes)
        {
            bytesWritten = 0;
            return false;
        }
        SerializeScratch(ref scratch, levels, valuesOffset, destination.Slice(0, totalBytes));
        bytesWritten = totalBytes;
        return true;
    }

    private static SubtreeOutcome BuildDenseFullRoot(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        ref TopDownScratch scratch)
    {
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        int side = 1 << levels;

        if (levels == 1)
            return BuildDenseLevel1(ref srcRef, layout, ref scratch);

        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);

        if (layout == DenseVoxelLayout.Linear)
        {
            return BuildLinearXyzNode(ref srcRef, 0, side, side * side, rootShift, rootMask, ref scratch);
        }

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            int brickSide = side >> 2;
            return BuildBrick4x4x4Node(ref srcRef, 0, 0, 0, brickSide, brickSide * brickSide, rootShift, rootMask, ref scratch);
        }

        if (layout == DenseVoxelLayout.Morton)
        {
            return BuildMortonNode(ref srcRef, 0, rootShift, rootMask, ref scratch);
        }

        var strides = new LinearStrides(layout, side);
        return BuildStridedNode(ref srcRef, 0, in strides, rootShift, rootMask, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildDenseCoarseLodRoot(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        int stopShift,
        ref TopDownScratch scratch)
    {
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        int side = 1 << levels;
        int rootShift = Tree64Codec.RootShift(levels);
        int effShift = rootShift - stopShift;
        ulong rootMask = Tree64Codec.RootActiveMask(levels);

        if (layout == DenseVoxelLayout.Morton)
        {
            int strideShift = stopShift * 3;
            return BuildMortonCoarseNode(ref srcRef, 0, effShift, rootMask, strideShift, ref scratch);
        }

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            return BuildBrick4x4x4CoarseNode(ref srcRef, 0, 0, 0, side, effShift, rootMask, stopShift, ref scratch);
        }

        var baseStrides = new LinearStrides(layout, side);
        int sx = baseStrides.X << stopShift;
        int sy = baseStrides.Y << stopShift;
        int sz = baseStrides.Z << stopShift;
        return BuildStridedCoarseNode(ref srcRef, 0, sx, sy, sz, effShift, rootMask, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildStridedCoarseNode(
        ref T srcRef,
        int baseOffset,
        int sx,
        int sy,
        int sz,
        int effShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (effShift == 0)
        {
            if (activeMask == Tree64Codec.FullActiveMask)
            {
                Span<T> buf = stackalloc T[64];
                T first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
                bool allSame = true;
                ulong leafMask = 0UL;
                int nonZero = 0;
                int b = 0;
                for (int x = 0; x < 4; x++)
                {
                    int ox = baseOffset + x * sx;
                    for (int y = 0; y < 4; y++)
                    {
                        int oxy = ox + y * sy;
                        for (int z = 0; z < 4; z++, b++)
                        {
                            T v = Unsafe.Add(ref srcRef, (nuint)(uint)(oxy + z * sz));
                            if (!AreEqual(in v, in first)) allSame = false;
                            if (!IsZero(in v)) { leafMask |= 1UL << b; buf[nonZero++] = v; }
                        }
                    }
                }
                if (leafMask == 0UL) return SubtreeOutcome.Empty;
                if (allSame) return SubtreeOutcome.Uniform(first);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, scratch.AppendValues(buf.Slice(0, nonZero))));
            }

            Span<T> oddBuf = stackalloc T[8];
            var slots = Tree64LookupTables.OddRootSlots;
            T firstOdd = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
            bool allSameOdd = true;
            ulong oddLeafMask = 0UL;
            int oddNonZero = 0;
            for (int i = 0; i < 8; i++)
            {
                int b = slots[i];
                int off = baseOffset + ((b >> 4) & 3) * sx + ((b >> 2) & 3) * sy + (b & 3) * sz;
                T v = Unsafe.Add(ref srcRef, (nuint)(uint)off);
                if (!AreEqual(in v, in firstOdd)) allSameOdd = false;
                if (!IsZero(in v)) { oddLeafMask |= 1UL << b; oddBuf[oddNonZero++] = v; }
            }
            if (oddLeafMask == 0UL) return SubtreeOutcome.Empty;
            if (allSameOdd) return SubtreeOutcome.Uniform(firstOdd);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, oddLeafMask, 0u, scratch.AppendValues(oddBuf.Slice(0, oddNonZero))));
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMaskNode = 0UL;
        int stepX = sx << effShift;
        int stepY = sy << effShift;
        int stepZ = sz << effShift;
        int nextShift = effShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int ox = baseOffset + cx * stepX;
                for (int cy = 0; cy < 4; cy++)
                {
                    int oxy = ox + cy * stepY;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        var outcome = BuildStridedCoarseNode(ref srcRef, oxy + cz * stepZ, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, ref scratch);
                        if (outcome.Kind == SubtreeKind.Node) { subMask |= 1UL << b; readyChildren[readyChildCount++] = outcome.Node; }
                        else if (outcome.Kind == SubtreeKind.Uniform) { leafMaskNode |= 1UL << b; leafValues[b] = outcome.UniformValue; }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int off = baseOffset + ((b >> 4) & 3) * stepX + ((b >> 2) & 3) * stepY + (b & 3) * stepZ;
                var outcome = BuildStridedCoarseNode(ref srcRef, off, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, ref scratch);
                if (outcome.Kind == SubtreeKind.Node) { subMask |= 1UL << b; readyChildren[readyChildCount++] = outcome.Node; }
                else if (outcome.Kind == SubtreeKind.Uniform) { leafMaskNode |= 1UL << b; leafValues[b] = outcome.UniformValue; }
            }
        }

        return FinalizeInternalNode(subMask, leafMaskNode, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildMortonCoarseNode(
        ref T srcRef,
        int mortonBase,
        int effShift,
        ulong activeMask,
        int strideShift,
        ref TopDownScratch scratch)
    {
        if (effShift == 0)
        {
            if (activeMask == Tree64Codec.FullActiveMask)
            {
                Span<T> buf = stackalloc T[64];
                var t2m = Tree64LookupTables.Tree64ToMorton64;
                T first = Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
                bool allSame = true;
                ulong leafMask = 0UL;
                int nonZero = 0;
                for (int b = 0; b < 64; b++)
                {
                    T v = Unsafe.Add(ref srcRef, (nuint)(uint)(mortonBase + ((int)t2m[b] << strideShift)));
                    if (!AreEqual(in v, in first)) allSame = false;
                    if (!IsZero(in v)) { leafMask |= 1UL << b; buf[nonZero++] = v; }
                }
                if (leafMask == 0UL) return SubtreeOutcome.Empty;
                if (allSame) return SubtreeOutcome.Uniform(first);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, scratch.AppendValues(buf.Slice(0, nonZero))));
            }

            Span<T> oddBuf = stackalloc T[8];
            var slots = Tree64LookupTables.OddRootSlots;
            var oddM = Tree64LookupTables.OddRootMorton;
            T firstOdd = Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
            bool allSameOdd = true;
            ulong oddLeafMask = 0UL;
            int oddNonZero = 0;
            for (int i = 0; i < 8; i++)
            {
                T v = Unsafe.Add(ref srcRef, (nuint)(uint)(mortonBase + ((int)oddM[i] << strideShift)));
                if (!AreEqual(in v, in firstOdd)) allSameOdd = false;
                if (!IsZero(in v)) { oddLeafMask |= 1UL << slots[i]; oddBuf[oddNonZero++] = v; }
            }
            if (oddLeafMask == 0UL) return SubtreeOutcome.Empty;
            if (allSameOdd) return SubtreeOutcome.Uniform(firstOdd);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, oddLeafMask, 0u, scratch.AppendValues(oddBuf.Slice(0, oddNonZero))));
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMaskNode = 0UL;
        int subVoxelShift = effShift * 3 + strideShift;
        int nextShift = effShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            var t2m = Tree64LookupTables.Tree64ToMorton64;
            for (int b = 0; b < 64; b++)
            {
                int childMorton = mortonBase + ((int)t2m[b] << subVoxelShift);
                var outcome = BuildMortonCoarseNode(ref srcRef, childMorton, nextShift, Tree64Codec.FullActiveMask, strideShift, ref scratch);
                if (outcome.Kind == SubtreeKind.Node) { subMask |= 1UL << b; readyChildren[readyChildCount++] = outcome.Node; }
                else if (outcome.Kind == SubtreeKind.Uniform) { leafMaskNode |= 1UL << b; leafValues[b] = outcome.UniformValue; }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            var oddMorton = Tree64LookupTables.OddRootMorton;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int childMorton = mortonBase + ((int)oddMorton[i] << subVoxelShift);
                var outcome = BuildMortonCoarseNode(ref srcRef, childMorton, nextShift, Tree64Codec.FullActiveMask, strideShift, ref scratch);
                if (outcome.Kind == SubtreeKind.Node) { subMask |= 1UL << b; readyChildren[readyChildCount++] = outcome.Node; }
                else if (outcome.Kind == SubtreeKind.Uniform) { leafMaskNode |= 1UL << b; leafValues[b] = outcome.UniformValue; }
            }
        }

        return FinalizeInternalNode(subMask, leafMaskNode, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildDenseLevel1(ref T srcRef, DenseVoxelLayout layout, ref TopDownScratch scratch)
    {
        Span<T> vals = stackalloc T[8];
        if (layout == DenseVoxelLayout.Linear || layout == DenseVoxelLayout.Brick4x4x4)
        {
            for (int i = 0; i < 8; i++) vals[i] = Unsafe.Add(ref srcRef, (nuint)i);
        }
        else if (layout == DenseVoxelLayout.Morton)
        {
            var m = Tree64LookupTables.OddRootMorton;
            for (int i = 0; i < 8; i++) vals[i] = Unsafe.Add(ref srcRef, (nuint)m[i]);
        }
        else
        {
            var strides = new LinearStrides(layout, 2);
            for (int i = 0; i < 8; i++)
                vals[i] = Unsafe.Add(ref srcRef, (nuint)strides.Index(i >> 2, (i >> 1) & 1, i & 1));
        }

        var slots = Tree64LookupTables.OddRootSlots;
        ulong leafMask = 0;
        T first = vals[0];
        bool allSame = true;
        int nonZeroCount = 0;
        for (int i = 0; i < 8; i++)
        {
            T v = vals[i];
            if (!AreEqual(in v, in first)) allSame = false;
            if (!IsZero(in v))
            {
                leafMask |= 1UL << slots[i];
                nonZeroCount++;
            }
        }
        if (leafMask == 0) return SubtreeOutcome.Empty;
        if (allSame) return SubtreeOutcome.Uniform(first);

        ref T dst = ref scratch.ReserveValues(nonZeroCount, out uint firstValIdx);
        nuint outIdx = 0;
        for (int i = 0; i < 8; i++)
        {
            if (!IsZero(in vals[i]))
                Unsafe.Add(ref dst, outIdx++) = vals[i];
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildLinearXyzNode(
        ref T srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        int childShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildLinearXyzLeaf4(ref srcRef, baseOffset, rowStride, planeStride, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0;
        ulong leafMask = 0;

        int stepX = planeStride << childShift;
        int stepY = rowStride << childShift;
        int stepZ = 1 << childShift;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int ox = baseOffset + cx * stepX;
                for (int cy = 0; cy < 4; cy++)
                {
                    int oxy = ox + cy * stepY;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        var outcome = nextShift == 0
                            ? BuildLinearXyzLeaf4(ref srcRef, oxy + cz * stepZ, rowStride, planeStride, ref scratch)
                            : BuildLinearXyzNode(ref srcRef, oxy + cz * stepZ, rowStride, planeStride, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                        if (outcome.Kind == SubtreeKind.Node)
                        {
                            subMask |= 1UL << b;
                            readyChildren[readyChildCount++] = outcome.Node;
                        }
                        else if (outcome.Kind == SubtreeKind.Uniform)
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = outcome.UniformValue;
                        }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int cx = (b >> 4) & 3;
                int cy = (b >> 2) & 3;
                int cz = b & 3;
                int off = baseOffset + cx * stepX + cy * stepY + cz * stepZ;

                var outcome = nextShift == 0
                    ? BuildLinearXyzLeaf4(ref srcRef, off, rowStride, planeStride, ref scratch)
                    : BuildLinearXyzNode(ref srcRef, off, rowStride, planeStride, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome FinalizeInternalNode(
        ulong subMask,
        ulong leafMask,
        ulong activeMask,
        ReadOnlySpan<Tree64Node> readyChildren,
        ReadOnlySpan<T> leafValues,
        ref TopDownScratch scratch)
    {
        if (subMask == 0UL)
        {
            if (leafMask == 0UL)
                return SubtreeOutcome.Empty;

            if (leafMask == activeMask)
            {
                int firstBit = Tree64BitOps.TrailingZeroCount(leafMask);
                T firstVal = leafValues[firstBit];
                ulong rest = leafMask & (leafMask - 1UL);
                bool allSame = true;
                while (rest != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rest);
                    if (!AreEqual(in leafValues[b], in firstVal))
                    {
                        allSame = false;
                        break;
                    }
                    rest &= rest - 1UL;
                }
                if (allSame)
                    return SubtreeOutcome.Uniform(firstVal);
            }
        }

        uint firstChildIdx = readyChildren.Length > 0
            ? scratch.AppendChildren(readyChildren)
            : 0u;

        uint firstValueIdx = 0u;
        if (leafMask != 0UL)
        {
            int count = Tree64BitOps.PopCount(leafMask);
            ref T dst = ref scratch.ReserveValues(count, out firstValueIdx);
            nuint outIdx = 0;
            ulong rem = leafMask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                Unsafe.Add(ref dst, outIdx++) = leafValues[b];
                rem &= rem - 1UL;
            }
        }

        return SubtreeOutcome.FromNode(new Tree64Node(subMask, leafMask, firstChildIdx, firstValueIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome BuildLinearXyzLeaf4(
        ref T srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
#if NET10_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated)
        {
            if (Unsafe.SizeOf<T>() == 4)
                return BuildLinearXyzLeaf4UInt32(ref Unsafe.As<T, uint>(ref srcRef), baseOffset, rowStride, planeStride, ref scratch);
            if (Unsafe.SizeOf<T>() == 1)
                return BuildLinearXyzLeaf4Byte(ref Unsafe.As<T, byte>(ref srcRef), baseOffset, rowStride, planeStride, ref scratch);
            if (Unsafe.SizeOf<T>() == 2)
                return BuildLinearXyzLeaf4UInt16(ref Unsafe.As<T, ushort>(ref srcRef), baseOffset, rowStride, planeStride, ref scratch);
            if (Unsafe.SizeOf<T>() == 8 && Vector256.IsHardwareAccelerated)
                return BuildLinearXyzLeaf4UInt64(ref Unsafe.As<T, ulong>(ref srcRef), baseOffset, rowStride, planeStride, ref scratch);
        }
#endif
        return BuildLinearXyzLeaf4Scalar(ref srcRef, baseOffset, rowStride, planeStride, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    private static SubtreeOutcome BuildLinearXyzLeaf4UInt32(
        ref uint srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
        uint first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        Vector128<uint> vZero = Vector128<uint>.Zero;
        Vector128<uint> vFirst = Vector128.Create(first);
        Vector128<uint> diff = Vector128<uint>.Zero;
        ulong zeroMask = 0UL;

        nuint rStride = (nuint)(uint)rowStride;
        nuint rStride2 = rStride + rStride;
        nuint rStride3 = rStride2 + rStride;
        nuint pStride = (nuint)(uint)planeStride;
        nuint px = (nuint)(uint)baseOffset;

        for (int x = 0; x < 4; x++, px += pStride)
        {
            Vector128<uint> r0 = Vector128.LoadUnsafe(ref srcRef, px);
            Vector128<uint> r1 = Vector128.LoadUnsafe(ref srcRef, px + rStride);
            Vector128<uint> r2 = Vector128.LoadUnsafe(ref srcRef, px + rStride2);
            Vector128<uint> r3 = Vector128.LoadUnsafe(ref srcRef, px + rStride3);

            uint m0 = Vector128.Equals(r0, vZero).ExtractMostSignificantBits();
            uint m1 = Vector128.Equals(r1, vZero).ExtractMostSignificantBits();
            uint m2 = Vector128.Equals(r2, vZero).ExtractMostSignificantBits();
            uint m3 = Vector128.Equals(r3, vZero).ExtractMostSignificantBits();
            uint planeZero = m0 | (m1 << 4) | (m2 << 8) | (m3 << 12);
            zeroMask |= (ulong)planeZero << (x << 4);

            diff |= (r0 ^ vFirst) | (r1 ^ vFirst) | (r2 ^ vFirst) | (r3 ^ vFirst);
        }

        ulong leafMask = ~zeroMask;
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;
        if (diff == Vector128<uint>.Zero)
            return SubtreeOutcome.Uniform(Unsafe.As<uint, T>(ref first));

        if (leafMask == ulong.MaxValue)
        {
            ref uint dst = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(64, out uint firstIdxFull));
            px = (nuint)(uint)baseOffset;
            nuint o = 0;
            for (int x = 0; x < 4; x++, px += pStride, o += 16)
            {
                Vector128.LoadUnsafe(ref srcRef, px).StoreUnsafe(ref dst, o);
                Vector128.LoadUnsafe(ref srcRef, px + rStride).StoreUnsafe(ref dst, o + 4);
                Vector128.LoadUnsafe(ref srcRef, px + rStride2).StoreUnsafe(ref dst, o + 8);
                Vector128.LoadUnsafe(ref srcRef, px + rStride3).StoreUnsafe(ref dst, o + 12);
            }
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdxFull));
        }

        int count = BitOperations.PopCount(leafMask);
        if (Avx2.IsSupported)
        {
            ref uint dstRef = ref Unsafe.As<T, uint>(ref scratch.ReserveValuesWithSlack(count, 8, out uint firstIdx));
            ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
            nuint outIdx = 0;
            px = (nuint)(uint)baseOffset;
            ulong m = leafMask;
            for (int x = 0; x < 4 && m != 0UL; x++, px += pStride)
            {
                uint mLo = (uint)m & 0xFFu;
                if (mLo != 0u)
                {
                    Vector256<uint> v01 = Vector256.Create(
                        Vector128.LoadUnsafe(ref srcRef, px),
                        Vector128.LoadUnsafe(ref srcRef, px + rStride));
                    Vector256<int> perm = Avx2.ConvertToVector256Int32(
                        Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)mLo)).AsByte());
                    Avx2.PermuteVar8x32(v01, perm.AsUInt32()).StoreUnsafe(ref dstRef, outIdx);
                    outIdx += (nuint)BitOperations.PopCount(mLo);
                }
                m >>= 8;
                uint mHi = (uint)m & 0xFFu;
                if (mHi != 0u)
                {
                    Vector256<uint> v23 = Vector256.Create(
                        Vector128.LoadUnsafe(ref srcRef, px + rStride2),
                        Vector128.LoadUnsafe(ref srcRef, px + rStride3));
                    Vector256<int> perm = Avx2.ConvertToVector256Int32(
                        Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)mHi)).AsByte());
                    Avx2.PermuteVar8x32(v23, perm.AsUInt32()).StoreUnsafe(ref dstRef, outIdx);
                    outIdx += (nuint)BitOperations.PopCount(mHi);
                }
                m >>= 8;
            }
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdx));
        }

        ref uint dstRefScalar = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(count, out uint firstIdxS));
        nuint outIdxS = 0;
        px = (nuint)(uint)baseOffset;
        for (int x = 0; x < 4; x++, px += pStride)
        {
            uint pm = (uint)(leafMask >> (x << 4)) & 0xFFFFu;
            if (pm == 0u) continue;
            nuint py = px;
            for (int y = 0; y < 4; y++, py += rStride, pm >>= 4)
            {
                uint nib = pm & 0xFu;
                if (nib == 0u) continue;
                if (nib == 0xFu)
                {
                    Vector128.LoadUnsafe(ref srcRef, py).StoreUnsafe(ref dstRefScalar, outIdxS);
                    outIdxS += 4;
                    continue;
                }
                while (nib != 0u)
                {
                    int z = BitOperations.TrailingZeroCount(nib);
                    Unsafe.Add(ref dstRefScalar, outIdxS++) = Unsafe.Add(ref srcRef, py + (nuint)(uint)z);
                    nib &= nib - 1u;
                }
            }
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdxS));
    }

    [SkipLocalsInit]
    private static SubtreeOutcome BuildLinearXyzLeaf4Byte(
        ref byte srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
        byte first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        Vector128<byte> vZero = Vector128<byte>.Zero;
        Vector128<byte> vFirst = Vector128.Create(first);

        nuint rStride = (nuint)(uint)rowStride;
        nuint rStride2 = rStride + rStride;
        nuint rStride3 = rStride2 + rStride;
        nuint pStride = (nuint)(uint)planeStride;
        nuint px = (nuint)(uint)baseOffset;

        Vector128<byte> p0 = LoadBytePlane4x4(ref srcRef, px, rStride, rStride2, rStride3);
        px += pStride;
        Vector128<byte> p1 = LoadBytePlane4x4(ref srcRef, px, rStride, rStride2, rStride3);
        px += pStride;
        Vector128<byte> p2 = LoadBytePlane4x4(ref srcRef, px, rStride, rStride2, rStride3);
        px += pStride;
        Vector128<byte> p3 = LoadBytePlane4x4(ref srcRef, px, rStride, rStride2, rStride3);

        uint zm0 = Vector128.Equals(p0, vZero).ExtractMostSignificantBits();
        uint zm1 = Vector128.Equals(p1, vZero).ExtractMostSignificantBits();
        uint zm2 = Vector128.Equals(p2, vZero).ExtractMostSignificantBits();
        uint zm3 = Vector128.Equals(p3, vZero).ExtractMostSignificantBits();
        ulong leafMask = ~((ulong)zm0 | ((ulong)zm1 << 16) | ((ulong)zm2 << 32) | ((ulong)zm3 << 48));

        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        Vector128<byte> diff = (p0 ^ vFirst) | (p1 ^ vFirst) | (p2 ^ vFirst) | (p3 ^ vFirst);
        if (diff == Vector128<byte>.Zero)
            return SubtreeOutcome.Uniform(Unsafe.As<byte, T>(ref first));

        if (leafMask == ulong.MaxValue)
        {
            ref byte dst = ref Unsafe.As<T, byte>(ref scratch.ReserveValues(64, out uint firstIdxFull));
            p0.StoreUnsafe(ref dst, 0);
            p1.StoreUnsafe(ref dst, 16);
            p2.StoreUnsafe(ref dst, 32);
            p3.StoreUnsafe(ref dst, 48);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdxFull));
        }

        int count = BitOperations.PopCount(leafMask);
        if (Ssse3.IsSupported)
        {
            ref byte dstRef = ref Unsafe.As<T, byte>(ref scratch.ReserveValuesWithSlack(count, 8, out uint firstIdx));
            ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
            nuint outIdx = 0;
            CompactPlane16Byte(p0, (uint)leafMask & 0xFFFFu, ref permRef, ref dstRef, ref outIdx);
            CompactPlane16Byte(p1, (uint)(leafMask >> 16) & 0xFFFFu, ref permRef, ref dstRef, ref outIdx);
            CompactPlane16Byte(p2, (uint)(leafMask >> 32) & 0xFFFFu, ref permRef, ref dstRef, ref outIdx);
            CompactPlane16Byte(p3, (uint)(leafMask >> 48), ref permRef, ref dstRef, ref outIdx);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdx));
        }

        ref byte dstRefS = ref Unsafe.As<T, byte>(ref scratch.ReserveValues(count, out uint firstIdxS));
        nuint outIdxS = 0;
        Span<byte> flat = stackalloc byte[64];
        ref byte flatRef = ref MemoryMarshal.GetReference(flat);
        p0.StoreUnsafe(ref flatRef, 0);
        p1.StoreUnsafe(ref flatRef, 16);
        p2.StoreUnsafe(ref flatRef, 32);
        p3.StoreUnsafe(ref flatRef, 48);

        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = BitOperations.TrailingZeroCount(rem);
            Unsafe.Add(ref dstRefS, outIdxS++) = Unsafe.Add(ref flatRef, (nuint)(uint)b);
            rem &= rem - 1UL;
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdxS));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompactPlane16Byte(Vector128<byte> plane, uint mask16, ref ulong permRef, ref byte dstRef, ref nuint outIdx)
    {
        if (mask16 == 0u) return;
        uint mLo = mask16 & 0xFFu;
        if (mLo != 0u)
        {
            Vector128<byte> perm = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)mLo)).AsByte();
            Vector128<byte> c = Ssse3.Shuffle(plane, perm);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, outIdx), c.AsUInt64().GetElement(0));
            outIdx += (nuint)BitOperations.PopCount(mLo);
        }
        uint mHi = mask16 >> 8;
        if (mHi != 0u)
        {
            Vector128<byte> hi = Vector128.CreateScalarUnsafe(plane.AsUInt64().GetElement(1)).AsByte();
            Vector128<byte> perm = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)mHi)).AsByte();
            Vector128<byte> c = Ssse3.Shuffle(hi, perm);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, outIdx), c.AsUInt64().GetElement(0));
            outIdx += (nuint)BitOperations.PopCount(mHi);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadBytePlane4x4(ref byte srcRef, nuint px, nuint r1, nuint r2, nuint r3)
    {
        uint u0 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, px));
        uint u1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, px + r1));
        uint u2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, px + r2));
        uint u3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, px + r3));
        return Vector128.Create(u0, u1, u2, u3).AsByte();
    }

    [SkipLocalsInit]
    private static SubtreeOutcome BuildLinearXyzLeaf4UInt16(
        ref ushort srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
        ushort first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        Vector128<ushort> vZero = Vector128<ushort>.Zero;
        Vector128<ushort> vFirst = Vector128.Create(first);
        Vector128<ushort> diff = Vector128<ushort>.Zero;
        ulong zeroMask = 0UL;

        nuint rStride = (nuint)(uint)rowStride;
        nuint rStride2 = rStride + rStride;
        nuint rStride3 = rStride2 + rStride;
        nuint pStride = (nuint)(uint)planeStride;
        nuint px = (nuint)(uint)baseOffset;

        for (int x = 0; x < 4; x++, px += pStride)
        {
            ulong w0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px)));
            ulong w1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride)));
            ulong w2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride2)));
            ulong w3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride3)));

            Vector128<ushort> lo = Vector128.Create(w0, w1).AsUInt16();
            Vector128<ushort> hi = Vector128.Create(w2, w3).AsUInt16();

            uint mLo = Vector128.Equals(lo, vZero).ExtractMostSignificantBits();
            uint mHi = Vector128.Equals(hi, vZero).ExtractMostSignificantBits();
            zeroMask |= (ulong)(mLo | (mHi << 8)) << (x << 4);
            diff |= (lo ^ vFirst) | (hi ^ vFirst);
        }

        ulong leafMask = ~zeroMask;
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;
        if (diff == Vector128<ushort>.Zero)
            return SubtreeOutcome.Uniform(Unsafe.As<ushort, T>(ref first));

        if (leafMask == ulong.MaxValue)
        {
            ref ushort dst = ref Unsafe.As<T, ushort>(ref scratch.ReserveValues(64, out uint firstIdxFull));
            px = (nuint)(uint)baseOffset;
            nuint o = 0;
            for (int x = 0; x < 4; x++, px += pStride, o += 16)
            {
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dst, o)),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px))));
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dst, o + 4)),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride))));
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dst, o + 8)),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride2))));
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dst, o + 12)),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, px + rStride3))));
            }
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdxFull));
        }

        int count = BitOperations.PopCount(leafMask);
        ref ushort dstRef = ref Unsafe.As<T, ushort>(ref scratch.ReserveValues(count, out uint firstIdx));
        nuint outIdx = 0;
        px = (nuint)(uint)baseOffset;
        for (int x = 0; x < 4; x++, px += pStride)
        {
            uint pm = (uint)(leafMask >> (x << 4)) & 0xFFFFu;
            if (pm == 0u) continue;
            nuint py = px;
            for (int y = 0; y < 4; y++, py += rStride, pm >>= 4)
            {
                uint nib = pm & 0xFu;
                if (nib == 0u) continue;
                if (nib == 0xFu)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref dstRef, outIdx)),
                        Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref srcRef, py))));
                    outIdx += 4;
                    continue;
                }
                while (nib != 0u)
                {
                    int z = BitOperations.TrailingZeroCount(nib);
                    Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref srcRef, py + (nuint)(uint)z);
                    nib &= nib - 1u;
                }
            }
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdx));
    }

    [SkipLocalsInit]
    private static SubtreeOutcome BuildLinearXyzLeaf4UInt64(
        ref ulong srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
        ulong first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        Vector256<ulong> vZero = Vector256<ulong>.Zero;
        Vector256<ulong> vFirst = Vector256.Create(first);
        Vector256<ulong> diff = Vector256<ulong>.Zero;
        ulong zeroMask = 0UL;

        nuint rStride = (nuint)(uint)rowStride;
        nuint rStride2 = rStride + rStride;
        nuint rStride3 = rStride2 + rStride;
        nuint pStride = (nuint)(uint)planeStride;
        nuint px = (nuint)(uint)baseOffset;

        for (int x = 0; x < 4; x++, px += pStride)
        {
            Vector256<ulong> r0 = Vector256.LoadUnsafe(ref srcRef, px);
            Vector256<ulong> r1 = Vector256.LoadUnsafe(ref srcRef, px + rStride);
            Vector256<ulong> r2 = Vector256.LoadUnsafe(ref srcRef, px + rStride2);
            Vector256<ulong> r3 = Vector256.LoadUnsafe(ref srcRef, px + rStride3);

            uint m0 = Vector256.Equals(r0, vZero).ExtractMostSignificantBits();
            uint m1 = Vector256.Equals(r1, vZero).ExtractMostSignificantBits();
            uint m2 = Vector256.Equals(r2, vZero).ExtractMostSignificantBits();
            uint m3 = Vector256.Equals(r3, vZero).ExtractMostSignificantBits();
            zeroMask |= (ulong)(m0 | (m1 << 4) | (m2 << 8) | (m3 << 12)) << (x << 4);
            diff |= (r0 ^ vFirst) | (r1 ^ vFirst) | (r2 ^ vFirst) | (r3 ^ vFirst);
        }

        ulong leafMask = ~zeroMask;
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;
        if (diff == Vector256<ulong>.Zero)
            return SubtreeOutcome.Uniform(Unsafe.As<ulong, T>(ref first));

        int count = BitOperations.PopCount(leafMask);
        ref ulong dstRef = ref Unsafe.As<T, ulong>(ref scratch.ReserveValues(count, out uint firstIdx));
        nuint outIdx = 0;
        px = (nuint)(uint)baseOffset;
        for (int x = 0; x < 4; x++, px += pStride)
        {
            uint pm = (uint)(leafMask >> (x << 4)) & 0xFFFFu;
            if (pm == 0u) continue;
            nuint py = px;
            for (int y = 0; y < 4; y++, py += rStride, pm >>= 4)
            {
                uint nib = pm & 0xFu;
                if (nib == 0u) continue;
                if (nib == 0xFu)
                {
                    Vector256.LoadUnsafe(ref srcRef, py).StoreUnsafe(ref dstRef, outIdx);
                    outIdx += 4;
                    continue;
                }
                while (nib != 0u)
                {
                    int z = BitOperations.TrailingZeroCount(nib);
                    Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref srcRef, py + (nuint)(uint)z);
                    nib &= nib - 1u;
                }
            }
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstIdx));
    }
#endif

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildLinearXyzLeaf4Scalar(
        ref T srcRef,
        int baseOffset,
        int rowStride,
        int planeStride,
        ref TopDownScratch scratch)
    {
        Span<T> buf = stackalloc T[64];
        T first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        bool allSame = true;
        ulong leafMask = 0UL;
        int nonZero = 0;
        int b = 0;
        for (int x = 0; x < 4; x++)
        {
            int ox = baseOffset + x * planeStride;
            for (int y = 0; y < 4; y++)
            {
                int oxy = ox + y * rowStride;
                for (int z = 0; z < 4; z++, b++)
                {
                    T v = Unsafe.Add(ref srcRef, (nuint)(uint)(oxy + z));
                    if (!AreEqual(in v, in first)) allSame = false;
                    if (!IsZero(in v))
                    {
                        leafMask |= 1UL << b;
                        buf[nonZero++] = v;
                    }
                }
            }
        }
        if (leafMask == 0UL) return SubtreeOutcome.Empty;
        if (allSame) return SubtreeOutcome.Uniform(first);
        uint fvIdx = scratch.AppendValues(buf.Slice(0, nonZero));
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildStridedNode(
        ref T srcRef,
        int baseOffset,
        in LinearStrides strides,
        int childShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildStridedLeaf4(ref srcRef, baseOffset, in strides, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0;
        ulong leafMask = 0;

        int stepX = strides.X << childShift;
        int stepY = strides.Y << childShift;
        int stepZ = strides.Z << childShift;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int ox = baseOffset + cx * stepX;
                for (int cy = 0; cy < 4; cy++)
                {
                    int oxy = ox + cy * stepY;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        var outcome = nextShift == 0
                            ? BuildStridedLeaf4(ref srcRef, oxy + cz * stepZ, in strides, ref scratch)
                            : BuildStridedNode(ref srcRef, oxy + cz * stepZ, in strides, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                        if (outcome.Kind == SubtreeKind.Node)
                        {
                            subMask |= 1UL << b;
                            readyChildren[readyChildCount++] = outcome.Node;
                        }
                        else if (outcome.Kind == SubtreeKind.Uniform)
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = outcome.UniformValue;
                        }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int off = baseOffset + ((b >> 4) & 3) * stepX + ((b >> 2) & 3) * stepY + (b & 3) * stepZ;
                var outcome = nextShift == 0
                    ? BuildStridedLeaf4(ref srcRef, off, in strides, ref scratch)
                    : BuildStridedNode(ref srcRef, off, in strides, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    private static SubtreeOutcome BuildStridedLeaf4UnitXUInt32(
        ref uint srcRef,
        int baseOffset,
        int sy,
        int sz,
        ref TopDownScratch scratch)
    {
        uint first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        Vector128<uint> vFirst = Vector128.Create(first);
        Vector128<uint> diff = Vector128<uint>.Zero;
        nuint uSy = (nuint)(uint)sy;
        nuint uSz = (nuint)(uint)sz;
        nuint uSz2 = uSz + uSz;
        nuint uSz3 = uSz2 + uSz;
        nuint py = (nuint)(uint)baseOffset;

        for (int y = 0; y < 4; y++, py += uSy)
        {
            diff |= (Vector128.LoadUnsafe(ref srcRef, py) ^ vFirst)
                  | (Vector128.LoadUnsafe(ref srcRef, py + uSz) ^ vFirst)
                  | (Vector128.LoadUnsafe(ref srcRef, py + uSz2) ^ vFirst)
                  | (Vector128.LoadUnsafe(ref srcRef, py + uSz3) ^ vFirst);
        }

        if (diff == Vector128<uint>.Zero)
            return first == 0u ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(Unsafe.As<uint, T>(ref first));

        // 4x4 SSE2 transpose of (z=0..3, x=0..3) -> (x=0..3, z=0..3) per y in 0..3 into L1D buf[64]!
        Span<uint> buf = stackalloc uint[64];
        ref uint bufRef = ref MemoryMarshal.GetReference(buf);
        Vector128<uint> vZero = Vector128<uint>.Zero;
        ulong zeroMask = 0UL;
        py = (nuint)(uint)baseOffset;

        for (int y = 0; y < 4; y++, py += uSy)
        {
            Vector128<uint> r0 = Vector128.LoadUnsafe(ref srcRef, py);
            Vector128<uint> r1 = Vector128.LoadUnsafe(ref srcRef, py + uSz);
            Vector128<uint> r2 = Vector128.LoadUnsafe(ref srcRef, py + uSz2);
            Vector128<uint> r3 = Vector128.LoadUnsafe(ref srcRef, py + uSz3);

            Vector128<uint> t0 = Sse2.UnpackLow(r0, r1);
            Vector128<uint> t1 = Sse2.UnpackHigh(r0, r1);
            Vector128<uint> t2 = Sse2.UnpackLow(r2, r3);
            Vector128<uint> t3 = Sse2.UnpackHigh(r2, r3);

            Vector128<uint> x0 = Sse2.UnpackLow(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
            Vector128<uint> x1 = Sse2.UnpackHigh(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
            Vector128<uint> x2 = Sse2.UnpackLow(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();
            Vector128<uint> x3 = Sse2.UnpackHigh(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();

            nuint yOff = (nuint)(uint)(y << 2);
            x0.StoreUnsafe(ref bufRef, yOff);
            x1.StoreUnsafe(ref bufRef, 16 + yOff);
            x2.StoreUnsafe(ref bufRef, 32 + yOff);
            x3.StoreUnsafe(ref bufRef, 48 + yOff);

            int yShift = y << 2;
            ulong z0 = Vector128.Equals(x0, vZero).ExtractMostSignificantBits();
            ulong z1 = Vector128.Equals(x1, vZero).ExtractMostSignificantBits();
            ulong z2 = Vector128.Equals(x2, vZero).ExtractMostSignificantBits();
            ulong z3 = Vector128.Equals(x3, vZero).ExtractMostSignificantBits();
            zeroMask |= (z0 << yShift) | (z1 << (16 + yShift)) | (z2 << (32 + yShift)) | (z3 << (48 + yShift));
        }

        ulong leafMask = ~zeroMask;
        if (leafMask == ulong.MaxValue)
        {
            ref uint fullDst = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(64, out uint fvFull));
            buf.CopyTo(MemoryMarshal.CreateSpan(ref fullDst, 64));
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvFull));
        }

        int count = BitOperations.PopCount(leafMask);
        if (Avx2.IsSupported)
        {
            ref uint dstU = ref Unsafe.As<T, uint>(ref scratch.ReserveValuesWithSlack(count, 8, out uint fvIdxU));
            CompactLeaf64UInt32(leafMask, ref bufRef, ref dstU);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxU));
        }

        ref uint dstS = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(count, out uint fvIdxS));
        nuint outIdx = 0;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = BitOperations.TrailingZeroCount(rem);
            Unsafe.Add(ref dstS, outIdx++) = Unsafe.Add(ref bufRef, (nuint)(uint)b);
            rem &= rem - 1UL;
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxS));
    }
#endif

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildStridedLeaf4(
        ref T srcRef,
        int baseOffset,
        in LinearStrides strides,
        ref TopDownScratch scratch)
    {
#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && strides.X == 1 && Sse2.IsSupported)
            return BuildStridedLeaf4UnitXUInt32(ref Unsafe.As<T, uint>(ref srcRef), baseOffset, strides.Y, strides.Z, ref scratch);
#endif
        Span<T> buf = stackalloc T[64];
        T first = Unsafe.Add(ref srcRef, (nuint)(uint)baseOffset);
        bool allSame = true;
        ulong leafMask = 0UL;
        int nonZero = 0;
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        int b = 0;
        for (int x = 0; x < 4; x++)
        {
            int ox = baseOffset + x * sx;
            for (int y = 0; y < 4; y++)
            {
                int oxy = ox + y * sy;
                for (int z = 0; z < 4; z++, b++)
                {
                    T v = Unsafe.Add(ref srcRef, (nuint)(uint)(oxy + z * sz));
                    if (!AreEqual(in v, in first)) allSame = false;
                    if (!IsZero(in v))
                    {
                        leafMask |= 1UL << b;
                        buf[nonZero++] = v;
                    }
                }
            }
        }
        if (leafMask == 0UL) return SubtreeOutcome.Empty;
        if (allSame) return SubtreeOutcome.Uniform(first);
        uint fvIdx = scratch.AppendValues(buf.Slice(0, nonZero));
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildMortonNode(
        ref T srcRef,
        int mortonBase,
        int childShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildMortonLeaf4(ref srcRef, mortonBase, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0;
        ulong leafMask = 0;

        int subVoxelShift = childShift * 3;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            var t2m = Tree64LookupTables.Tree64ToMorton64;
            for (int b = 0; b < 64; b++)
            {
                int childMorton = mortonBase + ((int)t2m[b] << subVoxelShift);
                var outcome = nextShift == 0
                    ? BuildMortonLeaf4(ref srcRef, childMorton, ref scratch)
                    : BuildMortonNode(ref srcRef, childMorton, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            var oddMorton = Tree64LookupTables.OddRootMorton;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int childMorton = mortonBase + ((int)oddMorton[i] << subVoxelShift);
                var outcome = nextShift == 0
                    ? BuildMortonLeaf4(ref srcRef, childMorton, ref scratch)
                    : BuildMortonNode(ref srcRef, childMorton, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    private static SubtreeOutcome BuildMortonLeaf4UInt32Avx2(
        ref uint uRef,
        ref TopDownScratch scratch)
    {
        uint f = uRef;
        Vector256<uint> vF = Vector256.Create(f);
        Vector256<uint> diff =
            (Vector256.LoadUnsafe(ref uRef, 0) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 8) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 16) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 24) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 32) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 40) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 48) ^ vF) |
            (Vector256.LoadUnsafe(ref uRef, 56) ^ vF);
        if (diff == Vector256<uint>.Zero)
            return f == 0u ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(Unsafe.As<uint, T>(ref f));

        // In-register AVX2 4x4x4 Morton -> Tree64 transpose (SIMD-08):
        // Permute [0,4,2,6, 1,5,3,7] + UnpackLow/High 64-bit + Permute2x128!
        Span<uint> buf = stackalloc uint[64];
        ref uint bufRef = ref MemoryMarshal.GetReference(buf);
        Vector256<uint> pIdx = Vector256.Create(0u, 4u, 2u, 6u, 1u, 5u, 3u, 7u);
        Vector256<uint> vZero = Vector256<uint>.Zero;

        // Pair (m0, m4) -> slots 0..7 (t0) and 16..23 (t2)
        Vector256<uint> a = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 0), pIdx);
        Vector256<uint> b = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 32), pIdx);
        Vector256<uint> y0 = Avx2.UnpackLow(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        Vector256<uint> y1 = Avx2.UnpackHigh(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        Vector256<uint> t0 = Avx2.Permute2x128(y0, y1, 0x20);
        Vector256<uint> t2 = Avx2.Permute2x128(y0, y1, 0x31);
        t0.StoreUnsafe(ref bufRef, 0);
        t2.StoreUnsafe(ref bufRef, 16);
        ulong zeroMask =
            (ulong)Vector256.Equals(t0, vZero).ExtractMostSignificantBits() |
            ((ulong)Vector256.Equals(t2, vZero).ExtractMostSignificantBits() << 16);

        // Pair (m2, m6) -> slots 8..15 (t1) and 24..31 (t3)
        a = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 16), pIdx);
        b = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 48), pIdx);
        y0 = Avx2.UnpackLow(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        y1 = Avx2.UnpackHigh(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        Vector256<uint> t1 = Avx2.Permute2x128(y0, y1, 0x20);
        Vector256<uint> t3 = Avx2.Permute2x128(y0, y1, 0x31);
        t1.StoreUnsafe(ref bufRef, 8);
        t3.StoreUnsafe(ref bufRef, 24);
        zeroMask |=
            ((ulong)Vector256.Equals(t1, vZero).ExtractMostSignificantBits() << 8) |
            ((ulong)Vector256.Equals(t3, vZero).ExtractMostSignificantBits() << 24);

        // Pair (m1, m5) -> slots 32..39 (t4) and 48..55 (t6)
        a = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 8), pIdx);
        b = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 40), pIdx);
        y0 = Avx2.UnpackLow(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        y1 = Avx2.UnpackHigh(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        Vector256<uint> t4 = Avx2.Permute2x128(y0, y1, 0x20);
        Vector256<uint> t6 = Avx2.Permute2x128(y0, y1, 0x31);
        t4.StoreUnsafe(ref bufRef, 32);
        t6.StoreUnsafe(ref bufRef, 48);
        zeroMask |=
            ((ulong)Vector256.Equals(t4, vZero).ExtractMostSignificantBits() << 32) |
            ((ulong)Vector256.Equals(t6, vZero).ExtractMostSignificantBits() << 48);

        // Pair (m3, m7) -> slots 40..47 (t5) and 56..63 (t7)
        a = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 24), pIdx);
        b = Avx2.PermuteVar8x32(Vector256.LoadUnsafe(ref uRef, 56), pIdx);
        y0 = Avx2.UnpackLow(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        y1 = Avx2.UnpackHigh(a.AsUInt64(), b.AsUInt64()).AsUInt32();
        Vector256<uint> t5 = Avx2.Permute2x128(y0, y1, 0x20);
        Vector256<uint> t7 = Avx2.Permute2x128(y0, y1, 0x31);
        t5.StoreUnsafe(ref bufRef, 40);
        t7.StoreUnsafe(ref bufRef, 56);
        zeroMask |=
            ((ulong)Vector256.Equals(t5, vZero).ExtractMostSignificantBits() << 40) |
            ((ulong)Vector256.Equals(t7, vZero).ExtractMostSignificantBits() << 56);

        ulong leafMask = ~zeroMask;
        if (leafMask == ulong.MaxValue)
        {
            ref uint fullDst = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(64, out uint fvFull));
            buf.CopyTo(MemoryMarshal.CreateSpan(ref fullDst, 64));
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvFull));
        }

        int count = BitOperations.PopCount(leafMask);
        ref uint dstU = ref Unsafe.As<T, uint>(ref scratch.ReserveValuesWithSlack(count, 8, out uint fvIdxU));
        CompactLeaf64UInt32(leafMask, ref bufRef, ref dstU);
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxU));
    }
#endif

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildMortonLeaf4(
        ref T srcRef,
        int mortonBase,
        ref TopDownScratch scratch)
    {
        ref T blockRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
        T first = blockRef;

#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported)
            return BuildMortonLeaf4UInt32Avx2(ref Unsafe.As<T, uint>(ref blockRef), ref scratch);

        if (Vector256.IsHardwareAccelerated)
        {
            if (Unsafe.SizeOf<T>() == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref blockRef);
                uint f = Unsafe.As<T, uint>(ref first);
                Vector256<uint> vF = Vector256.Create(f);
                Vector256<uint> diff =
                    (Vector256.LoadUnsafe(ref uRef, 0) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 8) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 16) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 24) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 32) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 40) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 48) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 56) ^ vF);
                if (diff == Vector256<uint>.Zero)
                    return f == 0u ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(first);
            }
            else if (Unsafe.SizeOf<T>() == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref blockRef);
                byte f = Unsafe.As<T, byte>(ref first);
                Vector256<byte> vF = Vector256.Create(f);
                Vector256<byte> diff =
                    (Vector256.LoadUnsafe(ref bRef, 0) ^ vF) |
                    (Vector256.LoadUnsafe(ref bRef, 32) ^ vF);
                if (diff == Vector256<byte>.Zero)
                    return f == 0 ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(first);
            }
            else if (Unsafe.SizeOf<T>() == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref blockRef);
                ushort f = Unsafe.As<T, ushort>(ref first);
                Vector256<ushort> vF = Vector256.Create(f);
                Vector256<ushort> diff =
                    (Vector256.LoadUnsafe(ref sRef, 0) ^ vF) |
                    (Vector256.LoadUnsafe(ref sRef, 16) ^ vF) |
                    (Vector256.LoadUnsafe(ref sRef, 32) ^ vF) |
                    (Vector256.LoadUnsafe(ref sRef, 48) ^ vF);
                if (diff == Vector256<ushort>.Zero)
                    return f == 0 ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(first);
            }
        }
#endif

        Span<T> buf = stackalloc T[64];
        var t2m = Tree64LookupTables.Tree64ToMorton64;
        ulong leafMask = 0UL;
        int nonZero = 0;
        bool allSame = true;
        for (int b = 0; b < 64; b++)
        {
            T v = Unsafe.Add(ref blockRef, (nuint)t2m[b]);
            if (!AreEqual(in v, in first)) allSame = false;
            if (!IsZero(in v))
            {
                leafMask |= 1UL << b;
                buf[nonZero++] = v;
            }
        }
        if (leafMask == 0UL) return SubtreeOutcome.Empty;
        if (allSame) return SubtreeOutcome.Uniform(first);
        uint fvIdx = scratch.AppendValues(buf.Slice(0, nonZero));
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

    // -------------------------------------------------------------------------
    // Shell-only Dense -> Tree64
    // -------------------------------------------------------------------------

    internal static byte[] BuildFromDenseShellOwned(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        BuildFromDenseShellOwnedFast(source, levels, layout, connectivity);

    internal static bool TryBuildFromDenseShell(
        ReadOnlySpan<T> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        TryBuildFromDenseShellFast(source, levels, destination, out bytesWritten, layout, connectivity);

    // -------------------------------------------------------------------------
    // Generic Octree<T> / OctreeSpan<T> -> Tree64<T> (Pass 3 Full & Pass 4 Shell)
    // -------------------------------------------------------------------------

    private static void ValidateGenericOctreeSpan(OctreeSpan<T> source)
    {
        VoxelType<T>.Validate();
        if (!source.IsValid)
            throw new InvalidOperationException("The source octree view is not initialized.");
        if (!source.IsTrusted && !source.IsWellFormed())
            throw new FormatException("The source octree encoding is malformed.");
    }

    internal static byte[] FromOctreeOwned(Octree<T> source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return FromOctreeOwned(source.AsSpan());
    }

    internal static byte[] FromOctreeOwned(OctreeSpan<T> source)
    {
        ValidateGenericOctreeSpan(source);
        return FromOctreeBytesOwned(source.Data, source.Levels, source.StorageKind, GenericOctreeCodec<byte>.HeaderSize);
    }

    internal static bool TryFromOctree(Octree<T> source, Span<byte> destination, out int bytesWritten)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return TryFromOctree(source.AsSpan(), destination, out bytesWritten);
    }

    internal static bool TryFromOctree(OctreeSpan<T> source, Span<byte> destination, out int bytesWritten)
    {
        ValidateGenericOctreeSpan(source);
        if (source.Data.Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source octree data.", nameof(destination));
        return TryFromOctreeBytes(source.Data, source.Levels, source.StorageKind, GenericOctreeCodec<byte>.HeaderSize, destination, out bytesWritten);
    }

    internal static byte[] FromOctreeShellOwned(
        Octree<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return FromOctreeShellOwned(source.AsSpan(), connectivity);
    }

    internal static byte[] FromOctreeShellOwned(
        OctreeSpan<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        ValidateGenericOctreeSpan(source);
        ValidateShellConnectivity(connectivity);
        return FromOctreeShellBytesOwned(source.Data, source.Levels, source.StorageKind, GenericOctreeCodec<byte>.HeaderSize, connectivity);
    }

    internal static bool TryFromOctreeShell(
        Octree<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return TryFromOctreeShell(source.AsSpan(), destination, out bytesWritten, connectivity);
    }

    internal static bool TryFromOctreeShell(
        OctreeSpan<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        ValidateGenericOctreeSpan(source);
        ValidateShellConnectivity(connectivity);
        if (source.Data.Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source octree data.", nameof(destination));
        return TryFromOctreeShellBytes(source.Data, source.Levels, source.StorageKind, GenericOctreeCodec<byte>.HeaderSize, destination, out bytesWritten, connectivity);
    }
}

internal static class Tree64OctreeV1Converters
{
    private static void ValidateOctreeV1Span(OctreeSpan source)
    {
        if (!source.IsValid)
            throw new InvalidOperationException("The source octree view is not initialized.");
        if (!source.IsTrusted && !source.IsWellFormed())
            throw new FormatException("The source octree encoding is malformed.");
    }

    internal static byte[] FromOctreeOwned(Octree source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return FromOctreeOwned(source.AsSpan());
    }

    internal static byte[] FromOctreeOwned(OctreeSpan source)
    {
        ValidateOctreeV1Span(source);
        return Tree64Codec<uint>.FromOctreeBytesOwned(source.Data, source.Levels, source.StorageKind, OctreeCodec.HeaderSize);
    }

    internal static bool TryFromOctree(Octree source, Span<byte> destination, out int bytesWritten)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return TryFromOctree(source.AsSpan(), destination, out bytesWritten);
    }

    internal static bool TryFromOctree(OctreeSpan source, Span<byte> destination, out int bytesWritten)
    {
        ValidateOctreeV1Span(source);
        if (source.Data.Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source octree data.", nameof(destination));
        return Tree64Codec<uint>.TryFromOctreeBytes(source.Data, source.Levels, source.StorageKind, OctreeCodec.HeaderSize, destination, out bytesWritten);
    }

    internal static byte[] FromOctreeShellOwned(
        Octree source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return FromOctreeShellOwned(source.AsSpan(), connectivity);
    }

    internal static byte[] FromOctreeShellOwned(
        OctreeSpan source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        ValidateOctreeV1Span(source);
        Tree64Codec<uint>.ValidateShellConnectivity(connectivity);
        return Tree64Codec<uint>.FromOctreeShellBytesOwned(source.Data, source.Levels, source.StorageKind, OctreeCodec.HeaderSize, connectivity);
    }

    internal static bool TryFromOctreeShell(
        Octree source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!source.IsBuilt) throw new InvalidOperationException("The source octree has not been built.");
        return TryFromOctreeShell(source.AsSpan(), destination, out bytesWritten, connectivity);
    }

    internal static bool TryFromOctreeShell(
        OctreeSpan source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        ValidateOctreeV1Span(source);
        Tree64Codec<uint>.ValidateShellConnectivity(connectivity);
        if (source.Data.Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source octree data.", nameof(destination));
        return Tree64Codec<uint>.TryFromOctreeShellBytes(source.Data, source.Levels, source.StorageKind, OctreeCodec.HeaderSize, destination, out bytesWritten, connectivity);
    }
}
