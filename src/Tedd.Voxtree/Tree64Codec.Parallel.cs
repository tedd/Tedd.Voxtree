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

// Non-generic 128-byte cache-line-padded per-column metadata for zero false sharing (PAR-01).
// Each column holds 4 Z-subtrees (even levels >= 6: 16 columns x 4 = 64 root slots)
// or 2 Z-subtrees (odd levels >= 7: 4 columns x 2 = 8 odd-root slots).
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64ParallelColumnMeta
{
    [FieldOffset(0)] public Tree64Node Child0;
    [FieldOffset(24)] public Tree64Node Child1;
    [FieldOffset(48)] public Tree64Node Child2;
    [FieldOffset(72)] public Tree64Node Child3;
    [FieldOffset(96)] public int NodeCount;
    [FieldOffset(100)] public int ValueCount;
    [FieldOffset(104)] public byte Kind0;
    [FieldOffset(105)] public byte Kind1;
    [FieldOffset(106)] public byte Kind2;
    [FieldOffset(107)] public byte Kind3;
}

// 128-byte padded per-slab boolean/flag for parallel Stage 1 occupancy packing (PAR-01).
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64ParallelFlag
{
    [FieldOffset(64)] public int AnySolid;
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    private const int UniformColumnStrideBytes = 128; // 4 x 32-byte slots per column (2 cache lines, fits up to 16B T).
    private const int UniformSlotStrideBytes = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetParallelColumnCount(int levels) => (levels & 1) == 0 ? 16 : 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldUseParallel(int levels) =>
        levels >= 6 &&
        VoxelWorkScheduler.ComputeTargetConcurrency(GetParallelColumnCount(levels), VoxelWorkProfile.ComputeHeavy) > 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParallelSlotNodeCap(int levels) => levels == 6 ? 256 : 512;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParallelSlotValueCap(int levels, bool isShell) =>
        levels == 6 ? (isShell ? 4096 : 16384) : (isShell ? 8192 : 16384);

    private sealed class ParallelSlabContainer
    {
        public Tree64Node[] NodeSlab = null!;
        public T[] ValueSlab = null!;
        public Tree64Node[]?[] OverflowNodes = null!;
        public T[]?[] OverflowValues = null!;
    }

    [ThreadStatic]
    private static ParallelSlabContainer? t_parallelContainer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ParallelSlabContainer AcquireParallelContainer(
        Tree64Node[] nodeSlab, T[] valSlab, Tree64Node[]?[] overflowNodes, T[]?[] overflowVals)
    {
        var c = t_parallelContainer ??= new ParallelSlabContainer();
        c.NodeSlab = nodeSlab;
        c.ValueSlab = valSlab;
        c.OverflowNodes = overflowNodes;
        c.OverflowValues = overflowVals;
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreColumnChild(
        ref Tree64ParallelColumnMeta meta,
        byte* uniformColPtr,
        int cz,
        in SubtreeOutcome outcome)
    {
        byte k = (byte)outcome.Kind;
        switch (cz)
        {
            case 0: meta.Kind0 = k; meta.Child0 = outcome.Node; break;
            case 1: meta.Kind1 = k; meta.Child1 = outcome.Node; break;
            case 2: meta.Kind2 = k; meta.Child2 = outcome.Node; break;
            default: meta.Kind3 = k; meta.Child3 = outcome.Node; break;
        }
        if (outcome.Kind == SubtreeKind.Uniform)
            Unsafe.WriteUnaligned(uniformColPtr + cz * UniformSlotStrideBytes, outcome.UniformValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetColumnChildKind(in Tree64ParallelColumnMeta meta, int cz) => cz switch
    {
        0 => meta.Kind0,
        1 => meta.Kind1,
        2 => meta.Kind2,
        _ => meta.Kind3
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Tree64Node GetColumnChildNode(in Tree64ParallelColumnMeta meta, int cz) => cz switch
    {
        0 => meta.Child0,
        1 => meta.Child1,
        2 => meta.Child2,
        _ => meta.Child3
    };

    // -------------------------------------------------------------------------
    // Shared Finalization: Prefix-Sum + Direct Forward Write-Only Streaming
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool TryFinalizeParallelColumns(
        Tree64ParallelColumnMeta* meta,
        byte* uniformBuf,
        Tree64Node[] nodeSlab,
        T[] valSlab,
        Tree64Node[]?[] overflowNodes,
        T[]?[] overflowVals,
        int colCount,
        int slotNodeCap,
        int slotValCap,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;

        bool isEven = (levels & 1) == 0;
        int zPerCol = isEven ? 4 : 2;
        ulong activeMask = isEven ? Tree64Codec.FullActiveMask : Tree64Codec.OddRootActiveMask;
        var oddSlots = Tree64LookupTables.OddRootSlots;

        Span<Tree64Node> rootChildren = stackalloc Tree64Node[64];
        Span<T> rootLeafValues = stackalloc T[64];
        Span<uint> colNodeBase = stackalloc uint[16];
        Span<uint> colValBase = stackalloc uint[16];

        ulong rootSubMask = 0UL;
        ulong rootLeafMask = 0UL;
        int rootChildCount = 0;
        int rootLeafCount = 0;

        // Pass 1: Collect root masks, leaf values, and direct child count.
        for (int col = 0; col < colCount; col++)
        {
            ref readonly var cm = ref meta[col];
            byte* uCol = uniformBuf + col * UniformColumnStrideBytes;
            for (int cz = 0; cz < zPerCol; cz++)
            {
                int slotIdx = col * zPerCol + cz;
                int b = isEven ? slotIdx : oddSlots[slotIdx];
                SubtreeKind kind = (SubtreeKind)GetColumnChildKind(in cm, cz);
                if (kind == SubtreeKind.Node)
                {
                    rootSubMask |= 1UL << b;
                    rootChildCount++;
                }
                else if (kind == SubtreeKind.Uniform)
                {
                    rootLeafMask |= 1UL << b;
                    rootLeafValues[rootLeafCount++] = Unsafe.ReadUnaligned<T>(uCol + cz * UniformSlotStrideBytes);
                }
            }
        }

        // Root collapse: Empty or Uniform!
        if (rootSubMask == 0UL)
        {
            if (rootLeafMask == 0UL)
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }
            if (rootLeafMask == activeMask)
            {
                T first = rootLeafValues[0];
                bool allSame = true;
                for (int i = 1; i < rootLeafCount; i++)
                {
                    if (!AreEqual(in rootLeafValues[i], in first)) { allSame = false; break; }
                }
                if (allSame)
                {
                    if (allocateOwned) { ownedResult = BuildUniformOwned(first, levels); return true; }
                    return TryBuildUniform(first, levels, destination, out bytesWritten);
                }
            }
        }

        // Pass 2: Compute exact prefix sums and fix up root's direct child nodes.
        int runningNodes = 1 + rootChildCount;
        int runningValues = rootLeafCount;
        int rcCursor = 0;
        for (int col = 0; col < colCount; col++)
        {
            ref readonly var cm = ref meta[col];
            uint nb = (uint)runningNodes;
            uint vb = (uint)runningValues;
            colNodeBase[col] = nb;
            colValBase[col] = vb;

            for (int cz = 0; cz < zPerCol; cz++)
            {
                if ((SubtreeKind)GetColumnChildKind(in cm, cz) == SubtreeKind.Node)
                {
                    Tree64Node child = GetColumnChildNode(in cm, cz);
                    uint fc = child.ChildMask != 0UL ? child.FirstChildIndex + nb : 0u;
                    uint fv = child.LeafMask != 0UL ? child.FirstValueIndex + vb : 0u;
                    rootChildren[rcCursor++] = new Tree64Node(child.ChildMask, child.LeafMask, fc, fv);
                }
            }

            runningNodes += cm.NodeCount;
            runningValues += cm.ValueCount;
        }

        int totalBytes = ComputeTreeByteLength(runningNodes, runningValues, out int valuesOffset);
        Span<byte> encoded;
        if (allocateOwned)
        {
#if NET10_0_OR_GREATER
            ownedResult = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            ownedResult = new byte[totalBytes];
#endif
            encoded = ownedResult;
        }
        else
        {
            if (destination.Length < totalBytes)
                return false;
            encoded = destination.Slice(0, totalBytes);
        }

        // Pass 3: Single forward sequential write-only stream into encoded (Vulkan Write-Combined SSBO friendly!).
        Tree64Codec.WriteHeader(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)runningNodes, (uint)runningValues, (uint)valuesOffset);

        var rootNode = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
        Tree64Codec.WriteNodeUnchecked(encoded, 0, in rootNode);

        if (BitConverter.IsLittleEndian)
        {
            ref byte encRef = ref MemoryMarshal.GetReference(encoded);
            if (rootChildCount > 0)
            {
                MemoryMarshal.AsBytes(rootChildren.Slice(0, rootChildCount))
                    .CopyTo(encoded.Slice(Tree64Codec.HeaderSize + Tree64Node.ByteSize));
            }

            for (int col = 0; col < colCount; col++)
            {
                int nc = meta[col].NodeCount;
                if (nc == 0) continue;
                uint nb = colNodeBase[col];
                uint vb = colValBase[col];
                ReadOnlySpan<Tree64Node> srcNodes = overflowNodes[col] is { } ovN
                    ? ovN.AsSpan(0, nc)
                    : nodeSlab.AsSpan(col * slotNodeCap, nc);
                ref Tree64Node sRef = ref MemoryMarshal.GetReference(srcNodes);
                int dstByteOff = Tree64Codec.HeaderSize + (int)nb * Tree64Node.ByteSize;
                ref Tree64Node dRef = ref Unsafe.As<byte, Tree64Node>(ref Unsafe.Add(ref encRef, (nuint)(uint)dstByteOff));

                for (nuint i = 0, nLen = (nuint)(uint)nc; i < nLen; i++)
                {
                    Tree64Node n = Unsafe.Add(ref sRef, i);
                    uint fc = n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u;
                    uint fv = n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u;
                    Unsafe.Add(ref dRef, i) = new Tree64Node(n.ChildMask, n.LeafMask, fc, fv);
                }
            }

            int rawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
            if (valuesOffset > rawNodeEnd)
                encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

            if (rootLeafCount > 0)
            {
                MemoryMarshal.AsBytes(rootLeafValues.Slice(0, rootLeafCount))
                    .CopyTo(encoded.Slice(valuesOffset));
            }

            for (int col = 0; col < colCount; col++)
            {
                int vc = meta[col].ValueCount;
                if (vc == 0) continue;
                ReadOnlySpan<T> srcVals = overflowVals[col] is { } ovV
                    ? ovV.AsSpan(0, vc)
                    : valSlab.AsSpan(col * slotValCap, vc);
                MemoryMarshal.AsBytes(srcVals)
                    .CopyTo(encoded.Slice(valuesOffset + (int)colValBase[col] * ValueSize));
            }

            int valEnd = valuesOffset + runningValues * ValueSize;
            if (totalBytes > valEnd)
                encoded.Slice(valEnd, totalBytes - valEnd).Clear();
        }
        else
        {
            for (int i = 0; i < rootChildCount; i++)
                Tree64Codec.WriteNodeUnchecked(encoded, 1 + i, in rootChildren[i]);

            for (int col = 0; col < colCount; col++)
            {
                int nc = meta[col].NodeCount;
                if (nc == 0) continue;
                uint nb = colNodeBase[col];
                uint vb = colValBase[col];
                ReadOnlySpan<Tree64Node> srcNodes = overflowNodes[col] is { } ovN
                    ? ovN.AsSpan(0, nc)
                    : nodeSlab.AsSpan(col * slotNodeCap, nc);
                for (int i = 0; i < nc; i++)
                {
                    Tree64Node n = srcNodes[i];
                    uint fc = n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u;
                    uint fv = n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u;
                    var fixedNode = new Tree64Node(n.ChildMask, n.LeafMask, fc, fv);
                    Tree64Codec.WriteNodeUnchecked(encoded, (int)nb + i, in fixedNode);
                }
            }

            int rawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
            if (valuesOffset > rawNodeEnd)
                encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

            for (int i = 0; i < rootLeafCount; i++)
                WriteValueUnchecked(encoded, valuesOffset, i, rootLeafValues[i]);

            for (int col = 0; col < colCount; col++)
            {
                int vc = meta[col].ValueCount;
                if (vc == 0) continue;
                int vb = (int)colValBase[col];
                ReadOnlySpan<T> srcVals = overflowVals[col] is { } ovV
                    ? ovV.AsSpan(0, vc)
                    : valSlab.AsSpan(col * slotValCap, vc);
                for (int i = 0; i < vc; i++)
                    WriteValueUnchecked(encoded, valuesOffset, vb + i, srcVals[i]);
            }

            int valEnd = valuesOffset + runningValues * ValueSize;
            if (totalBytes > valEnd)
                encoded.Slice(valEnd, totalBytes - valEnd).Clear();
        }

        bytesWritten = totalBytes;
        return true;
    }

    private static void ReturnParallelOverflows(Tree64Node[]?[] overflowNodes, T[]?[] overflowVals, int colCount)
    {
        for (int i = 0; i < colCount; i++)
        {
            if (overflowNodes[i] is { } n) { ArrayPool<Tree64Node>.Shared.Return(n); overflowNodes[i] = null; }
            if (overflowVals[i] is { } v) { ArrayPool<T>.Shared.Return(v); overflowVals[i] = null; }
        }
        ArrayPool<Tree64Node[]?>.Shared.Return(overflowNodes);
        ArrayPool<T[]?>.Shared.Return(overflowVals);
    }

    // -------------------------------------------------------------------------
    // 1. Parallel Dense Full (levels >= 6)
    // -------------------------------------------------------------------------

    private unsafe struct DenseFullParallelState
    {
        public T* SrcPtr;
        public int Levels;
        public int Side;
        public int PlaneStride;
        public int RootShift;
        public int NextShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
        public int SlotNodeCap;
        public int SlotValCap;
        public Tree64ParallelColumnMeta* Meta;
        public byte* UniformBuf;
    }

    private static unsafe void DenseFullColumnWorker(object? containerObj, nint stateAddr, int col)
    {
        ref readonly var s = ref *(DenseFullParallelState*)stateAddr;
        var c = (ParallelSlabContainer)containerObj!;
        var scratch = new TopDownScratch(c.NodeSlab, col * s.SlotNodeCap, s.SlotNodeCap,
            c.ValueSlab, col * s.SlotValCap, s.SlotValCap);
        bool handedOff = false;
        try
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            bool isEven = (s.Levels & 1) == 0;
            int zPerCol = isEven ? 4 : 2;
            ref var cm = ref s.Meta[col];
            byte* uCol = s.UniformBuf + col * UniformColumnStrideBytes;

            int cx = isEven ? (col >> 2) : (col >> 1);
            int cy = isEven ? (col & 3) : (col & 1);

            if (s.Layout == DenseVoxelLayout.Linear)
            {
                int stepX = s.PlaneStride << s.RootShift;
                int stepY = s.Side << s.RootShift;
                int stepZ = 1 << s.RootShift;
                int oxy = cx * stepX + cy * stepY;
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    var outcome = BuildLinearXyzNode(ref srcRef, oxy + cz * stepZ, s.Side, s.PlaneStride,
                        s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Morton)
            {
                int subVoxelShift = s.RootShift * 3;
                var t2m = Tree64LookupTables.Tree64ToMorton64;
                var oddMorton = Tree64LookupTables.OddRootMorton;
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    int slotIdx = col * zPerCol + cz;
                    int mCode = isEven ? t2m[slotIdx] : oddMorton[slotIdx];
                    int childMorton = mCode << subVoxelShift;
                    var outcome = BuildMortonNode(ref srcRef, childMorton, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }
            else
            {
                int stepX = s.Strides.X << s.RootShift;
                int stepY = s.Strides.Y << s.RootShift;
                int stepZ = s.Strides.Z << s.RootShift;
                int oxy = cx * stepX + cy * stepY;
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    var outcome = BuildStridedNode(ref srcRef, oxy + cz * stepZ, in s.Strides,
                        s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }

            cm.NodeCount = scratch.NodeCount;
            cm.ValueCount = scratch.ValueCount;
            if (scratch.OwnsNodes) c.OverflowNodes[col] = scratch.Nodes;
            if (scratch.OwnsValues) c.OverflowValues[col] = scratch.Values;
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteDenseFullParallel(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        int colCount = GetParallelColumnCount(levels);
        int slotNodeCap = ParallelSlotNodeCap(levels);
        int slotValCap = ParallelSlotValueCap(levels, isShell: false);
        int side = 1 << levels;

        var nodeSlab = ArrayPool<Tree64Node>.Shared.Rent(colCount * slotNodeCap);
        var valSlab = ArrayPool<T>.Shared.Rent(colCount * slotValCap);
        var overflowNodes = ArrayPool<Tree64Node[]?>.Shared.Rent(colCount);
        var overflowVals = ArrayPool<T[]?>.Shared.Rent(colCount);
        Array.Clear(overflowNodes, 0, colCount);
        Array.Clear(overflowVals, 0, colCount);

        Tree64ParallelColumnMeta* meta = stackalloc Tree64ParallelColumnMeta[colCount];
        byte* uniformBuf = stackalloc byte[colCount * UniformColumnStrideBytes];
        var container = AcquireParallelContainer(nodeSlab, valSlab, overflowNodes, overflowVals);
        try
        {
            int rootShift = Tree64Codec.RootShift(levels);
            fixed (T* srcPtr = source)
            {
                var state = new DenseFullParallelState
                {
                    SrcPtr = srcPtr,
                    Levels = levels,
                    Side = side,
                    PlaneStride = side * side,
                    RootShift = rootShift,
                    NextShift = rootShift - 2,
                    Layout = layout,
                    Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton
                        ? new LinearStrides(layout, side)
                        : default,
                    SlotNodeCap = slotNodeCap,
                    SlotValCap = slotValCap,
                    Meta = meta,
                    UniformBuf = uniformBuf
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, &DenseFullColumnWorker, container, (nint)(&state));
#else
                nint addr = (nint)(&state);
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, col => DenseFullColumnWorker(container, addr, col));
#endif
            }

            return TryFinalizeParallelColumns(meta, uniformBuf, nodeSlab, valSlab, overflowNodes, overflowVals,
                colCount, slotNodeCap, slotValCap, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
        }
        finally
        {
            container.NodeSlab = null!;
            container.ValueSlab = null!;
            container.OverflowNodes = null!;
            container.OverflowValues = null!;
            ArrayPool<Tree64Node>.Shared.Return(nodeSlab);
            ArrayPool<T>.Shared.Return(valSlab);
            ReturnParallelOverflows(overflowNodes, overflowVals, colCount);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Parallel Dense Shell (levels >= 6: Stage 1 + Stage 2(>=7) + Stage 3)
    // -------------------------------------------------------------------------

    private unsafe struct DenseOccParallelState
    {
        public T* SrcPtr;
        public ulong* OccPtr;
        public int Side;
        public int WordsPerRow;
        public int TotalWords;
        public int SlabCount;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
        public Tree64ParallelFlag* Flags;
    }

    private static unsafe void DenseOccSlabWorker(object? _, nint stateAddr, int slab)
    {
        ref readonly var s = ref *(DenseOccParallelState*)stateAddr;
        int side = s.Side;
        int wpr = s.WordsPerRow;
        int planeWords = side * wpr;

        if (s.Layout == DenseVoxelLayout.Linear)
        {
            int wordsPerSlab = s.TotalWords / s.SlabCount;
            int wStart = slab * wordsPerSlab;
            int wCount = slab == s.SlabCount - 1 ? (s.TotalWords - wStart) : wordsPerSlab;
            bool any = BuildOccupancyLinearXyz(
                new ReadOnlySpan<T>(s.SrcPtr + (nuint)(uint)wStart * 64, wCount * 64),
                side,
                new Span<ulong>(s.OccPtr + wStart, wCount));
            s.Flags[slab].AnySolid = any ? 1 : 0;
            return;
        }

        int xPerSlab = side / s.SlabCount;
        int xStart = slab * xPerSlab;
        int xEnd = slab == s.SlabCount - 1 ? side : xStart + xPerSlab;

        if (s.Layout == DenseVoxelLayout.Morton)
        {
            new Span<ulong>(s.OccPtr + xStart * planeWords, (xEnd - xStart) * planeWords).Clear();
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
            var spread = OctreeCodec.Spread3;
            var t2m = Tree64LookupTables.Tree64ToMorton64;
            ulong anySolid = 0UL;

            for (int bx = xStart; bx < xEnd; bx += 4)
            {
                uint mx = spread[bx];
                for (int by = 0; by < side; by += 4)
                {
                    uint mxy = mx | (spread[by] << 1);
                    for (int bz = 0; bz < side; bz += 4)
                    {
                        int mortonBase = (int)(mxy | (spread[bz] << 2));
                        ref T blockRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
#if NET10_0_OR_GREATER
                        if (Vector256.IsHardwareAccelerated)
                        {
                            if (Unsafe.SizeOf<T>() == 4)
                            {
                                ref uint uRef = ref Unsafe.As<T, uint>(ref blockRef);
                                Vector256<uint> orAll =
                                    Vector256.LoadUnsafe(ref uRef, 0) | Vector256.LoadUnsafe(ref uRef, 8) |
                                    Vector256.LoadUnsafe(ref uRef, 16) | Vector256.LoadUnsafe(ref uRef, 24) |
                                    Vector256.LoadUnsafe(ref uRef, 32) | Vector256.LoadUnsafe(ref uRef, 40) |
                                    Vector256.LoadUnsafe(ref uRef, 48) | Vector256.LoadUnsafe(ref uRef, 56);
                                if (orAll == Vector256<uint>.Zero) continue;
                            }
                            else if (Unsafe.SizeOf<T>() == 1)
                            {
                                ref byte bRef = ref Unsafe.As<T, byte>(ref blockRef);
                                if ((Vector256.LoadUnsafe(ref bRef, 0) | Vector256.LoadUnsafe(ref bRef, 32)) == Vector256<byte>.Zero) continue;
                            }
                            else if (Unsafe.SizeOf<T>() == 2)
                            {
                                ref ushort sRef = ref Unsafe.As<T, ushort>(ref blockRef);
                                Vector256<ushort> orAll =
                                    Vector256.LoadUnsafe(ref sRef, 0) | Vector256.LoadUnsafe(ref sRef, 16) |
                                    Vector256.LoadUnsafe(ref sRef, 32) | Vector256.LoadUnsafe(ref sRef, 48);
                                if (orAll == Vector256<ushort>.Zero) continue;
                            }
                        }
#endif
                        int wz = bz >> 6;
                        int bitShift = bz & 63;
                        int baseWord = bx * planeWords + by * wpr + wz;
                        int slot = 0;
                        for (int dx = 0; dx < 4; dx++)
                        {
                            int xWord = baseWord + dx * planeWords;
                            for (int dy = 0; dy < 4; dy++)
                            {
                                ulong nib = 0UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot]))) nib |= 1UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 1]))) nib |= 2UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 2]))) nib |= 4UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 3]))) nib |= 8UL;
                                slot += 4;
                                if (nib != 0UL)
                                {
                                    Unsafe.Add(ref occRef, (nuint)(uint)(xWord + dy * wpr)) |= nib << bitShift;
                                    anySolid |= nib;
                                }
                            }
                        }
                    }
                }
            }
            s.Flags[slab].AnySolid = anySolid != 0UL ? 1 : 0;
            return;
        }

        // Strided layout slab [xStart .. xEnd)
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
            int sx = s.Strides.X, sy = s.Strides.Y, sz = s.Strides.Z;
            ulong anySolid = 0UL;
            nuint wordIdx = (nuint)(uint)(xStart * planeWords);
            for (int x = xStart; x < xEnd; x++)
            {
                int ox = x * sx;
                for (int y = 0; y < side; y++)
                {
                    int oxy = ox + y * sy;
                    for (int w = 0; w < wpr; w++)
                    {
                        int ozBase = oxy + (w << 6) * sz;
                        ulong bits = 0UL;
                        for (int b = 0; b < 64; b++)
                        {
                            if (!IsZero(in Unsafe.Add(ref srcRef, (nuint)(uint)(ozBase + b * sz))))
                                bits |= 1UL << b;
                        }
                        Unsafe.Add(ref occRef, wordIdx++) = bits;
                        anySolid |= bits;
                    }
                }
            }
            s.Flags[slab].AnySolid = anySolid != 0UL ? 1 : 0;
        }
    }

    private static unsafe bool BuildOccupancyBitmapParallel(
        ReadOnlySpan<T> source, int side, int wordsPerRow, DenseVoxelLayout layout, Span<ulong> occ)
    {
        int slabCount = 16; // 16 slabs x 4 X-planes (>= 2 KiB = 32 cache lines per slab) -> 0 false sharing!
        Tree64ParallelFlag* flags = stackalloc Tree64ParallelFlag[slabCount];
        fixed (T* srcPtr = source)
        fixed (ulong* occPtr = occ)
        {
            var state = new DenseOccParallelState
            {
                SrcPtr = srcPtr,
                OccPtr = occPtr,
                Side = side,
                WordsPerRow = wordsPerRow,
                TotalWords = occ.Length,
                SlabCount = slabCount,
                Layout = layout,
                Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton
                    ? new LinearStrides(layout, side)
                    : default,
                Flags = flags
            };
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(slabCount, VoxelWorkProfile.ComputeHeavy, &DenseOccSlabWorker, null, (nint)(&state));
#else
            nint addr = (nint)(&state);
            VoxelWorkScheduler.Execute(slabCount, VoxelWorkProfile.ComputeHeavy, sIdx => DenseOccSlabWorker(null, addr, sIdx));
#endif
        }

        for (int i = 0; i < slabCount; i++)
            if (flags[i].AnySolid != 0) return true;
        return false;
    }

    private unsafe struct DenseShellParallelState
    {
        public T* SrcPtr;
        public ulong* ShellPtr;
        public int Levels;
        public int Side;
        public int PlaneStride;
        public int WordsPerRow;
        public int RootShift;
        public int NextShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
        public int SlotNodeCap;
        public int SlotValCap;
        public Tree64ParallelColumnMeta* Meta;
        public byte* UniformBuf;
    }

    private static unsafe void DenseShellColumnWorker(object? containerObj, nint stateAddr, int col)
    {
        ref readonly var s = ref *(DenseShellParallelState*)stateAddr;
        var c = (ParallelSlabContainer)containerObj!;
        var scratch = new TopDownScratch(c.NodeSlab, col * s.SlotNodeCap, s.SlotNodeCap,
            c.ValueSlab, col * s.SlotValCap, s.SlotValCap);
        bool handedOff = false;
        try
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);
            bool isEven = (s.Levels & 1) == 0;
            int zPerCol = isEven ? 4 : 2;
            ref var cm = ref s.Meta[col];
            byte* uCol = s.UniformBuf + col * UniformColumnStrideBytes;

            int cx = isEven ? (col >> 2) : (col >> 1);
            int cy = isEven ? (col & 3) : (col & 1);
            int step = 1 << s.RootShift;
            int nx = cx * step;
            int ny = cy * step;

            if (s.Layout == DenseVoxelLayout.Linear)
            {
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    var outcome = BuildShellLinearXyzNode(ref srcRef, ref shRef, nx, ny, cz * step,
                        s.Side, s.PlaneStride, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Morton)
            {
                int subVoxelShift = s.RootShift * 3;
                var t2m = Tree64LookupTables.Tree64ToMorton64;
                var oddMorton = Tree64LookupTables.OddRootMorton;
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    int slotIdx = col * zPerCol + cz;
                    int mCode = isEven ? t2m[slotIdx] : oddMorton[slotIdx];
                    int childMorton = mCode << subVoxelShift;
                    var outcome = BuildShellMortonNode(ref srcRef, ref shRef, childMorton, nx, ny, cz * step,
                        s.Side, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }
            else
            {
                for (int cz = 0; cz < zPerCol; cz++)
                {
                    var outcome = BuildShellStridedNode(ref srcRef, ref shRef, nx, ny, cz * step,
                        s.Side, in s.Strides, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreColumnChild(ref cm, uCol, cz, in outcome);
                }
            }

            cm.NodeCount = scratch.NodeCount;
            cm.ValueCount = scratch.ValueCount;
            if (scratch.OwnsNodes) c.OverflowNodes[col] = scratch.Nodes;
            if (scratch.OwnsValues) c.OverflowValues[col] = scratch.Values;
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteDenseShellParallel(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        Tree64ShellConnectivity connectivity,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;

        int side = 1 << levels;
        int wordsPerRow = side >> 6;
        int totalWords = side * side * wordsPerRow;

        ulong[] rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords);
        ulong[] rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords);
        try
        {
            Span<ulong> occ = rentedOcc.AsSpan(0, totalWords);
            if (!BuildOccupancyBitmapParallel(source, side, wordsPerRow, layout, occ))
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }

            Span<ulong> shell = rentedShell.AsSpan(0, totalWords);
            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            int colCount = GetParallelColumnCount(levels);
            int slotNodeCap = ParallelSlotNodeCap(levels);
            int slotValCap = ParallelSlotValueCap(levels, isShell: true);

            var nodeSlab = ArrayPool<Tree64Node>.Shared.Rent(colCount * slotNodeCap);
            var valSlab = ArrayPool<T>.Shared.Rent(colCount * slotValCap);
            var overflowNodes = ArrayPool<Tree64Node[]?>.Shared.Rent(colCount);
            var overflowVals = ArrayPool<T[]?>.Shared.Rent(colCount);
            Array.Clear(overflowNodes, 0, colCount);
            Array.Clear(overflowVals, 0, colCount);

            Tree64ParallelColumnMeta* meta = stackalloc Tree64ParallelColumnMeta[colCount];
            byte* uniformBuf = stackalloc byte[colCount * UniformColumnStrideBytes];
            var container = AcquireParallelContainer(nodeSlab, valSlab, overflowNodes, overflowVals);
            try
            {
                int rootShift = Tree64Codec.RootShift(levels);
                fixed (T* srcPtr = source)
                fixed (ulong* shPtr = shell)
                {
                    var state = new DenseShellParallelState
                    {
                        SrcPtr = srcPtr,
                        ShellPtr = shPtr,
                        Levels = levels,
                        Side = side,
                        PlaneStride = side * side,
                        WordsPerRow = wordsPerRow,
                        RootShift = rootShift,
                        NextShift = rootShift - 2,
                        Layout = layout,
                        Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton
                            ? new LinearStrides(layout, side)
                            : default,
                        SlotNodeCap = slotNodeCap,
                        SlotValCap = slotValCap,
                        Meta = meta,
                        UniformBuf = uniformBuf
                    };
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, &DenseShellColumnWorker, container, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, col => DenseShellColumnWorker(container, addr, col));
#endif
                }

                return TryFinalizeParallelColumns(meta, uniformBuf, nodeSlab, valSlab, overflowNodes, overflowVals,
                    colCount, slotNodeCap, slotValCap, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
            }
            finally
            {
                container.NodeSlab = null!;
                container.ValueSlab = null!;
                container.OverflowNodes = null!;
                container.OverflowValues = null!;
                ArrayPool<Tree64Node>.Shared.Return(nodeSlab);
                ArrayPool<T>.Shared.Return(valSlab);
                ReturnParallelOverflows(overflowNodes, overflowVals, colCount);
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedOcc);
            ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }

    // -------------------------------------------------------------------------
    // 3 & 4. Parallel Octree Full & Octree Shell (levels >= 6)
    // -------------------------------------------------------------------------

    // Decodes the top 2 octree levels (even levels -> 64 slots) or top 1 octree level (odd levels -> 8 slots)
    // into parallel slot arrays indexed in column-major (cx, cy, cz) order:
    //   slotKind[s]: 0 = Empty, 1 = Uniform (value in slotUniform[s]), 2 = Branch (offset in slotOffset[s]).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static void DecodeOctreeTopSlots(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Span<byte> slotKind,
        Span<int> slotOffset,
        Span<T> slotUniform)
    {
        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        byte pUniform = DecodeOctreeNode(body, rootOffset, pVals, pDists);

        if ((levels & 1) != 0)
        {
            for (int o = 0; o < 8; o++)
            {
                if ((pUniform & (1 << o)) != 0)
                {
                    if (IsZero(in pVals[o]))
                    {
                        slotKind[o] = 0;
                    }
                    else
                    {
                        slotKind[o] = 1;
                        slotUniform[o] = pVals[o];
                    }
                }
                else
                {
                    slotKind[o] = 2;
                    slotOffset[o] = rootOffset - (int)pDists[o];
                }
            }
            return;
        }

        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;

        for (int o = 0; o < 8; o++)
        {
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                byte k = IsZero(in v) ? (byte)0 : (byte)1;
                slotKind[bBase] = k; slotUniform[bBase] = v;
                slotKind[bBase + 1] = k; slotUniform[bBase + 1] = v;
                slotKind[bBase + 4] = k; slotUniform[bBase + 4] = v;
                slotKind[bBase + 5] = k; slotUniform[bBase + 5] = v;
                slotKind[bBase + 16] = k; slotUniform[bBase + 16] = v;
                slotKind[bBase + 17] = k; slotUniform[bBase + 17] = v;
                slotKind[bBase + 20] = k; slotUniform[bBase + 20] = v;
                slotKind[bBase + 21] = k; slotUniform[bBase + 21] = v;
            }
            else
            {
                int cOff = rootOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (IsZero(in gVals[g]))
                        {
                            slotKind[b] = 0;
                        }
                        else
                        {
                            slotKind[b] = 1;
                            slotUniform[b] = gVals[g];
                        }
                    }
                    else
                    {
                        slotKind[b] = 2;
                        slotOffset[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }
    }

    private unsafe struct OctreeFullParallelState
    {
        public byte* BodyPtr;
        public int BodyLength;
        public int Levels;
        public int ChildOctLevel;
        public byte* SlotKind;
        public int* SlotOffset;
        public T* SlotUniform;
        public int SlotNodeCap;
        public int SlotValCap;
        public Tree64ParallelColumnMeta* Meta;
        public byte* UniformBuf;
    }

    private static unsafe void OctreeFullColumnWorker(object? containerObj, nint stateAddr, int col)
    {
        ref readonly var s = ref *(OctreeFullParallelState*)stateAddr;
        var c = (ParallelSlabContainer)containerObj!;
        var scratch = new TopDownScratch(c.NodeSlab, col * s.SlotNodeCap, s.SlotNodeCap,
            c.ValueSlab, col * s.SlotValCap, s.SlotValCap);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            bool isEven = (s.Levels & 1) == 0;
            int zPerCol = isEven ? 4 : 2;
            ref var cm = ref s.Meta[col];
            byte* uCol = s.UniformBuf + col * UniformColumnStrideBytes;

            for (int cz = 0; cz < zPerCol; cz++)
            {
                int slotIdx = col * zPerCol + cz;
                byte sk = s.SlotKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                    outcome = SubtreeOutcome.Empty;
                else if (sk == 1)
                    outcome = SubtreeOutcome.Uniform(s.SlotUniform[slotIdx]);
                else
                    outcome = BuildOctreeFullPairNode(body, s.SlotOffset[slotIdx], s.ChildOctLevel, ref scratch);

                StoreColumnChild(ref cm, uCol, cz, in outcome);
            }

            cm.NodeCount = scratch.NodeCount;
            cm.ValueCount = scratch.ValueCount;
            if (scratch.OwnsNodes) c.OverflowNodes[col] = scratch.Nodes;
            if (scratch.OwnsValues) c.OverflowValues[col] = scratch.Values;
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeFullParallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bool isEven = (levels & 1) == 0;
        int colCount = isEven ? 16 : 4;
        int totalSlots = isEven ? 64 : 8;
        int childOctLevel = isEven ? levels - 2 : levels - 1;

        byte* slotKind = stackalloc byte[totalSlots];
        int* slotOffset = stackalloc int[totalSlots];
        T* slotUniform = stackalloc T[totalSlots];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(slotKind, totalSlots),
            new Span<int>(slotOffset, totalSlots),
            new Span<T>(slotUniform, totalSlots));

        int slotNodeCap = ParallelSlotNodeCap(levels);
        int slotValCap = ParallelSlotValueCap(levels, isShell: false);

        var nodeSlab = ArrayPool<Tree64Node>.Shared.Rent(colCount * slotNodeCap);
        var valSlab = ArrayPool<T>.Shared.Rent(colCount * slotValCap);
        var overflowNodes = ArrayPool<Tree64Node[]?>.Shared.Rent(colCount);
        var overflowVals = ArrayPool<T[]?>.Shared.Rent(colCount);
        Array.Clear(overflowNodes, 0, colCount);
        Array.Clear(overflowVals, 0, colCount);

        Tree64ParallelColumnMeta* meta = stackalloc Tree64ParallelColumnMeta[colCount];
        byte* uniformBuf = stackalloc byte[colCount * UniformColumnStrideBytes];
        var container = AcquireParallelContainer(nodeSlab, valSlab, overflowNodes, overflowVals);
        try
        {
            fixed (byte* bodyPtr = body)
            {
                var state = new OctreeFullParallelState
                {
                    BodyPtr = bodyPtr,
                    BodyLength = body.Length,
                    Levels = levels,
                    ChildOctLevel = childOctLevel,
                    SlotKind = slotKind,
                    SlotOffset = slotOffset,
                    SlotUniform = slotUniform,
                    SlotNodeCap = slotNodeCap,
                    SlotValCap = slotValCap,
                    Meta = meta,
                    UniformBuf = uniformBuf
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, &OctreeFullColumnWorker, container, (nint)(&state));
#else
                nint addr = (nint)(&state);
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, col => OctreeFullColumnWorker(container, addr, col));
#endif
            }

            return TryFinalizeParallelColumns(meta, uniformBuf, nodeSlab, valSlab, overflowNodes, overflowVals,
                colCount, slotNodeCap, slotValCap, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
        }
        finally
        {
            container.NodeSlab = null!;
            container.ValueSlab = null!;
            container.OverflowNodes = null!;
            container.OverflowValues = null!;
            ArrayPool<Tree64Node>.Shared.Return(nodeSlab);
            ArrayPool<T>.Shared.Return(valSlab);
            ReturnParallelOverflows(overflowNodes, overflowVals, colCount);
        }
    }

    // Parallel Stage 1 for Octree Shell: 16 (cx, cy) columns (or 4 (ox, oy) columns for odd).
    // Each column owns strictly disjoint (x, y) ulong rows (128-byte aligned!) and processes all cz sequentially -> ZERO ulong races, ZERO false sharing!
    private unsafe struct OctreeOccParallelState
    {
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* OccPtr;
        public int Levels;
        public int Side;
        public int WordsPerRow;
        public int ChildOctLevel;
        public int ChildSide;
        public byte* SlotKind;
        public int* SlotOffset;
        public Tree64ParallelFlag* Flags;
    }

    private static unsafe void OctreeOccColumnWorker(object? _, nint stateAddr, int col)
    {
        ref readonly var s = ref *(OctreeOccParallelState*)stateAddr;
        var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
        ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
        bool isEven = (s.Levels & 1) == 0;
        int zPerCol = isEven ? 4 : 2;
        int cx = isEven ? (col >> 2) : (col >> 1);
        int cy = isEven ? (col & 3) : (col & 1);
        int childSide = s.ChildSide;
        int bx = cx * childSide;
        int by = cy * childSide;
        int side = s.Side;
        int wpr = s.WordsPerRow;
        int planeWords = side * wpr;

        // First-touch parallel clear of this column's strictly disjoint 128B-aligned (x, y) occ slice!
        int rowWords = childSide * wpr;
        for (int dx = 0; dx < childSide; dx++)
        {
            new Span<ulong>(s.OccPtr + (bx + dx) * planeWords + by * wpr, rowWords).Clear();
        }

        bool any = false;
        for (int cz = 0; cz < zPerCol; cz++)
        {
            int slotIdx = col * zPerCol + cz;
            byte sk = s.SlotKind[slotIdx];
            if (sk == 0) continue;
            int bz = cz * childSide;
            if (sk == 1)
            {
                FillOccupancySolidCube(ref occRef, bx, by, bz, childSide, side, wpr);
                any = true;
            }
            else
            {
                if (FillOccupancyFromOctree(body, s.SlotOffset[slotIdx], s.ChildOctLevel, bx, by, bz, side, wpr, ref occRef))
                    any = true;
            }
        }
        s.Flags[col].AnySolid = any ? 1 : 0;
    }

    private unsafe struct OctreeShellParallelState
    {
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* ShellPtr;
        public int Levels;
        public int Side;
        public int WordsPerRow;
        public int ChildOctLevel;
        public int ChildSide;
        public byte* SlotKind;
        public int* SlotOffset;
        public T* SlotUniform;
        public int SlotNodeCap;
        public int SlotValCap;
        public Tree64ParallelColumnMeta* Meta;
        public byte* UniformBuf;
    }

    private static unsafe void OctreeShellColumnWorker(object? containerObj, nint stateAddr, int col)
    {
        ref readonly var s = ref *(OctreeShellParallelState*)stateAddr;
        var c = (ParallelSlabContainer)containerObj!;
        var scratch = new TopDownScratch(c.NodeSlab, col * s.SlotNodeCap, s.SlotNodeCap,
            c.ValueSlab, col * s.SlotValCap, s.SlotValCap);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);
            bool isEven = (s.Levels & 1) == 0;
            int zPerCol = isEven ? 4 : 2;
            int cx = isEven ? (col >> 2) : (col >> 1);
            int cy = isEven ? (col & 3) : (col & 1);
            int childSide = s.ChildSide;
            int bx = cx * childSide;
            int by = cy * childSide;
            ref var cm = ref s.Meta[col];
            byte* uCol = s.UniformBuf + col * UniformColumnStrideBytes;

            for (int cz = 0; cz < zPerCol; cz++)
            {
                int slotIdx = col * zPerCol + cz;
                byte sk = s.SlotKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                {
                    outcome = SubtreeOutcome.Empty;
                }
                else if (sk == 1)
                {
                    outcome = BuildUniformMaskedSubtree(in s.SlotUniform[slotIdx], bx, by, cz * childSide,
                        s.ChildOctLevel - 2, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }
                else
                {
                    outcome = BuildOctreeShellPairNode(body, s.SlotOffset[slotIdx], s.ChildOctLevel,
                        bx, by, cz * childSide, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }
                StoreColumnChild(ref cm, uCol, cz, in outcome);
            }

            cm.NodeCount = scratch.NodeCount;
            cm.ValueCount = scratch.ValueCount;
            if (scratch.OwnsNodes) c.OverflowNodes[col] = scratch.Nodes;
            if (scratch.OwnsValues) c.OverflowValues[col] = scratch.Values;
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeShellParallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Tree64ShellConnectivity connectivity,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;

        bool isEven = (levels & 1) == 0;
        int colCount = isEven ? 16 : 4;
        int totalSlots = isEven ? 64 : 8;
        int childOctLevel = isEven ? levels - 2 : levels - 1;
        int side = 1 << levels;
        int childSide = 1 << childOctLevel;
        int wordsPerRow = side >> 6;
        int totalWords = side * side * wordsPerRow;

        byte* slotKind = stackalloc byte[totalSlots];
        int* slotOffset = stackalloc int[totalSlots];
        T* slotUniform = stackalloc T[totalSlots];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(slotKind, totalSlots),
            new Span<int>(slotOffset, totalSlots),
            new Span<T>(slotUniform, totalSlots));

        ulong[] rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords);
        ulong[] rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords);
        try
        {
            Span<ulong> occ = rentedOcc.AsSpan(0, totalWords);
            Tree64ParallelFlag* flags = stackalloc Tree64ParallelFlag[colCount];

            fixed (byte* bodyPtr = body)
            fixed (ulong* occPtr = occ)
            {
                var occState = new OctreeOccParallelState
                {
                    BodyPtr = bodyPtr,
                    BodyLength = body.Length,
                    OccPtr = occPtr,
                    Levels = levels,
                    Side = side,
                    WordsPerRow = wordsPerRow,
                    ChildOctLevel = childOctLevel,
                    ChildSide = childSide,
                    SlotKind = slotKind,
                    SlotOffset = slotOffset,
                    Flags = flags
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, &OctreeOccColumnWorker, null, (nint)(&occState));
#else
                nint occAddr = (nint)(&occState);
                VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, col => OctreeOccColumnWorker(null, occAddr, col));
#endif
            }

            bool anySolid = false;
            for (int i = 0; i < colCount; i++)
                if (flags[i].AnySolid != 0) { anySolid = true; break; }

            if (!anySolid)
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }

            Span<ulong> shell = rentedShell.AsSpan(0, totalWords);
            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            int slotNodeCap = ParallelSlotNodeCap(levels);
            int slotValCap = ParallelSlotValueCap(levels, isShell: true);

            var nodeSlab = ArrayPool<Tree64Node>.Shared.Rent(colCount * slotNodeCap);
            var valSlab = ArrayPool<T>.Shared.Rent(colCount * slotValCap);
            var overflowNodes = ArrayPool<Tree64Node[]?>.Shared.Rent(colCount);
            var overflowVals = ArrayPool<T[]?>.Shared.Rent(colCount);
            Array.Clear(overflowNodes, 0, colCount);
            Array.Clear(overflowVals, 0, colCount);

            Tree64ParallelColumnMeta* meta = stackalloc Tree64ParallelColumnMeta[colCount];
            byte* uniformBuf = stackalloc byte[colCount * UniformColumnStrideBytes];
            var container = AcquireParallelContainer(nodeSlab, valSlab, overflowNodes, overflowVals);
            try
            {
                fixed (byte* bodyPtr = body)
                fixed (ulong* shPtr = shell)
                {
                    var shState = new OctreeShellParallelState
                    {
                        BodyPtr = bodyPtr,
                        BodyLength = body.Length,
                        ShellPtr = shPtr,
                        Levels = levels,
                        Side = side,
                        WordsPerRow = wordsPerRow,
                        ChildOctLevel = childOctLevel,
                        ChildSide = childSide,
                        SlotKind = slotKind,
                        SlotOffset = slotOffset,
                        SlotUniform = slotUniform,
                        SlotNodeCap = slotNodeCap,
                        SlotValCap = slotValCap,
                        Meta = meta,
                        UniformBuf = uniformBuf
                    };
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, &OctreeShellColumnWorker, container, (nint)(&shState));
#else
                    nint shAddr = (nint)(&shState);
                    VoxelWorkScheduler.Execute(colCount, VoxelWorkProfile.ComputeHeavy, col => OctreeShellColumnWorker(container, shAddr, col));
#endif
                }

                return TryFinalizeParallelColumns(meta, uniformBuf, nodeSlab, valSlab, overflowNodes, overflowVals,
                    colCount, slotNodeCap, slotValCap, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
            }
            finally
            {
                container.NodeSlab = null!;
                container.ValueSlab = null!;
                container.OverflowNodes = null!;
                container.OverflowValues = null!;
                ArrayPool<Tree64Node>.Shared.Return(nodeSlab);
                ArrayPool<T>.Shared.Return(valSlab);
                ReturnParallelOverflows(overflowNodes, overflowVals, colCount);
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedOcc);
            ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }
}
