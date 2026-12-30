using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

internal static partial class Tree64Codec<T> where T : unmanaged
{
    private static readonly int ValueAlignmentV2 = Math.Max(16, ValueSize);

    // -------------------------------------------------------------------------
    // Phase 6B: Binary Format v2 — 32 B Header + 32 B Internal + 16 B Leaf Nodes
    // Zero 64-byte cache-line splits, power-of-two shifts (<< 5 / << 4),
    // ~31% smaller node buffer (omitting ChildMask on ~98% leaf nodes).
    // -------------------------------------------------------------------------

    internal static bool TryBuildUniformV2(T value, int levels, Span<byte> destination, out int bytesWritten)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        bool isZero = IsZero(in value);
        int required = isZero
            ? Tree64Codec.HeaderSizeV2
            : Tree64Codec.HeaderSizeV2 + Tree64Codec.AlignUp(ValueSize, 4);
        bytesWritten = 0;
        if (destination.Length < required)
            return false;

        destination.Slice(0, required).Clear();
        if (isZero)
        {
            Tree64Codec.WriteHeaderV2(destination, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Empty,
                0u, 0u, Tree64Codec.HeaderSizeV2, 0u, Tree64Codec.HeaderSizeV2);
        }
        else
        {
            Tree64Codec.WriteHeaderV2(destination, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Uniform,
                0u, 0u, Tree64Codec.HeaderSizeV2, 1u, Tree64Codec.HeaderSizeV2);
            WriteValueUnchecked(destination, Tree64Codec.HeaderSizeV2, 0, value);
        }
        bytesWritten = required;
        return true;
    }

    internal static byte[] BuildUniformOwnedV2(T value, int levels)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        int required = IsZero(in value)
            ? Tree64Codec.HeaderSizeV2
            : Tree64Codec.HeaderSizeV2 + Tree64Codec.AlignUp(ValueSize, 4);
        var encoded = new byte[required];
        TryBuildUniformV2(value, levels, encoded, out _);
        return encoded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeTreeV2ByteLength(int internalCount, int leafCount, int valueCount, out int leafOffset, out int valuesOffset)
    {
        leafOffset = checked(Tree64Codec.HeaderSizeV2 + internalCount * Tree64InternalNodeV2.ByteSize);
        int rawLeafEnd = checked(leafOffset + leafCount * Tree64LeafNodeV2.ByteSize);
        valuesOffset = Tree64Codec.AlignUp(rawLeafEnd, ValueAlignmentV2);
        return Tree64Codec.AlignUp(checked(valuesOffset + valueCount * ValueSize), 4);
    }

    private struct BfsEntryV2
    {
        public uint V1Index;
        public byte Shift;
    }

    internal static bool TrySerializeNodesAndValuesV2(
        ReadOnlySpan<Tree64Node> v1Nodes,
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;
        int rootShift = Tree64Codec.RootShift(levels);

        if (rootShift == 0)
        {
            // levels == 1 or 2: single root leaf node (0 internal nodes, 1 leaf node at offset 32).
            Tree64Node root = v1Nodes[0];
            var leaf0 = new Tree64LeafNodeV2(root.LeafMask, root.FirstValueIndex, (uint)Tree64BitOps.PopCount(root.LeafMask));
            int totalBytes0 = ComputeTreeV2ByteLength(0, 1, values.Length, out int leafOff0, out int valOff0);
            Span<byte> out0;
            if (allocateOwned)
            {
                ownedResult = AllocatePacketBytes(totalBytes0);
                out0 = ownedResult;
            }
            else
            {
                if (destination.Length < totalBytes0) return false;
                out0 = destination.Slice(0, totalBytes0);
            }
            Tree64Codec.WriteHeaderV2(out0, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                0u, 1u, (uint)leafOff0, (uint)values.Length, (uint)valOff0);
            WriteLeafNodeV2Unchecked(out0, leafOff0, 0, in leaf0);
            ClearAndCopyValuesV2(out0, leafOff0 + Tree64LeafNodeV2.ByteSize, valOff0, totalBytes0, values);
            bytesWritten = totalBytes0;
            return true;
        }

        int maxNodes = v1Nodes.Length;
        BfsEntryV2[]? rentedQ = null;
        Tree64InternalNodeV2[]? rentedInt = null;
        Tree64LeafNodeV2[]? rentedLeaf = null;

        Span<BfsEntryV2> queue = maxNodes <= 128
            ? stackalloc BfsEntryV2[128]
            : (rentedQ = ArrayPool<BfsEntryV2>.Shared.Rent(maxNodes)).AsSpan(0, maxNodes);
        Span<Tree64InternalNodeV2> internals = maxNodes <= 128
            ? stackalloc Tree64InternalNodeV2[128]
            : (rentedInt = ArrayPool<Tree64InternalNodeV2>.Shared.Rent(maxNodes)).AsSpan(0, maxNodes);
        Span<Tree64LeafNodeV2> leaves = maxNodes <= 128
            ? stackalloc Tree64LeafNodeV2[128]
            : (rentedLeaf = ArrayPool<Tree64LeafNodeV2>.Shared.Rent(maxNodes)).AsSpan(0, maxNodes);

        try
        {
            queue[0] = new BfsEntryV2 { V1Index = 0u, Shift = (byte)rootShift };
            int qHead = 0, qTail = 1;
            int leafCursor = 0;

            while (qHead < qTail)
            {
                BfsEntryV2 cur = queue[qHead];
                Tree64Node n = v1Nodes[(int)cur.V1Index];
                ulong cm = n.ChildMask;
                int childCnt = Tree64BitOps.PopCount(cm);
                uint newFirstChild = 0u;

                if (childCnt > 0)
                {
                    if (cur.Shift == 2)
                    {
                        newFirstChild = (uint)leafCursor;
                        int v1Start = (int)n.FirstChildIndex;
                        for (int c = 0; c < childCnt; c++)
                        {
                            Tree64Node ln = v1Nodes[v1Start + c];
                            leaves[leafCursor++] = new Tree64LeafNodeV2(
                                ln.LeafMask, ln.FirstValueIndex, (uint)Tree64BitOps.PopCount(ln.LeafMask));
                        }
                    }
                    else
                    {
                        newFirstChild = (uint)qTail;
                        byte nextShift = (byte)(cur.Shift - 2);
                        uint v1Start = n.FirstChildIndex;
                        for (int c = 0; c < childCnt; c++)
                            queue[qTail++] = new BfsEntryV2 { V1Index = v1Start + (uint)c, Shift = nextShift };
                    }
                }

                internals[qHead++] = new Tree64InternalNodeV2(cm, n.LeafMask, newFirstChild, n.FirstValueIndex);
            }

            int internalCount = qHead;
            int leafCount = leafCursor;
            int totalBytes = ComputeTreeV2ByteLength(internalCount, leafCount, values.Length, out int leafOffset, out int valuesOffset);

            Span<byte> encoded;
            if (allocateOwned)
            {
                ownedResult = AllocatePacketBytes(totalBytes);
                encoded = ownedResult;
            }
            else
            {
                if (destination.Length < totalBytes) return false;
                encoded = destination.Slice(0, totalBytes);
            }

            Tree64Codec.WriteHeaderV2(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                (uint)internalCount, (uint)leafCount, (uint)leafOffset, (uint)values.Length, (uint)valuesOffset);

            WriteInternalsAndLeavesV2(encoded, internals.Slice(0, internalCount), leaves.Slice(0, leafCount), leafOffset);
            ClearAndCopyValuesV2(encoded, leafOffset + leafCount * Tree64LeafNodeV2.ByteSize, valuesOffset, totalBytes, values);

            bytesWritten = totalBytes;
            return true;
        }
        finally
        {
            if (rentedQ is not null) ArrayPool<BfsEntryV2>.Shared.Return(rentedQ);
            if (rentedInt is not null) ArrayPool<Tree64InternalNodeV2>.Shared.Return(rentedInt);
            if (rentedLeaf is not null) ArrayPool<Tree64LeafNodeV2>.Shared.Return(rentedLeaf);
        }
    }

    private static unsafe bool TryPrepareParallelV2TwoPhase(
        ReadOnlySpan<Tree64Node> stitchedV1Nodes,
        ReadOnlySpan<T> rootLeafValues,
        int runningValues,
        ReadOnlySpan<byte> activeTasks,
        int activeCount,
        ParallelTwoPhaseContext ctx,
        ref ParallelFinalizeState fin,
        out bool runPhase2)
    {
        runPhase2 = false;
        int levels = fin.Levels;
        int rootShift = Tree64Codec.RootShift(levels);
        int maxNodes = stitchedV1Nodes.Length;

        BfsEntryV2[] rentedQ = ArrayPool<BfsEntryV2>.Shared.Rent(maxNodes);
        Tree64InternalNodeV2[] rentedInt = ArrayPool<Tree64InternalNodeV2>.Shared.Rent(maxNodes);
        Tree64LeafNodeV2[] rentedLeaf = ArrayPool<Tree64LeafNodeV2>.Shared.Rent(maxNodes);
        try
        {
            rentedQ[0] = new BfsEntryV2 { V1Index = 0u, Shift = (byte)rootShift };
            int qHead = 0, qTail = 1;
            int leafCursor = 0;

            while (qHead < qTail)
            {
                BfsEntryV2 cur = rentedQ[qHead];
                Tree64Node n = stitchedV1Nodes[(int)cur.V1Index];
                ulong cm = n.ChildMask;
                int childCnt = Tree64BitOps.PopCount(cm);
                uint newFirstChild = 0u;

                if (childCnt > 0)
                {
                    if (cur.Shift == 2)
                    {
                        newFirstChild = (uint)leafCursor;
                        int v1Start = (int)n.FirstChildIndex;
                        for (int c = 0; c < childCnt; c++)
                        {
                            Tree64Node ln = stitchedV1Nodes[v1Start + c];
                            rentedLeaf[leafCursor++] = new Tree64LeafNodeV2(
                                ln.LeafMask, ln.FirstValueIndex, (uint)Tree64BitOps.PopCount(ln.LeafMask));
                        }
                    }
                    else
                    {
                        newFirstChild = (uint)qTail;
                        byte nextShift = (byte)(cur.Shift - 2);
                        uint v1Start = n.FirstChildIndex;
                        for (int c = 0; c < childCnt; c++)
                            rentedQ[qTail++] = new BfsEntryV2 { V1Index = v1Start + (uint)c, Shift = nextShift };
                    }
                }

                rentedInt[qHead++] = new Tree64InternalNodeV2(cm, n.LeafMask, newFirstChild, n.FirstValueIndex);
            }

            int internalCount = qHead;
            int leafCount = leafCursor;
            int totalBytes = ComputeTreeV2ByteLength(internalCount, leafCount, runningValues, out int leafOffset, out int valuesOffset);

            Span<byte> encoded;
            if (fin.AllocateOwned != 0)
            {
                ctx.OwnedResult = AllocatePacketBytes(totalBytes);
                encoded = ctx.OwnedResult;
            }
            else
            {
                if (fin.DstLength < totalBytes) return false;
                encoded = new Span<byte>(fin.DstPtr, totalBytes);
            }

            Tree64Codec.WriteHeaderV2(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                (uint)internalCount, (uint)leafCount, (uint)leafOffset, (uint)runningValues, (uint)valuesOffset);

            WriteInternalsAndLeavesV2(encoded, rentedInt.AsSpan(0, internalCount), rentedLeaf.AsSpan(0, leafCount), leafOffset);

            int rawLeafEnd = leafOffset + leafCount * Tree64LeafNodeV2.ByteSize;
            if (valuesOffset > rawLeafEnd)
                encoded.Slice(rawLeafEnd, valuesOffset - rawLeafEnd).Clear();

            int rawValEnd = valuesOffset + runningValues * ValueSize;
            if (totalBytes > rawValEnd)
                encoded.Slice(rawValEnd, totalBytes - rawValEnd).Clear();

            fin.ValuesOffset = valuesOffset;
            fin.BytesWritten = totalBytes;
            fin.IsV2 = 1;

            if (BitConverter.IsLittleEndian)
            {
                if (rootLeafValues.Length > 0)
                    MemoryMarshal.AsBytes(rootLeafValues).CopyTo(encoded.Slice(valuesOffset, rootLeafValues.Length * ValueSize));

                runPhase2 = activeCount > 0 && runningValues > rootLeafValues.Length;
            }
            else
            {
                for (int i = 0; i < rootLeafValues.Length; i++)
                    WriteValueUnchecked(encoded, valuesOffset, i, rootLeafValues[i]);
                var meta = fin.Meta;
                var taskValBase = fin.TaskValBase;
                for (int a = 0; a < activeCount; a++)
                {
                    int task = activeTasks[a];
                    ref readonly var tm = ref meta[task];
                    int vc = tm.ValueCount;
                    if (vc <= 0) continue;
                    int vb = (int)taskValBase[task];
                    var slab = ctx.Lanes[tm.Lane]!;
                    int ti = tm.LaneTaskIdx;
                    int vOff = slab.TaskValOffs[ti];
                    ReadOnlySpan<T> srcVals = vOff < 0
                        ? slab.OverflowValues[ti]!.AsSpan(0, vc)
                        : slab.Values.AsSpan(vOff, vc);
                    for (int i = 0; i < vc; i++)
                        WriteValueUnchecked(encoded, valuesOffset, vb + i, srcVals[i]);
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<BfsEntryV2>.Shared.Return(rentedQ);
            ArrayPool<Tree64InternalNodeV2>.Shared.Return(rentedInt);
            ArrayPool<Tree64LeafNodeV2>.Shared.Return(rentedLeaf);
        }
    }

    private static void WriteInternalsAndLeavesV2(
        Span<byte> encoded,
        ReadOnlySpan<Tree64InternalNodeV2> internals,
        ReadOnlySpan<Tree64LeafNodeV2> leaves,
        int leafOffset)
    {
        if (BitConverter.IsLittleEndian)
        {
            if (internals.Length > 0)
                MemoryMarshal.AsBytes(internals).CopyTo(encoded.Slice(Tree64Codec.HeaderSizeV2, internals.Length * Tree64InternalNodeV2.ByteSize));
            if (leaves.Length > 0)
                MemoryMarshal.AsBytes(leaves).CopyTo(encoded.Slice(leafOffset, leaves.Length * Tree64LeafNodeV2.ByteSize));
        }
        else
        {
            for (int i = 0; i < internals.Length; i++)
                WriteInternalNodeV2Unchecked(encoded, i, in internals[i]);
            for (int i = 0; i < leaves.Length; i++)
                WriteLeafNodeV2Unchecked(encoded, leafOffset, i, in leaves[i]);
        }
    }

    private static void ClearAndCopyValuesV2(Span<byte> encoded, int rawLeafEnd, int valuesOffset, int totalBytes, ReadOnlySpan<T> values)
    {
        if (valuesOffset > rawLeafEnd)
            encoded.Slice(rawLeafEnd, valuesOffset - rawLeafEnd).Clear();
        int rawValEnd = valuesOffset + values.Length * ValueSize;
        if (totalBytes > rawValEnd)
            encoded.Slice(rawValEnd, totalBytes - rawValEnd).Clear();

        if (values.Length == 0) return;
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(values).CopyTo(encoded.Slice(valuesOffset, values.Length * ValueSize));
        }
        else
        {
            for (int i = 0; i < values.Length; i++)
                WriteValueUnchecked(encoded, valuesOffset, i, values[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteInternalNodeV2Unchecked(Span<byte> destination, int index, in Tree64InternalNodeV2 node)
    {
        int off = Tree64Codec.HeaderSizeV2 + (index << 5);
        if (BitConverter.IsLittleEndian)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), off), node);
            return;
        }
        var s = destination.Slice(off, Tree64InternalNodeV2.ByteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(s, node.ChildMaskLo);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4, 4), node.ChildMaskHi);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), node.LeafMaskLo);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12, 4), node.LeafMaskHi);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16, 4), node.FirstChildIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20, 4), node.FirstValueIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24, 4), node.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(28, 4), node.Reserved);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLeafNodeV2Unchecked(Span<byte> destination, int leafOffset, int index, in Tree64LeafNodeV2 node)
    {
        int off = leafOffset + (index << 4);
        if (BitConverter.IsLittleEndian)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), off), node);
            return;
        }
        var s = destination.Slice(off, Tree64LeafNodeV2.ByteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(s, node.LeafMaskLo);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4, 4), node.LeafMaskHi);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), node.FirstValueIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12, 4), node.ValuePopCount);
    }

    // -------------------------------------------------------------------------
    // Format v2 Validation (IsWellFormedV2Body)
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool IsWellFormedV2Body(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint internalCount,
        uint leafCount,
        uint leafNodesOffset,
        uint valueCount,
        uint valuesOffset)
    {
        // Reserved header bytes [24..31] must be zero.
        if (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(24, 8)) != 0UL)
            return false;

        switch (kind)
        {
            case Tree64StorageKind.Empty:
                return internalCount == 0u && leafCount == 0u && valueCount == 0u
                    && leafNodesOffset == Tree64Codec.HeaderSizeV2
                    && valuesOffset == Tree64Codec.HeaderSizeV2
                    && data.Length == Tree64Codec.HeaderSizeV2;

            case Tree64StorageKind.Uniform:
            {
                int expected = Tree64Codec.HeaderSizeV2 + Tree64Codec.AlignUp(ValueSize, 4);
                if (internalCount != 0u || leafCount != 0u || valueCount != 1u
                    || leafNodesOffset != Tree64Codec.HeaderSizeV2
                    || valuesOffset != Tree64Codec.HeaderSizeV2
                    || data.Length != expected)
                    return false;
                T val = ReadValueUnchecked(data, valuesOffset, 0);
                return !IsZero(in val);
            }

            case Tree64StorageKind.Dense:
            {
                if (levels > Octree.MaxLevels) return false;
                long voxels = 1L << (levels * 3);
                long expected = Tree64Codec.HeaderSizeV2 + ((voxels * ValueSize + 3L) & ~3L);
                return internalCount == 0u && leafCount == 0u && valueCount == (uint)voxels
                    && leafNodesOffset == Tree64Codec.HeaderSizeV2
                    && valuesOffset == Tree64Codec.HeaderSizeV2
                    && data.Length == expected;
            }

            case Tree64StorageKind.Tree:
            {
                if (levels == 0) return false;
                long expectedLeafOff = Tree64Codec.HeaderSizeV2 + (long)internalCount * Tree64InternalNodeV2.ByteSize;
                if (leafNodesOffset != expectedLeafOff) return false;
                long rawLeafEnd = expectedLeafOff + (long)leafCount * Tree64LeafNodeV2.ByteSize;
                long expectedValOff = (rawLeafEnd + (ValueAlignmentV2 - 1)) & ~(long)(ValueAlignmentV2 - 1);
                long expectedTotal = (expectedValOff + (long)valueCount * ValueSize + 3L) & ~3L;
                if (valuesOffset != expectedValOff || data.Length != expectedTotal)
                    return false;

                int rootShift = Tree64Codec.RootShift(levels);
                if (rootShift == 0)
                {
                    if (internalCount != 0u || leafCount != 1u) return false;
                    var leaf0 = Tree64Codec.ReadLeafNodeV2Unchecked(data, leafNodesOffset, 0u);
                    ulong activeMask0 = Tree64Codec.RootActiveMask(levels);
                    if ((leaf0.LeafMask & ~activeMask0) != 0UL) return false;
                    uint pop0 = (uint)Tree64BitOps.PopCount(leaf0.LeafMask);
                    return leaf0.ValuePopCount == pop0 && leaf0.FirstValueIndex == 0u && pop0 == valueCount;
                }

                if (internalCount == 0u) return false;
                return ValidateTreeV2Iterative(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
            }

            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ValidateLeafRangeV2Monotonic(
        ref byte dataRef,
        uint leafNodesOffset,
        uint firstLeaf,
        int leafNodeCount,
        uint valueCount,
        ref uint nextValLo,
        ref uint nextValHi)
    {
        // Returns: 1 = ok, 0 = invalid tree, -1 = non-monotonic layout (fall back to bitset validator).
        nuint lOff = (nuint)leafNodesOffset + ((nuint)firstLeaf << 4);
        nuint lEnd = lOff + ((nuint)(uint)leafNodeCount << 4);
        uint lo = nextValLo;
        uint hi = nextValHi;
        for (; lOff < lEnd; lOff += Tree64LeafNodeV2.ByteSize)
        {
            ref byte lr = ref Unsafe.Add(ref dataRef, lOff);
            ulong lm = Unsafe.ReadUnaligned<ulong>(ref lr);
            uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
            uint pc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 12));
            uint pop = (uint)Tree64BitOps.PopCount(lm);
            if (pc != pop)
                return 0;
            if (pop != 0u)
            {
                if ((ulong)fv + pop > valueCount)
                    return 0;
                if (fv == lo && pop <= hi - lo)
                    lo = fv + pop;
                else if (pop <= hi - lo && fv == hi - pop)
                    hi = fv;
                else
                    return -1;
            }
        }
        nextValLo = lo;
        nextValHi = hi;
        return 1;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool ValidateTreeV2Iterative(
        ReadOnlySpan<byte> data,
        int levels,
        uint internalCount,
        uint leafCount,
        uint leafNodesOffset,
        uint valueCount)
    {
        // Zero-allocation, zero-bitset, zero-localloc double-ended monotonic validator (ALG-01/ALG-05/JIT-03b).
        // Non-monotonic (e.g., GPU atomic-allocated) or big-endian layouts fall back to exact bitsets cleanly.
        if (!BitConverter.IsLittleEndian)
            return ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);

        ref byte dataRef = ref MemoryMarshal.GetReference(data);

        uint nextIntLo = 1u;
        uint nextIntHi = internalCount;
        uint nextLeafLo = 0u;
        uint nextLeafHi = leafCount;
        uint nextValLo = 0u;
        uint nextValHi = valueCount;

        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Tree64ValidateFrameStack8 stack);
        ref Tree64ValidateFrame stackRef = ref Unsafe.As<Tree64ValidateFrameStack8, Tree64ValidateFrame>(ref stack);
        stackRef = new Tree64ValidateFrame { Cur = 0u, End = 1u, Shift = rootShift };
#else
        Span<uint> stackStart = stackalloc uint[8];
        Span<uint> stackEnd = stackalloc uint[8];
        Span<int> stackShift = stackalloc int[8];
        ref uint scRef = ref MemoryMarshal.GetReference(stackStart);
        ref uint seRef = ref MemoryMarshal.GetReference(stackEnd);
        ref int ssRef = ref MemoryMarshal.GetReference(stackShift);
        scRef = 0u;
        seRef = 1u;
        ssRef = rootShift;
#endif
        int sp = 1;

        while (sp > 0)
        {
            nuint top = (nuint)(uint)(sp - 1);
#if NET10_0_OR_GREATER
            ref Tree64ValidateFrame f = ref Unsafe.Add(ref stackRef, top);
            uint curStart = f.Cur;
            uint curEnd = f.End;
            int shift = f.Shift;
#else
            uint curStart = Unsafe.Add(ref scRef, top);
            uint curEnd = Unsafe.Add(ref seRef, top);
            int shift = Unsafe.Add(ref ssRef, top);
#endif

            if (shift == 2)
            {
                sp--;
                for (uint nodeIdx = curStart; nodeIdx < curEnd; nodeIdx++)
                {
                    ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
                    ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
                    ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                    uint reserved = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 28));
                    if (reserved != 0u) return false;

                    ulong activeMask = nodeIdx == 0u ? rootMask : Tree64Codec.FullActiveMask;
                    if ((childMask & leafMask) != 0UL || ((childMask | leafMask) & ~activeMask) != 0UL)
                        return false;

                    int lc = Tree64BitOps.PopCount(leafMask);
                    uint firstVal = 0u;
                    bool claimedCoarse = false;
                    if (lc > 0)
                    {
                        firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                        if ((ulong)firstVal + (ulong)lc > valueCount) return false;
                        claimedCoarse = TryClaimMonotonicRange(firstVal, (uint)lc, ref nextValLo, ref nextValHi);
                    }

                    int cc = Tree64BitOps.PopCount(childMask);
                    if (cc > 0)
                    {
                        uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                        if ((ulong)firstChild + (ulong)cc > leafCount) return false;
                        if (!TryClaimMonotonicRange(firstChild, (uint)cc, ref nextLeafLo, ref nextLeafHi))
                            return ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
                        int status = ValidateLeafRangeV2Monotonic(ref dataRef, leafNodesOffset, firstChild, cc, valueCount, ref nextValLo, ref nextValHi);
                        if (status <= 0)
                            return status < 0 && ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
                    }

                    if (lc > 0 && !claimedCoarse)
                    {
                        if (!TryClaimMonotonicRange(firstVal, (uint)lc, ref nextValLo, ref nextValHi))
                            return ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
                    }
                }
                continue;
            }

            uint nodeIdxHi = curStart;
            if (nodeIdxHi + 1u < curEnd)
            {
#if NET10_0_OR_GREATER
                f.Cur = nodeIdxHi + 1u;
#else
                Unsafe.Add(ref scRef, top) = nodeIdxHi + 1u;
#endif
            }
            else
            {
                sp--;
            }

            ref byte hnr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdxHi << 5));
            ulong cmHi = Unsafe.ReadUnaligned<ulong>(ref hnr);
            ulong lmHi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hnr, 8));
            uint resHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref hnr, 28));
            if (resHi != 0u) return false;

            ulong amHi = nodeIdxHi == 0u ? rootMask : Tree64Codec.FullActiveMask;
            if ((cmHi & lmHi) != 0UL || ((cmHi | lmHi) & ~amHi) != 0UL)
                return false;

            int lcHi = Tree64BitOps.PopCount(lmHi);
            if (lcHi > 0)
            {
                uint fvHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref hnr, 20));
                if ((ulong)fvHi + (ulong)lcHi > valueCount) return false;
                if (!TryClaimMonotonicRange(fvHi, (uint)lcHi, ref nextValLo, ref nextValHi))
                    return ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
            }

            int ccHi = Tree64BitOps.PopCount(cmHi);
            if (ccHi > 0)
            {
                uint fcHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref hnr, 16));
                if (fcHi == 0u || (ulong)fcHi + (ulong)ccHi > internalCount) return false;
                if (!TryClaimMonotonicRange(fcHi, (uint)ccHi, ref nextIntLo, ref nextIntHi))
                    return ValidateTreeV2BitsetFallback(data, levels, internalCount, leafCount, leafNodesOffset, valueCount);
                if (sp >= 8) return false;
                nuint push = (nuint)(uint)sp;
#if NET10_0_OR_GREATER
                Unsafe.Add(ref stackRef, push) = new Tree64ValidateFrame
                {
                    Cur = fcHi,
                    End = fcHi + (uint)ccHi,
                    Shift = shift - 2
                };
#else
                Unsafe.Add(ref scRef, push) = fcHi;
                Unsafe.Add(ref seRef, push) = fcHi + (uint)ccHi;
                Unsafe.Add(ref ssRef, push) = shift - 2;
#endif
                sp++;
            }
        }

        return nextIntLo == nextIntHi && nextLeafLo == nextLeafHi && nextValLo == nextValHi;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ValidateTreeV2BitsetFallback(
        ReadOnlySpan<byte> data,
        int levels,
        uint internalCount,
        uint leafCount,
        uint leafNodesOffset,
        uint valueCount)
    {
        int valMaskWords = (int)(((ulong)valueCount + 63UL) >> 6);
        ulong[]? rentedInt = null;
        ulong[]? rentedLeaf = null;
        ulong[]? rentedVal = null;

        Span<ulong> visitedVals = valMaskWords == 0
            ? Span<ulong>.Empty
            : (valMaskWords <= 64
                ? stackalloc ulong[64].Slice(0, valMaskWords)
                : (rentedVal = ArrayPool<ulong>.Shared.Rent(valMaskWords)).AsSpan(0, valMaskWords));
        visitedVals.Clear();

        // Keep stack frame < 1 KiB (no __chkstk probe!). Track monotonic internal & leaf cursors first (ALG-05);
        // allocate visitedInt / visitedLeaf bitsets lazily only if non-monotonic (e.g. GPU atomic-allocated) indices occur.
        uint nextExpectedInt = 1u;
        uint nextExpectedLeaf = 0u;
        bool intMonotonic = true;
        bool leafMonotonic = true;

        try
        {
            ref byte dataRef = ref MemoryMarshal.GetReference(data);
            ref ulong valBitsRef = ref MemoryMarshal.GetReference(visitedVals);

            Span<uint> stackStart = stackalloc uint[8];
            Span<uint> stackEnd = stackalloc uint[8];
            Span<int> stackShift = stackalloc int[8];
            ref uint scRef = ref MemoryMarshal.GetReference(stackStart);
            ref uint seRef = ref MemoryMarshal.GetReference(stackEnd);
            ref int ssRef = ref MemoryMarshal.GetReference(stackShift);

            uint visitedIntCount = 1u;
            uint visitedLeafCount = 0u;
            uint totalValues = 0u;

            int rootShift = Tree64Codec.RootShift(levels);
            ulong rootMask = Tree64Codec.RootActiveMask(levels);

            scRef = 0u;
            seRef = 1u;
            ssRef = rootShift;
            int sp = 1;

            while (sp > 0)
            {
                nuint top = (nuint)(uint)(sp - 1);
                uint curStart = Unsafe.Add(ref scRef, top);
                uint curEnd = Unsafe.Add(ref seRef, top);
                int shift = Unsafe.Add(ref ssRef, top);

                if (shift == 2)
                {
                    // Stream entire shift==2 sibling range tightly (contiguous 32-byte internal nodes).
                    sp--;
                    for (uint nodeIdx = curStart; nodeIdx < curEnd; nodeIdx++)
                    {
                        ulong childMask, leafMask;
                        uint firstChild, firstVal, reserved;
                        if (BitConverter.IsLittleEndian)
                        {
                            ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
                            childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
                            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                            firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                            reserved = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 28));
                        }
                        else
                        {
                            var n = Tree64Codec.ReadInternalNodeV2Unchecked(data, nodeIdx);
                            childMask = n.ChildMask; leafMask = n.LeafMask;
                            firstChild = n.FirstChildIndex; firstVal = n.FirstValueIndex; reserved = n.Reserved;
                        }

                        if (reserved != 0u) return false;
                        ulong activeMask = nodeIdx == 0u ? rootMask : Tree64Codec.FullActiveMask;
                        if ((childMask & leafMask) != 0UL || ((childMask | leafMask) & ~activeMask) != 0UL)
                            return false;

                        int lc = Tree64BitOps.PopCount(leafMask);
                        if (lc > 0)
                        {
                            if ((ulong)firstVal + (ulong)lc > valueCount) return false;
                            if (!TryMarkContiguousRange64(ref valBitsRef, firstVal, lc)) return false;
                            totalValues += (uint)lc;
                        }

                        int cc = Tree64BitOps.PopCount(childMask);
                        if (cc > 0)
                        {
                            if ((ulong)firstChild + (ulong)cc > leafCount) return false;
                            if (leafMonotonic && firstChild == nextExpectedLeaf)
                            {
                                nextExpectedLeaf += (uint)cc;
                            }
                            else
                            {
                                if (leafMonotonic)
                                {
                                    leafMonotonic = false;
                                    int lWords = (int)(((ulong)leafCount + 63UL) >> 6);
                                    rentedLeaf = ArrayPool<ulong>.Shared.Rent(lWords);
                                    rentedLeaf.AsSpan(0, lWords).Clear();
                                    MarkPrefixBits(rentedLeaf, nextExpectedLeaf);
                                }
                                if (!TryMarkContiguousRange64(ref MemoryMarshal.GetReference(rentedLeaf.AsSpan()), firstChild, cc))
                                    return false;
                            }
                            visitedLeafCount += (uint)cc;
                        }
                    }
                    continue;
                }

                uint nodeIdxHi = curStart;
                if (nodeIdxHi + 1u < curEnd)
                    Unsafe.Add(ref scRef, top) = nodeIdxHi + 1u;
                else
                    sp--;

                ulong cmHi, lmHi;
                uint fcHi, fvHi, resHi;
                if (BitConverter.IsLittleEndian)
                {
                    ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdxHi << 5));
                    cmHi = Unsafe.ReadUnaligned<ulong>(ref nr);
                    lmHi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                    fcHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                    fvHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                    resHi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 28));
                }
                else
                {
                    var n = Tree64Codec.ReadInternalNodeV2Unchecked(data, nodeIdxHi);
                    cmHi = n.ChildMask; lmHi = n.LeafMask;
                    fcHi = n.FirstChildIndex; fvHi = n.FirstValueIndex; resHi = n.Reserved;
                }

                if (resHi != 0u) return false;
                ulong amHi = nodeIdxHi == 0u ? rootMask : Tree64Codec.FullActiveMask;
                if ((cmHi & lmHi) != 0UL || ((cmHi | lmHi) & ~amHi) != 0UL)
                    return false;

                int lcHi = Tree64BitOps.PopCount(lmHi);
                if (lcHi > 0)
                {
                    if ((ulong)fvHi + (ulong)lcHi > valueCount) return false;
                    if (!TryMarkContiguousRange64(ref valBitsRef, fvHi, lcHi)) return false;
                    totalValues += (uint)lcHi;
                }

                int ccHi = Tree64BitOps.PopCount(cmHi);
                if (ccHi > 0)
                {
                    if (fcHi == 0u || (ulong)fcHi + (ulong)ccHi > internalCount) return false;
                    if (intMonotonic && fcHi == nextExpectedInt)
                    {
                        nextExpectedInt += (uint)ccHi;
                    }
                    else
                    {
                        if (intMonotonic)
                        {
                            intMonotonic = false;
                            int iWords = (int)(((ulong)internalCount + 63UL) >> 6);
                            rentedInt = ArrayPool<ulong>.Shared.Rent(iWords);
                            rentedInt.AsSpan(0, iWords).Clear();
                            MarkPrefixBits(rentedInt, nextExpectedInt);
                        }
                        if (!TryMarkContiguousRange64(ref MemoryMarshal.GetReference(rentedInt.AsSpan()), fcHi, ccHi))
                            return false;
                    }
                    visitedIntCount += (uint)ccHi;
                    if (sp >= 8) return false;
                    nuint push = (nuint)(uint)sp;
                    Unsafe.Add(ref scRef, push) = fcHi;
                    Unsafe.Add(ref seRef, push) = fcHi + (uint)ccHi;
                    Unsafe.Add(ref ssRef, push) = shift - 2;
                    sp++;
                }
            }

            if (visitedIntCount != internalCount || visitedLeafCount != leafCount)
                return false;

            // Single tight linear sweep across all 16-byte leaf nodes (4 leaves per 64B cache line, 0 splits!).
            if (leafCount > 0u)
            {
                if (BitConverter.IsLittleEndian)
                {
                    nuint lOff = (nuint)leafNodesOffset;
                    nuint lEnd = lOff + ((nuint)leafCount << 4);
                    for (; lOff < lEnd; lOff += Tree64LeafNodeV2.ByteSize)
                    {
                        ref byte lr = ref Unsafe.Add(ref dataRef, lOff);
                        ulong lm = Unsafe.ReadUnaligned<ulong>(ref lr);
                        uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
                        uint pc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 12));
                        int pop = Tree64BitOps.PopCount(lm);
                        if (pc != (uint)pop) return false;
                        if (pop > 0)
                        {
                            if ((ulong)fv + (ulong)pop > valueCount) return false;
                            if (!TryMarkContiguousRange64(ref valBitsRef, fv, pop)) return false;
                            totalValues += (uint)pop;
                        }
                    }
                }
                else
                {
                    for (uint i = 0; i < leafCount; i++)
                    {
                        var ln = Tree64Codec.ReadLeafNodeV2Unchecked(data, leafNodesOffset, i);
                        int pop = Tree64BitOps.PopCount(ln.LeafMask);
                        if (ln.ValuePopCount != (uint)pop) return false;
                        if (pop > 0)
                        {
                            if ((ulong)ln.FirstValueIndex + (ulong)pop > valueCount) return false;
                            if (!TryMarkContiguousRange64(ref valBitsRef, ln.FirstValueIndex, pop)) return false;
                            totalValues += (uint)pop;
                        }
                    }
                }
            }

            return totalValues == valueCount;
        }
        finally
        {
            if (rentedInt is not null) ArrayPool<ulong>.Shared.Return(rentedInt);
            if (rentedLeaf is not null) ArrayPool<ulong>.Shared.Return(rentedLeaf);
            if (rentedVal is not null) ArrayPool<ulong>.Shared.Return(rentedVal);
        }
    }

    private static void MarkPrefixBits(ulong[] bitset, uint count)
    {
        int fullWords = (int)(count >> 6);
        for (int w = 0; w < fullWords; w++) bitset[w] = ulong.MaxValue;
        int rem = (int)(count & 63u);
        if (rem != 0) bitset[fullWords] = (1UL << rem) - 1UL;
    }

    // -------------------------------------------------------------------------
    // Format v2 Fast Point Lookup (GetTrustedV2 / GetTreeTrustedV2)
    // Power-of-two << 5 internal / << 4 leaf shifts, zero 64B cache-line splits!
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T GetTrustedV2(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset,
        int x,
        int y,
        int z,
        out int lodLevel)
    {
        if (kind == Tree64StorageKind.Tree)
            return GetTreeTrustedV2(ref dataRef, levels, leafNodesOffset, valuesOffset, (uint)x, (uint)y, (uint)z, out lodLevel);
        return GetNonTreeTrusted(ref dataRef, levels, kind, valuesOffset, x, y, z, out lodLevel);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T GetTreeTrustedV2(
        ref byte dataRef,
        int levels,
        uint leafNodesOffset,
        uint valuesOffset,
        uint ux,
        uint uy,
        uint uz,
        out int lodLevel)
    {
        if (!BitConverter.IsLittleEndian)
            return GetTreeTrustedV2BigEndian(ref dataRef, levels, leafNodesOffset, valuesOffset, (int)ux, (int)uy, (int)uz, out lodLevel);

        int s = Tree64Codec.RootShift(levels);
        if (s == 0)
        {
            // levels <= 2: root is single 16-byte leaf node at offset 32.
            lodLevel = 0;
            ref byte lr = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset);
            ulong lm = Unsafe.ReadUnaligned<ulong>(ref lr);
            int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
            if ((lm & (1UL << lb)) != 0UL)
            {
                uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
                return ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(lm, lb));
            }
            return default;
        }

        nuint nodeOff = Tree64Codec.HeaderSizeV2;
        while (true)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, nodeOff);
            ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
            ulong bit = 1UL << b;

            if ((childMask & bit) != 0UL)
            {
                uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                uint childIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                if (s == 2)
                {
                    // Jump directly to 16-byte cache-line-aligned leaf node (zero ChildMask load, single << 4 shift!).
                    lodLevel = 0;
                    ref byte lr = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset + ((nuint)childIdx << 4));
                    ulong lMask = Unsafe.ReadUnaligned<ulong>(ref lr);
                    int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
                    if ((lMask & (1UL << lb)) != 0UL)
                    {
                        uint lFv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
                        return ReadValueUnchecked(ref dataRef, valuesOffset, lFv + (uint)Tree64BitOps.PopCountPrefix(lMask, lb));
                    }
                    return default;
                }
                nodeOff = (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)childIdx << 5);
                s -= 2;
                continue;
            }

            lodLevel = s;
            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            if ((leafMask & bit) != 0UL)
            {
                uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                return ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b));
            }
            return default;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T GetTreeTrustedV2BigEndian(
        ref byte dataRef, int levels, uint leafNodesOffset, uint valuesOffset, int x, int y, int z, out int lodLevel)
    {
        int s = Tree64Codec.RootShift(levels);
        if (s == 0)
        {
            lodLevel = 0;
            var slice = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, (int)leafNodesOffset), Tree64LeafNodeV2.ByteSize);
            ulong lm = BinaryPrimitives.ReadUInt32LittleEndian(slice) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
            int lb = ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
            if ((lm & (1UL << lb)) != 0UL)
            {
                uint fv = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4));
                return ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(lm, lb));
            }
            return default;
        }

        uint nodeIndex = 0u;
        while (true)
        {
            var slice = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, Tree64Codec.HeaderSizeV2 + (int)(nodeIndex << 5)), Tree64InternalNodeV2.ByteSize);
            ulong childMask = BinaryPrimitives.ReadUInt32LittleEndian(slice) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
            int b = (((x >> s) & 3) << 4) | (((y >> s) & 3) << 2) | ((z >> s) & 3);
            ulong bit = 1UL << b;
            if ((childMask & bit) != 0UL)
            {
                uint fc = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(16, 4));
                uint childIdx = fc + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                if (s == 2)
                {
                    lodLevel = 0;
                    var lSlice = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, (int)leafNodesOffset + (int)(childIdx << 4)), Tree64LeafNodeV2.ByteSize);
                    ulong lm = BinaryPrimitives.ReadUInt32LittleEndian(lSlice) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(lSlice.Slice(4, 4)) << 32);
                    int lb = ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
                    if ((lm & (1UL << lb)) != 0UL)
                    {
                        uint fv = BinaryPrimitives.ReadUInt32LittleEndian(lSlice.Slice(8, 4));
                        return ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(lm, lb));
                    }
                    return default;
                }
                nodeIndex = childIdx;
                s -= 2;
                continue;
            }
            lodLevel = s;
            ulong leafMask = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4)) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4)) << 32);
            if ((leafMask & bit) != 0UL)
            {
                uint fv = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(20, 4));
                return ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(leafMask, b));
            }
            return default;
        }
    }

    // -------------------------------------------------------------------------
    // Format v2 GetBatch (Adaptive Coherent Brick-Cache + 4-Way Lockstep MLP)
    // -------------------------------------------------------------------------

    internal static void GetBatchTrustedV2(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset,
        ReadOnlySpan<int> xs,
        ReadOnlySpan<int> ys,
        ReadOnlySpan<int> zs,
        Span<T> destination,
        Span<int> lodLevels,
        bool writeLod)
    {
        int n = xs.Length;
        if (ys.Length != n || zs.Length != n)
            throw new ArgumentException("Coordinate spans must have identical lengths.");
        if (destination.Length < n)
            throw new ArgumentException("Destination span is smaller than coordinate count.", nameof(destination));
        if (writeLod && lodLevels.Length < n)
            throw new ArgumentException("LOD output span is smaller than coordinate count.", nameof(lodLevels));
        if (n == 0)
            return;

        uint uSide = 1u << levels;
        ref int xRef = ref MemoryMarshal.GetReference(xs);
        ref int yRef = ref MemoryMarshal.GetReference(ys);
        ref int zRef = ref MemoryMarshal.GetReference(zs);
        ref T dstRef = ref MemoryMarshal.GetReference(destination);
        int dummyLod = 0;
        ref int lodRef = ref (writeLod ? ref MemoryMarshal.GetReference(lodLevels) : ref dummyLod);

        if (kind != Tree64StorageKind.Tree)
        {
            GetBatchNonTreeTrusted(ref dataRef, levels, uSide, kind, valuesOffset,
                ref xRef, ref yRef, ref zRef, destination, lodLevels, n, writeLod);
            return;
        }

        nuint uLen = (nuint)(uint)n;
        ValidateCoordsBatch(ref xRef, ref yRef, ref zRef, uLen, uSide);

        int rootShift = Tree64Codec.RootShift(levels);
        if (!BitConverter.IsLittleEndian || rootShift == 0)
        {
            for (nuint i = 0; i < uLen; i++)
            {
                T v = GetTreeTrustedV2(ref dataRef, levels, leafNodesOffset, valuesOffset,
                    (uint)Unsafe.Add(ref xRef, i), (uint)Unsafe.Add(ref yRef, i), (uint)Unsafe.Add(ref zRef, i), out int lod);
                Unsafe.Add(ref dstRef, i) = v;
                if (writeLod) Unsafe.Add(ref lodRef, i) = lod;
            }
            return;
        }

        if (n >= 8)
        {
            int sameCount = 0;
            for (nuint i = 1; i < 8; i++)
            {
                int diff = (Unsafe.Add(ref xRef, i) ^ Unsafe.Add(ref xRef, i - 1))
                         | (Unsafe.Add(ref yRef, i) ^ Unsafe.Add(ref yRef, i - 1))
                         | (Unsafe.Add(ref zRef, i) ^ Unsafe.Add(ref zRef, i - 1));
                if ((diff & ~3) == 0) sameCount++;
            }

            if (sameCount >= 3)
            {
#if NET10_0_OR_GREATER
                if (!writeLod && Sse41.IsSupported)
                {
                    ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
                    GetTreeBatchCoherentSimd4V2(ref dataRef, rootShift, leafNodesOffset, ref valBase,
                        ref xRef, ref yRef, ref zRef, ref dstRef, uLen);
                    return;
                }
#endif
                if (writeLod)
                    GetTreeBatchCoherentV2<WriteLodPolicy>(ref dataRef, rootShift, leafNodesOffset, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                else
                    GetTreeBatchCoherentV2<NoLodPolicy>(ref dataRef, rootShift, leafNodesOffset, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                return;
            }

            if (n >= 16)
            {
                if (writeLod)
                    GetTreeBatchRandom4WayV2<WriteLodPolicy>(ref dataRef, rootShift, leafNodesOffset, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                else
                    GetTreeBatchRandom4WayV2<NoLodPolicy>(ref dataRef, rootShift, leafNodesOffset, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                return;
            }
        }

        for (nuint i = 0; i < uLen; i++)
        {
            T v = GetTreeTrustedV2(ref dataRef, levels, leafNodesOffset, valuesOffset,
                (uint)Unsafe.Add(ref xRef, i), (uint)Unsafe.Add(ref yRef, i), (uint)Unsafe.Add(ref zRef, i), out int lod);
            Unsafe.Add(ref dstRef, i) = v;
            if (writeLod) Unsafe.Add(ref lodRef, i) = lod;
        }
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchCoherentSimd4V2(
        ref byte dataRef, int rootShift, uint leafNodesOffset, ref T valBase,
        ref int xRef, ref int yRef, ref int zRef, ref T dstRef, nuint len)
    {
        ref T cachedVals = ref valBase;
        ulong cachedMask = 0UL;
        T cachedUniform = default;
        CoherentBrickMissState miss = default;

        ref uint uxRef = ref Unsafe.As<int, uint>(ref xRef);
        ref uint uyRef = ref Unsafe.As<int, uint>(ref yRef);
        ref uint uzRef = ref Unsafe.As<int, uint>(ref zRef);
        Vector128<uint> vThree = Vector128.Create(3u);
        Vector128<uint> vSeqZ = Vector128.Create(0u, 1u, 2u, 3u);
        Vector128<uint> vCX = Vector128.Create(uint.MaxValue);
        Vector128<uint> vCY = Vector128<uint>.Zero;
        Vector128<uint> vCZ = Vector128<uint>.Zero;
        Vector128<uint> vCmpMask = Vector128.Create(~3u);

        nuint i = 0;
        nuint limit4 = len - 3;
        while (i < limit4)
        {
            Vector128<uint> vx = Vector128.LoadUnsafe(ref uxRef, i);
            Vector128<uint> vy = Vector128.LoadUnsafe(ref uyRef, i);
            Vector128<uint> vz = Vector128.LoadUnsafe(ref uzRef, i);

            Vector128<uint> diff = ((vx ^ vCX) | (vy ^ vCY) | (vz ^ vCZ)) & vCmpMask;
            if (!Sse41.TestZ(diff, diff))
            {
                uint x0 = vx.GetElement(0), y0 = vy.GetElement(0), z0 = vz.GetElement(0);
                ResolveCoherentBrickV2(ref dataRef, ref valBase, rootShift, leafNodesOffset, x0, y0, z0, ref miss);
                cachedMask = miss.LeafMask;
                vCX = Vector128.Create(x0);
                vCY = Vector128.Create(y0);
                vCZ = Vector128.Create(z0);
                if (cachedMask != 0UL)
                {
                    cachedVals = ref Unsafe.Add(ref valBase, (nuint)miss.FirstVal);
                    vCmpMask = Vector128.Create(~3u);
                }
                else
                {
                    cachedUniform = miss.UniformVal;
                    vCmpMask = Vector128.Create(miss.Lod > 0 ? miss.CoarseMask : ~3u);
                }

                diff = ((vx ^ vCX) | (vy ^ vCY) | (vz ^ vCZ)) & vCmpMask;
                if (!Sse41.TestZ(diff, diff))
                {
                    T v0;
                    if (cachedMask == 0UL) v0 = cachedUniform;
                    else
                    {
                        int lb = (int)(((x0 & 3u) << 4) | ((y0 & 3u) << 2) | (z0 & 3u));
                        v0 = (cachedMask & (1UL << lb)) != 0UL
                            ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, lb))
                            : default;
                    }
                    Unsafe.Add(ref dstRef, i) = v0;
                    i++;
                    continue;
                }
            }

            if (cachedMask == 0UL)
            {
                WriteUniform4(ref dstRef, i, cachedUniform);
            }
            else
            {
                Vector128<uint> seqDiff = (vx ^ Sse2.Shuffle(vx, 0)) | (vy ^ Sse2.Shuffle(vy, 0)) | ((vz & vThree) ^ vSeqZ);
                if (Sse41.TestZ(seqDiff, seqDiff))
                {
                    int lb0 = (int)(((vx.GetElement(0) & 3u) << 4) | ((vy.GetElement(0) & 3u) << 2));
                    if (cachedMask == ulong.MaxValue)
                    {
                        CopyContiguous4(ref cachedVals, (nuint)(uint)lb0, ref dstRef, i);
                    }
                    else
                    {
                        uint nib = (uint)((cachedMask >> lb0) & 0xFu);
                        if (nib == 0u)
                            WriteUniform4(ref dstRef, i, default);
                        else
                        {
                            nuint rank = (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, lb0);
                            if (nib == 0xFu)
                                CopyContiguous4(ref cachedVals, rank, ref dstRef, i);
                            else
                                WritePartialNibble4(ref cachedVals, rank, nib, ref dstRef, i);
                        }
                    }
                }
                else
                {
                    WriteLeaf4NonSeq(ref cachedVals, cachedMask, ref uxRef, ref uyRef, ref uzRef, ref dstRef, i);
                }
            }
            i += 4;
        }

        if (i < len)
        {
            int dummyLod = 0;
            uint valuesOffset = (uint)Unsafe.ByteOffset(ref dataRef, ref Unsafe.As<T, byte>(ref valBase));
            GetTreeBatchCoherentV2<NoLodPolicy>(ref dataRef, rootShift, leafNodesOffset, valuesOffset,
                ref Unsafe.Add(ref xRef, i), ref Unsafe.Add(ref yRef, i), ref Unsafe.Add(ref zRef, i),
                ref Unsafe.Add(ref dstRef, i), ref dummyLod, len - i);
        }
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchCoherentV2<TLod>(
        ref byte dataRef, int rootShift, uint leafNodesOffset, uint valuesOffset,
        ref int xRef, ref int yRef, ref int zRef, ref T dstRef, ref int lodRef, nuint len)
        where TLod : struct, ILodWritePolicy
    {
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ref T cachedVals = ref valBase;
        uint cachedKey = uint.MaxValue;
        ulong cachedMask = 0UL;
        T cachedUniform = default;
        int cachedLod = 0;
        CoherentBrickMissState miss = default;
        TLod lodWriter = default;

        for (nuint i = 0; i < len; i++)
        {
            uint ux = (uint)Unsafe.Add(ref xRef, i);
            uint uy = (uint)Unsafe.Add(ref yRef, i);
            uint uz = (uint)Unsafe.Add(ref zRef, i);
            uint key = ((ux >> 2) << 16) | ((uy >> 2) << 8) | (uz >> 2);

            if (key == cachedKey)
            {
                if (cachedMask == ulong.MaxValue)
                {
                    nuint lb = ((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u);
                    Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref cachedVals, lb);
                    lodWriter.Write(ref lodRef, i, 0);
                }
                else if (cachedMask == 0UL)
                {
                    Unsafe.Add(ref dstRef, i) = cachedUniform;
                    lodWriter.Write(ref lodRef, i, cachedLod);
                }
                else
                {
                    int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
                    Unsafe.Add(ref dstRef, i) = (cachedMask & (1UL << lb)) != 0UL
                        ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, lb))
                        : default;
                    lodWriter.Write(ref lodRef, i, 0);
                }
                continue;
            }

            T v = ResolveCoherentMissV2(ref dataRef, ref valBase, rootShift, leafNodesOffset, ux, uy, uz, ref miss);
            Unsafe.Add(ref dstRef, i) = v;
            lodWriter.Write(ref lodRef, i, miss.Lod);
            cachedKey = key;
            cachedMask = miss.LeafMask;
            if (cachedMask != 0UL)
            {
                cachedVals = ref Unsafe.Add(ref valBase, (nuint)miss.FirstVal);
            }
            else
            {
                cachedUniform = miss.UniformVal;
                cachedLod = miss.Lod;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ResolveCoherentBrickV2(
        ref byte dataRef, ref T valBase, int rootShift, uint leafNodesOffset,
        uint ux, uint uy, uint uz, ref CoherentBrickMissState miss)
    {
        uint pKeyPlus1 = (((ux >> 4) << 16) | ((uy >> 4) << 8) | (uz >> 4)) + 1u;
        if (miss.ParentKeyPlus1 == pKeyPlus1)
        {
            int b2 = (int)((((ux >> 2) & 3u) << 4) | (((uy >> 2) & 3u) << 2) | ((uz >> 2) & 3u));
            ulong bit2 = 1UL << b2;
            if ((miss.ParentChildMask & bit2) != 0UL)
            {
                uint childIdx = miss.ParentFirstChild + (uint)Tree64BitOps.PopCountPrefix(miss.ParentChildMask, b2);
                ref byte lr = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset + ((nuint)childIdx << 4));
                miss.LeafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
                miss.FirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
                miss.UniformVal = default;
                miss.Lod = 0;
                return;
            }
            T uVal = (miss.ParentLeafMask & bit2) != 0UL
                ? Unsafe.Add(ref valBase, (nuint)(miss.ParentFirstVal + (uint)Tree64BitOps.PopCountPrefix(miss.ParentLeafMask, b2)))
                : default;
            miss.LeafMask = 0UL;
            miss.UniformVal = uVal;
            miss.Lod = 2;
            miss.CoarseShift = 2;
            miss.CoarseMask = ~3u;
            miss.CoarseX = ux; miss.CoarseY = uy; miss.CoarseZ = uz;
            miss.CoarseVal = uVal;
            return;
        }

        if (miss.CoarseMask != 0u &&
            ((((ux ^ miss.CoarseX) | (uy ^ miss.CoarseY) | (uz ^ miss.CoarseZ)) & miss.CoarseMask) == 0u))
        {
            miss.LeafMask = 0UL;
            miss.UniformVal = miss.CoarseVal;
            miss.Lod = miss.CoarseShift;
            return;
        }

        nuint nodeOff = Tree64Codec.HeaderSizeV2;
        int s = rootShift;
        while (true)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, nodeOff);
            ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
            ulong bit = 1UL << b;

            if (s == 2)
            {
                miss.ParentKeyPlus1 = pKeyPlus1;
                miss.ParentChildMask = childMask;
                miss.ParentLeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                miss.ParentFirstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                miss.ParentFirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
            }

            if ((childMask & bit) != 0UL)
            {
                uint fc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                uint childIdx = fc + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                if (s == 2)
                {
                    ref byte lr = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset + ((nuint)childIdx << 4));
                    miss.LeafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
                    miss.FirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
                    miss.UniformVal = default;
                    miss.Lod = 0;
                    return;
                }
                nodeOff = (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)childIdx << 5);
                s -= 2;
                continue;
            }

            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            T val = (leafMask & bit) != 0UL
                ? Unsafe.Add(ref valBase, (nuint)(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20)) + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)))
                : default;
            miss.LeafMask = 0UL;
            miss.UniformVal = val;
            miss.Lod = s;
            miss.CoarseShift = s;
            miss.CoarseMask = ~((1u << s) - 1u);
            miss.CoarseX = ux; miss.CoarseY = uy; miss.CoarseZ = uz;
            miss.CoarseVal = val;
            return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T ResolveCoherentMissV2(
        ref byte dataRef, ref T valBase, int rootShift, uint leafNodesOffset,
        uint ux, uint uy, uint uz, ref CoherentBrickMissState miss)
    {
        ResolveCoherentBrickV2(ref dataRef, ref valBase, rootShift, leafNodesOffset, ux, uy, uz, ref miss);
        if (miss.LeafMask == 0UL)
            return miss.UniformVal;
        int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
        return (miss.LeafMask & (1UL << lb)) != 0UL
            ? Unsafe.Add(ref valBase, (nuint)(miss.FirstVal + (uint)Tree64BitOps.PopCountPrefix(miss.LeafMask, lb)))
            : default;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchRandom4WayV2<TLod>(
        ref byte dataRef, int rootShift, uint leafNodesOffset, uint valuesOffset,
        ref int xRef, ref int yRef, ref int zRef, ref T dstRef, ref int lodRef, nuint len)
        where TLod : struct, ILodWritePolicy
    {
        ref byte rootRef = ref Unsafe.Add(ref dataRef, Tree64Codec.HeaderSizeV2);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ulong rootCM = Unsafe.ReadUnaligned<ulong>(ref rootRef);
        ulong rootLM = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rootRef, 8));
        uint rootFC = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rootRef, 16));
        uint rootFV = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rootRef, 20));
        nuint leafBaseOff = (nuint)leafNodesOffset;
        TLod lodWriter = default;

        nuint i = 0;
        nuint limit = len & ~(nuint)3;
        for (; i < limit; i += 4)
        {
            uint x0 = (uint)Unsafe.Add(ref xRef, i),     y0 = (uint)Unsafe.Add(ref yRef, i),     z0 = (uint)Unsafe.Add(ref zRef, i);
            uint x1 = (uint)Unsafe.Add(ref xRef, i + 1), y1 = (uint)Unsafe.Add(ref yRef, i + 1), z1 = (uint)Unsafe.Add(ref zRef, i + 1);
            uint x2 = (uint)Unsafe.Add(ref xRef, i + 2), y2 = (uint)Unsafe.Add(ref yRef, i + 2), z2 = (uint)Unsafe.Add(ref zRef, i + 2);
            uint x3 = (uint)Unsafe.Add(ref xRef, i + 3), y3 = (uint)Unsafe.Add(ref yRef, i + 3), z3 = (uint)Unsafe.Add(ref zRef, i + 3);

            int b0 = (int)((((x0 >> rootShift) & 3u) << 4) | (((y0 >> rootShift) & 3u) << 2) | ((z0 >> rootShift) & 3u));
            int b1 = (int)((((x1 >> rootShift) & 3u) << 4) | (((y1 >> rootShift) & 3u) << 2) | ((z1 >> rootShift) & 3u));
            int b2 = (int)((((x2 >> rootShift) & 3u) << 4) | (((y2 >> rootShift) & 3u) << 2) | ((z2 >> rootShift) & 3u));
            int b3 = (int)((((x3 >> rootShift) & 3u) << 4) | (((y3 >> rootShift) & 3u) << 2) | ((z3 >> rootShift) & 3u));

            nuint off0 = 0, off1 = 0, off2 = 0, off3 = 0;
            if ((rootCM & (1UL << b0)) != 0UL)
                off0 = rootShift == 2 ? leafBaseOff + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b0)) << 4)
                                      : (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b0)) << 5);
            else { Unsafe.Add(ref dstRef, i) = ResolveRootLeafFast(ref valBase, rootLM, rootFV, b0); lodWriter.Write(ref lodRef, i, rootShift); }

            if ((rootCM & (1UL << b1)) != 0UL)
                off1 = rootShift == 2 ? leafBaseOff + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b1)) << 4)
                                      : (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b1)) << 5);
            else { Unsafe.Add(ref dstRef, i + 1) = ResolveRootLeafFast(ref valBase, rootLM, rootFV, b1); lodWriter.Write(ref lodRef, i + 1, rootShift); }

            if ((rootCM & (1UL << b2)) != 0UL)
                off2 = rootShift == 2 ? leafBaseOff + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b2)) << 4)
                                      : (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b2)) << 5);
            else { Unsafe.Add(ref dstRef, i + 2) = ResolveRootLeafFast(ref valBase, rootLM, rootFV, b2); lodWriter.Write(ref lodRef, i + 2, rootShift); }

            if ((rootCM & (1UL << b3)) != 0UL)
                off3 = rootShift == 2 ? leafBaseOff + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b3)) << 4)
                                      : (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)(rootFC + (uint)Tree64BitOps.PopCountPrefix(rootCM, b3)) << 5);
            else { Unsafe.Add(ref dstRef, i + 3) = ResolveRootLeafFast(ref valBase, rootLM, rootFV, b3); lodWriter.Write(ref lodRef, i + 3, rootShift); }

            // Lockstep internal levels (s >= 2): offK == 0 means finished (zero separate bool aK!).
            for (int s = rootShift - 2; s >= 2 && (off0 | off1 | off2 | off3) != 0; s -= 2)
            {
                bool nextIsLeaf = s == 2;
                if (off0 != 0) StepInternal4WayV2<TLod>(ref dataRef, ref valBase, leafBaseOff, x0, y0, z0, s, nextIsLeaf, ref off0, ref Unsafe.Add(ref dstRef, i), ref lodRef, i);
                if (off1 != 0) StepInternal4WayV2<TLod>(ref dataRef, ref valBase, leafBaseOff, x1, y1, z1, s, nextIsLeaf, ref off1, ref Unsafe.Add(ref dstRef, i + 1), ref lodRef, i + 1);
                if (off2 != 0) StepInternal4WayV2<TLod>(ref dataRef, ref valBase, leafBaseOff, x2, y2, z2, s, nextIsLeaf, ref off2, ref Unsafe.Add(ref dstRef, i + 2), ref lodRef, i + 2);
                if (off3 != 0) StepInternal4WayV2<TLod>(ref dataRef, ref valBase, leafBaseOff, x3, y3, z3, s, nextIsLeaf, ref off3, ref Unsafe.Add(ref dstRef, i + 3), ref lodRef, i + 3);
            }

            // Lockstep 16-byte leaf level (s == 0): 4 leaves per 64B cache line, zero ChildMask loads!
            if (off0 != 0) FinishLeaf4WayV2<TLod>(ref dataRef, ref valBase, off0, x0, y0, z0, ref Unsafe.Add(ref dstRef, i), ref lodRef, i);
            if (off1 != 0) FinishLeaf4WayV2<TLod>(ref dataRef, ref valBase, off1, x1, y1, z1, ref Unsafe.Add(ref dstRef, i + 1), ref lodRef, i + 1);
            if (off2 != 0) FinishLeaf4WayV2<TLod>(ref dataRef, ref valBase, off2, x2, y2, z2, ref Unsafe.Add(ref dstRef, i + 2), ref lodRef, i + 2);
            if (off3 != 0) FinishLeaf4WayV2<TLod>(ref dataRef, ref valBase, off3, x3, y3, z3, ref Unsafe.Add(ref dstRef, i + 3), ref lodRef, i + 3);
        }

        for (; i < len; i++)
        {
            T v = GetTreeTrustedV2(ref dataRef, rootShift + 2, leafNodesOffset, valuesOffset,
                (uint)Unsafe.Add(ref xRef, i), (uint)Unsafe.Add(ref yRef, i), (uint)Unsafe.Add(ref zRef, i), out int lod);
            Unsafe.Add(ref dstRef, i) = v;
            lodWriter.Write(ref lodRef, i, lod);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepInternal4WayV2<TLod>(
        ref byte dataRef, ref T valBase, nuint leafBaseOff,
        uint ux, uint uy, uint uz, int s, bool nextIsLeaf,
        ref nuint nodeOff, ref T dstSlot, ref int lodRef, nuint idx)
        where TLod : struct, ILodWritePolicy
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, nodeOff);
        ulong cm = Unsafe.ReadUnaligned<ulong>(ref nr);
        int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
        ulong bit = 1UL << b;
        if ((cm & bit) != 0UL)
        {
            uint fc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
            uint childIdx = fc + (uint)Tree64BitOps.PopCountPrefix(cm, b);
            nodeOff = nextIsLeaf ? leafBaseOff + ((nuint)childIdx << 4) : (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)childIdx << 5);
            return;
        }
        nodeOff = 0;
        ulong lm = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
        dstSlot = (lm & bit) != 0UL
            ? Unsafe.Add(ref valBase, (nuint)(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20)) + (uint)Tree64BitOps.PopCountPrefix(lm, b)))
            : default;
        default(TLod).Write(ref lodRef, idx, s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishLeaf4WayV2<TLod>(
        ref byte dataRef, ref T valBase, nuint leafOff,
        uint ux, uint uy, uint uz, ref T dstSlot, ref int lodRef, nuint idx)
        where TLod : struct, ILodWritePolicy
    {
        ref byte lr = ref Unsafe.Add(ref dataRef, leafOff);
        ulong lm = Unsafe.ReadUnaligned<ulong>(ref lr);
        int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
        dstSlot = (lm & (1UL << lb)) != 0UL
            ? Unsafe.Add(ref valBase, (nuint)(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8)) + (uint)Tree64BitOps.PopCountPrefix(lm, lb)))
            : default;
        default(TLod).Write(ref lodRef, idx, 0);
    }

    // -------------------------------------------------------------------------
    // Format v2 Hierarchical DDA Raycast (16 B Leaf Loads — Zero Second Load on Hit!)
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RaycastV2(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit)
    {
        if (kind == Tree64StorageKind.Tree)
            return RaycastTreeV2(ref dataRef, levels, leafNodesOffset, valuesOffset, origin, direction, maxDistance, out hit);
        return RaycastNonTree(ref dataRef, levels, kind, valuesOffset, origin, direction, maxDistance, out hit);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool RaycastTreeV2(
        ref byte dataRef,
        int levels,
        uint leafNodesOffset,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit)
    {
        float dx = direction.X, dy = direction.Y, dz = direction.Z;
        if (maxDistance <= 0f || !(dx * dx + dy * dy + dz * dz > 0f))
            goto Miss;

        int side = 1 << levels;
        int sideM1 = side - 1;
        float sideF = side;
        float ox = origin.X, oy = origin.Y, oz = origin.Z;

        int flipX = 0, flipY = 0, flipZ = 0;
        if (dx < -1e-20f) { dx = -dx; ox = sideF - ox; flipX = sideM1; }
        else if (dx < 1e-20f) { dx = 0f; if (!(ox >= 0f && ox < sideF)) goto Miss; }

        if (dy < -1e-20f) { dy = -dy; oy = sideF - oy; flipY = sideM1; }
        else if (dy < 1e-20f) { dy = 0f; if (!(oy >= 0f && oy < sideF)) goto Miss; }

        if (dz < -1e-20f) { dz = -dz; oz = sideF - oz; flipZ = sideM1; }
        else if (dz < 1e-20f) { dz = 0f; if (!(oz >= 0f && oz < sideF)) goto Miss; }

        float invX, invY, invZ;
#if NET10_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> vInv = Vector128.Create(1f) / Vector128.Create(dx, dy, dz, 1f);
            invX = vInv.GetElement(0);
            invY = vInv.GetElement(1);
            invZ = vInv.GetElement(2);
        }
        else
#endif
        {
            invX = dx > 0f ? 1f / dx : float.PositiveInfinity;
            invY = dy > 0f ? 1f / dy : float.PositiveInfinity;
            invZ = dz > 0f ? 1f / dz : float.PositiveInfinity;
        }

        float tEnter = -1e30f;
        float tExit = maxDistance;
        int hitAxis = 0;

        if (dx > 0f) { float nearT = -ox * invX, farT = (sideF - ox) * invX; if (nearT > tEnter) { tEnter = nearT; hitAxis = 1; } tExit = FastMin(tExit, farT); }
        if (dy > 0f) { float nearT = -oy * invY, farT = (sideF - oy) * invY; if (nearT > tEnter) { tEnter = nearT; hitAxis = 2; } tExit = FastMin(tExit, farT); }
        if (dz > 0f) { float nearT = -oz * invZ, farT = (sideF - oz) * invZ; if (nearT > tEnter) { tEnter = nearT; hitAxis = 3; } tExit = FastMin(tExit, farT); }

        float t = FastMax(tEnter, 0f);
        if (!(tExit > t)) goto Miss;
        if (tEnter < 0f) hitAxis = 0;

        int cx = hitAxis == 1 ? 0 : (dx > 0f ? ReconcilePos(0, sideM1, ox, dx, invX, t) : ClampFloorNonNeg(ox, 0, sideM1));
        int cy = hitAxis == 2 ? 0 : (dy > 0f ? ReconcilePos(0, sideM1, oy, dy, invY, t) : ClampFloorNonNeg(oy, 0, sideM1));
        int cz = hitAxis == 3 ? 0 : (dz > 0f ? ReconcilePos(0, sideM1, oz, dz, invZ, t) : ClampFloorNonNeg(oz, 0, sideM1));

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Tree64NodeStack4 stackNodes);
        ref uint stackRef = ref Unsafe.As<Tree64NodeStack4, uint>(ref stackNodes);
#else
        Span<uint> stackNodes = stackalloc uint[4];
        ref uint stackRef = ref MemoryMarshal.GetReference(stackNodes);
#endif
        uint uSide = (uint)side;
        uint leafLimit = uSide < 4u ? uSide : 4u;
        int flipLeafSlot = ((flipX & 3) << 4) | ((flipY & 3) << 2) | (flipZ & 3);
        int curShift = Tree64Codec.RootShift(levels);
        uint curNodeIdx = 0;
        int depth = 0;
        int stepCount = 0;
        int stepBudget = 3 * side + 8;

        ulong curChildMask = 0UL;
        ulong curLeafMask;
        uint curFirstChild = 0u;
        uint curFirstVal;

        if (curShift == 0)
            ReadLeafNodeV2Raw(ref dataRef, leafNodesOffset, 0u, out curLeafMask, out curFirstVal);
        else
            ReadInternalNodeV2Raw(ref dataRef, 0u, out curChildMask, out curLeafMask, out curFirstChild, out curFirstVal);

        while (stepCount < stepBudget)
        {
            if (curShift == 0)
            {
                int lx = cx & 3, ly = cy & 3, lz = cz & 3;
                float tMaxX = ((cx + 1) - ox) * invX;
                float tMaxY = ((cy + 1) - oy) * invY;
                float tMaxZ = ((cz + 1) - oz) * invZ;

                while (stepCount < stepBudget)
                {
                    int b = ((lx << 4) | (ly << 2) | lz) ^ flipLeafSlot;
                    stepCount++;

                    if ((curLeafMask & (1UL << b)) != 0UL)
                    {
                        uint valIdx = curFirstVal + (uint)Tree64BitOps.PopCountPrefix(curLeafMask, b);
                        hit = MakeMirroredHit(t, cx ^ flipX, cy ^ flipY, cz ^ flipZ, 0,
                            hitAxis, flipX, flipY, flipZ, ReadValueUnchecked(ref dataRef, valuesOffset, valIdx), stepCount);
                        return true;
                    }

                    float tNext = FastMin(tMaxX, FastMin(tMaxY, tMaxZ));
                    if (tNext >= tExit) goto Miss;
                    t = FastMax(t, tNext);

                    if (tMaxZ <= tNext) { cz++; lz++; tMaxZ += invZ; hitAxis = 3; }
                    if (tMaxY <= tNext) { cy++; ly++; tMaxY += invY; hitAxis = 2; }
                    if (tMaxX <= tNext) { cx++; lx++; tMaxX += invX; hitAxis = 1; }

                    if ((uint)(lx | ly | lz) >= leafLimit)
                    {
                        if ((uint)(cx | cy | cz) >= uSide) goto Miss;
                        uint diff = (uint)(((cx - (lx >> 2)) ^ cx) | ((cy - (ly >> 2)) ^ cy) | ((cz - (lz >> 2)) ^ cz));
                        int ascend = (31 - Tree64BitOps.LeadingZeroCount(diff)) >> 1;
                        depth -= ascend;
                        curShift = ascend << 1;
                        curNodeIdx = Unsafe.Add(ref stackRef, (nuint)(uint)depth);
                        ReadInternalNodeV2Raw(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask, out curFirstChild, out curFirstVal);
                        break;
                    }
                }
                continue;
            }

            int cb = ((((cx ^ flipX) >> curShift) & 3) << 4) | ((((cy ^ flipY) >> curShift) & 3) << 2) | (((cz ^ flipZ) >> curShift) & 3);
            ulong cbit = 1UL << cb;

            if ((curChildMask & cbit) != 0UL)
            {
                Unsafe.Add(ref stackRef, (nuint)(uint)depth) = curNodeIdx;
                depth++;
                curNodeIdx = curFirstChild + (uint)Tree64BitOps.PopCountPrefix(curChildMask, cb);
                curShift -= 2;
                if (curShift == 0)
                    ReadLeafNodeV2Raw(ref dataRef, leafNodesOffset, curNodeIdx, out curLeafMask, out curFirstVal);
                else
                    ReadInternalNodeV2Raw(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask, out curFirstChild, out curFirstVal);
                continue;
            }

            stepCount++;
            int blockSize = 1 << curShift;
            int alignMask = ~(blockSize - 1);
            int bx = cx & alignMask, by = cy & alignMask, bz = cz & alignMask;

            if ((curLeafMask & cbit) != 0UL)
            {
                uint valIdx = curFirstVal + (uint)Tree64BitOps.PopCountPrefix(curLeafMask, cb);
                hit = MakeMirroredHit(t, (cx ^ flipX) & alignMask, (cy ^ flipY) & alignMask, (cz ^ flipZ) & alignMask,
                    curShift, hitAxis, flipX, flipY, flipZ, ReadValueUnchecked(ref dataRef, valuesOffset, valIdx), stepCount);
                return true;
            }

            int nextX = bx + blockSize, nextY = by + blockSize, nextZ = bz + blockSize;
            float tx = (nextX - ox) * invX, ty = (nextY - oy) * invY, tz = (nextZ - oz) * invZ;
            float tNextC = FastMin(tx, FastMin(ty, tz));
            if (tNextC >= tExit) goto Miss;
            t = FastMax(t, tNextC);

            int oldX = cx, oldY = cy, oldZ = cz;
            if (tz <= tNextC) { cz = nextZ; hitAxis = 3; }
            else if (dz > 0f) cz = ReconcilePos(bz, nextZ - 1, oz, dz, invZ, t);
            if (ty <= tNextC) { cy = nextY; hitAxis = 2; }
            else if (dy > 0f) cy = ReconcilePos(by, nextY - 1, oy, dy, invY, t);
            if (tx <= tNextC) { cx = nextX; hitAxis = 1; }
            else if (dx > 0f) cx = ReconcilePos(bx, nextX - 1, ox, dx, invX, t);

            if ((uint)(cx | cy | cz) >= uSide) goto Miss;

            uint cDiff = (uint)((oldX ^ cx) | (oldY ^ cy) | (oldZ ^ cz));
            if ((cDiff >> (curShift + 2)) != 0u)
            {
                int ascend = ((31 - Tree64BitOps.LeadingZeroCount(cDiff)) - curShift) >> 1;
                depth -= ascend;
                curShift += ascend << 1;
                curNodeIdx = Unsafe.Add(ref stackRef, (nuint)(uint)depth);
                ReadInternalNodeV2Raw(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask, out curFirstChild, out curFirstVal);
            }
        }

    Miss:
        hit = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadInternalNodeV2Raw(
        ref byte dataRef, uint nodeIndex,
        out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal)
    {
        nuint off = (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIndex << 5);
        ref byte nr = ref Unsafe.Add(ref dataRef, off);
        if (BitConverter.IsLittleEndian)
        {
            childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
            return;
        }
        var s = MemoryMarshal.CreateReadOnlySpan(ref nr, Tree64InternalNodeV2.ByteSize);
        childMask = BinaryPrimitives.ReadUInt32LittleEndian(s) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4, 4)) << 32);
        leafMask = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4)) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(12, 4)) << 32);
        firstChild = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(16, 4));
        firstVal = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(20, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadLeafNodeV2Raw(
        ref byte dataRef, uint leafNodesOffset, uint leafIndex,
        out ulong leafMask, out uint firstVal)
    {
        nuint off = (nuint)leafNodesOffset + ((nuint)leafIndex << 4);
        ref byte lr = ref Unsafe.Add(ref dataRef, off);
        if (BitConverter.IsLittleEndian)
        {
            leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
            return;
        }
        var s = MemoryMarshal.CreateReadOnlySpan(ref lr, Tree64LeafNodeV2.ByteSize);
        leafMask = BinaryPrimitives.ReadUInt32LittleEndian(s) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4, 4)) << 32);
        firstVal = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4));
    }

    // -------------------------------------------------------------------------
    // Format v2 RaycastBatch (AoS & SoA with AVX2 AABB Pre-Cull + Parallel)
    // -------------------------------------------------------------------------

    private unsafe struct RaycastBatchV2State
    {
        public byte* DataPtr;
        public int Levels;
        public Tree64StorageKind Kind;
        public uint LeafNodesOffset;
        public uint ValuesOffset;
        public float MaxDistance;
        public Vector3* OriginsPtr;
        public Vector3* DirsPtr;
        public float* OxPtr, OyPtr, OzPtr;
        public float* DxPtr, DyPtr, DzPtr;
        public Tree64RayHit<T>* HitsPtr;
        public bool* HitMaskPtr;
        public int Count;
        public int ChunkSize;
        public Tree64ParallelFlag* ChunkHitCounts;
    }

    internal static unsafe int RaycastBatchAosTrustedV2(
        ReadOnlySpan<byte> data, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset,
        ReadOnlySpan<Vector3> origins, ReadOnlySpan<Vector3> directions, float maxDistance,
        Span<Tree64RayHit<T>> hits, Span<bool> hitMask)
    {
        int n = origins.Length;
        if (directions.Length != n) throw new ArgumentException("Origins and directions must have identical lengths.");
        if (hits.Length < n) throw new ArgumentException("Hits span is too short.", nameof(hits));
        if (hitMask.Length < n) throw new ArgumentException("HitMask span is too short.", nameof(hitMask));
        if (n == 0 || maxDistance <= 0f || kind == Tree64StorageKind.Empty)
        {
            if (n > 0) hitMask.Slice(0, n).Clear();
            return 0;
        }

        int dop = n >= 128 ? VoxelWorkScheduler.ComputeTargetConcurrency((n + 63) >> 6, VoxelWorkProfile.ComputeHeavy) : 1;
        if (dop <= 1)
        {
            ref byte dataRef = ref MemoryMarshal.GetReference(data);
            int total = 0;
            for (int i = 0; i < n; i++)
            {
                bool h = RaycastV2(ref dataRef, levels, kind, leafNodesOffset, valuesOffset, origins[i], directions[i], maxDistance, out hits[i]);
                hitMask[i] = h;
                if (h) total++;
            }
            return total;
        }

        int chunks = Math.Min(32, Math.Min(dop * 4, (n + 31) >> 5));
        int chunkSize = (n + chunks - 1) / chunks;
        Tree64ParallelFlag* chunkCounts = stackalloc Tree64ParallelFlag[32];
        for (int c = 0; c < chunks; c++) chunkCounts[c].AnySolid = 0;
        fixed (byte* dPtr = data)
        fixed (Vector3* oPtr = origins)
        fixed (Vector3* dirPtr = directions)
        fixed (Tree64RayHit<T>* hPtr = hits)
        fixed (bool* mPtr = hitMask)
        {
            var st = new RaycastBatchV2State
            {
                DataPtr = dPtr, Levels = levels, Kind = kind, LeafNodesOffset = leafNodesOffset, ValuesOffset = valuesOffset,
                MaxDistance = maxDistance, OriginsPtr = oPtr, DirsPtr = dirPtr, HitsPtr = hPtr, HitMaskPtr = mPtr,
                Count = n, ChunkSize = chunkSize, ChunkHitCounts = chunkCounts
            };
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.ComputeHeavy, &RaycastAosV2Worker, null, (nint)(&st));
#else
            nint addr = (nint)(&st);
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.ComputeHeavy, c => RaycastAosV2Worker(null, addr, c));
#endif
        }
        int sum = 0;
        for (int c = 0; c < chunks; c++) sum += chunkCounts[c].AnySolid;
        return sum;
    }

    private static unsafe void RaycastAosV2Worker(object? _, nint stateAddr, int chunk)
    {
        ref var s = ref *(RaycastBatchV2State*)stateAddr;
        int start = chunk * s.ChunkSize;
        int end = Math.Min(s.Count, start + s.ChunkSize);
        if (start >= end) { s.ChunkHitCounts[chunk].AnySolid = 0; return; }
        ref byte dataRef = ref Unsafe.AsRef<byte>(s.DataPtr);
        int hits = 0;
        for (int i = start; i < end; i++)
        {
            bool h = RaycastV2(ref dataRef, s.Levels, s.Kind, s.LeafNodesOffset, s.ValuesOffset,
                s.OriginsPtr[i], s.DirsPtr[i], s.MaxDistance, out s.HitsPtr[i]);
            s.HitMaskPtr[i] = h;
            if (h) hits++;
        }
        s.ChunkHitCounts[chunk].AnySolid = hits;
    }

    internal static unsafe int RaycastBatchSoaTrustedV2(
        ReadOnlySpan<byte> data, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset,
        ReadOnlySpan<float> originX, ReadOnlySpan<float> originY, ReadOnlySpan<float> originZ,
        ReadOnlySpan<float> dirX, ReadOnlySpan<float> dirY, ReadOnlySpan<float> dirZ,
        float maxDistance, Span<Tree64RayHit<T>> hits, Span<bool> hitMask)
    {
        int n = originX.Length;
        if (originY.Length != n || originZ.Length != n || dirX.Length != n || dirY.Length != n || dirZ.Length != n)
            throw new ArgumentException("SoA ray spans must have identical lengths.");
        if (hits.Length < n) throw new ArgumentException("Hits span is too short.", nameof(hits));
        if (hitMask.Length < n) throw new ArgumentException("HitMask span is too short.", nameof(hitMask));
        if (n == 0 || maxDistance <= 0f || kind == Tree64StorageKind.Empty)
        {
            if (n > 0) hitMask.Slice(0, n).Clear();
            return 0;
        }

        int dop = n >= 128 ? VoxelWorkScheduler.ComputeTargetConcurrency((n + 63) >> 6, VoxelWorkProfile.ComputeHeavy) : 1;
        fixed (byte* dPtr = data)
        fixed (float* oxPtr = originX)
        fixed (float* oyPtr = originY)
        fixed (float* ozPtr = originZ)
        fixed (float* dxPtr = dirX)
        fixed (float* dyPtr = dirY)
        fixed (float* dzPtr = dirZ)
        fixed (Tree64RayHit<T>* hPtr = hits)
        fixed (bool* mPtr = hitMask)
        {
            if (dop <= 1)
                return RaycastSoaV2Range(dPtr, levels, kind, leafNodesOffset, valuesOffset,
                    oxPtr, oyPtr, ozPtr, dxPtr, dyPtr, dzPtr, maxDistance, hPtr, mPtr, 0, n);

            int chunks = Math.Min(32, Math.Min(dop * 4, (n + 31) >> 5));
            int chunkSize = (((n + chunks - 1) / chunks) + 7) & ~7;
            chunks = (n + chunkSize - 1) / chunkSize;
            Tree64ParallelFlag* chunkCounts = stackalloc Tree64ParallelFlag[32];
            for (int c = 0; c < chunks; c++) chunkCounts[c].AnySolid = 0;
            var st = new RaycastBatchV2State
            {
                DataPtr = dPtr, Levels = levels, Kind = kind, LeafNodesOffset = leafNodesOffset, ValuesOffset = valuesOffset,
                MaxDistance = maxDistance, OxPtr = oxPtr, OyPtr = oyPtr, OzPtr = ozPtr,
                DxPtr = dxPtr, DyPtr = dyPtr, DzPtr = dzPtr, HitsPtr = hPtr, HitMaskPtr = mPtr,
                Count = n, ChunkSize = chunkSize, ChunkHitCounts = chunkCounts
            };
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.ComputeHeavy, &RaycastSoaV2Worker, null, (nint)(&st));
#else
            nint addr = (nint)(&st);
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.ComputeHeavy, c => RaycastSoaV2Worker(null, addr, c));
#endif
            int sum = 0;
            for (int c = 0; c < chunks; c++) sum += chunkCounts[c].AnySolid;
            return sum;
        }
    }

    private static unsafe void RaycastSoaV2Worker(object? _, nint stateAddr, int chunk)
    {
        ref var s = ref *(RaycastBatchV2State*)stateAddr;
        int start = chunk * s.ChunkSize;
        int end = Math.Min(s.Count, start + s.ChunkSize);
        s.ChunkHitCounts[chunk].AnySolid = start >= end ? 0 : RaycastSoaV2Range(
            s.DataPtr, s.Levels, s.Kind, s.LeafNodesOffset, s.ValuesOffset,
            s.OxPtr, s.OyPtr, s.OzPtr, s.DxPtr, s.DyPtr, s.DzPtr,
            s.MaxDistance, s.HitsPtr, s.HitMaskPtr, start, end);
    }

    private static unsafe int RaycastSoaV2Range(
        byte* dataPtr, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset,
        float* oxPtr, float* oyPtr, float* ozPtr, float* dxPtr, float* dyPtr, float* dzPtr,
        float maxDistance, Tree64RayHit<T>* hitsPtr, bool* hitMaskPtr, int start, int end)
    {
        ref byte dataRef = ref Unsafe.AsRef<byte>(dataPtr);
        int hitCount = 0;
        int i = start;
#if NET10_0_OR_GREATER
        if (Avx.IsSupported && end - start >= 8)
        {
            float sideF = 1 << levels;
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vSide = Vector256.Create(sideF);
            Vector256<float> vMaxT = Vector256.Create(maxDistance);
            Vector256<float> vOne = Vector256.Create(1f);
            Vector256<float> vEps = Vector256.Create(1e-20f);
            Vector256<float> vSignMask = Vector256.Create(-0.0f);

            int vecEnd = end - 7;
            for (; i < vecEnd; i += 8)
            {
                Vector256<float> vOx = Avx.LoadVector256(oxPtr + i);
                Vector256<float> vOy = Avx.LoadVector256(oyPtr + i);
                Vector256<float> vOz = Avx.LoadVector256(ozPtr + i);
                Vector256<float> vDx = Avx.LoadVector256(dxPtr + i);
                Vector256<float> vDy = Avx.LoadVector256(dyPtr + i);
                Vector256<float> vDz = Avx.LoadVector256(dzPtr + i);

                Vector256<float> vInvX = Avx.Divide(vOne, vDx);
                Vector256<float> vInvY = Avx.Divide(vOne, vDy);
                Vector256<float> vInvZ = Avx.Divide(vOne, vDz);

                Vector256<float> t0x = Avx.Multiply(Avx.Subtract(vZero, vOx), vInvX);
                Vector256<float> t1x = Avx.Multiply(Avx.Subtract(vSide, vOx), vInvX);
                Vector256<float> t0y = Avx.Multiply(Avx.Subtract(vZero, vOy), vInvY);
                Vector256<float> t1y = Avx.Multiply(Avx.Subtract(vSide, vOy), vInvY);
                Vector256<float> t0z = Avx.Multiply(Avx.Subtract(vZero, vOz), vInvZ);
                Vector256<float> t1z = Avx.Multiply(Avx.Subtract(vSide, vOz), vInvZ);

                Vector256<float> tminX = Avx.Min(t0x, t1x); Vector256<float> tmaxX = Avx.Max(t0x, t1x);
                Vector256<float> tminY = Avx.Min(t0y, t1y); Vector256<float> tmaxY = Avx.Max(t0y, t1y);
                Vector256<float> tminZ = Avx.Min(t0z, t1z); Vector256<float> tmaxZ = Avx.Max(t0z, t1z);

                Vector256<float> absDx = Avx.AndNot(vSignMask, vDx);
                Vector256<float> absDy = Avx.AndNot(vSignMask, vDy);
                Vector256<float> absDz = Avx.AndNot(vSignMask, vDz);
                Vector256<float> tiny = Avx.Or(Avx.Or(
                    Avx.CompareLessThan(absDx, vEps), Avx.CompareLessThan(absDy, vEps)), Avx.CompareLessThan(absDz, vEps));

                Vector256<float> tEnter = Avx.Max(Avx.Max(vZero, tminX), Avx.Max(tminY, tminZ));
                Vector256<float> tExit = Avx.Min(Avx.Min(vMaxT, tmaxX), Avx.Min(tmaxY, tmaxZ));
                Vector256<float> valid = Avx.Or(Avx.CompareGreaterThan(tExit, tEnter), tiny);

                uint mask = (uint)Avx.MoveMask(valid);
                if (mask == 0u)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.As<bool, byte>(ref hitMaskPtr[i]), 0UL);
                    continue;
                }
                Unsafe.WriteUnaligned(ref Unsafe.As<bool, byte>(ref hitMaskPtr[i]), 0UL);
                while (mask != 0u)
                {
                    int lane = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1u;
                    int idx = i + lane;
                    bool h = RaycastV2(ref dataRef, levels, kind, leafNodesOffset, valuesOffset,
                        new Vector3(oxPtr[idx], oyPtr[idx], ozPtr[idx]),
                        new Vector3(dxPtr[idx], dyPtr[idx], dzPtr[idx]),
                        maxDistance, out hitsPtr[idx]);
                    hitMaskPtr[idx] = h;
                    if (h) hitCount++;
                }
            }
        }
#endif
        for (; i < end; i++)
        {
            bool h = RaycastV2(ref dataRef, levels, kind, leafNodesOffset, valuesOffset,
                new Vector3(oxPtr[i], oyPtr[i], ozPtr[i]),
                new Vector3(dxPtr[i], dyPtr[i], dzPtr[i]),
                maxDistance, out hitsPtr[i]);
            hitMaskPtr[i] = h;
            if (h) hitCount++;
        }
        return hitCount;
    }

    // -------------------------------------------------------------------------
    // Format v2 CopyRegion (6-arg unsafe ptr struct + 16 B Leaf Expansion)
    // -------------------------------------------------------------------------

    private readonly unsafe struct CopyRegionCtxV2
    {
        public readonly byte* DataPtr;
        public readonly byte* LeafPtr;
        public readonly T* ValBasePtr;
        public readonly T* DstPtr;
        public readonly int MinX, MinY, MinZ, MaxX, MaxY, MaxZ, SizeZ, PlaneStride;

        public CopyRegionCtxV2(byte* dataPtr, byte* leafPtr, T* valBasePtr, T* dstPtr,
            int minX, int minY, int minZ, int sizeX, int sizeY, int sizeZ)
        {
            DataPtr = dataPtr; LeafPtr = leafPtr; ValBasePtr = valBasePtr; DstPtr = dstPtr;
            MinX = minX; MinY = minY; MinZ = minZ;
            MaxX = minX + sizeX; MaxY = minY + sizeY; MaxZ = minZ + sizeZ;
            SizeZ = sizeZ; PlaneStride = sizeY * sizeZ;
        }
    }

    internal static unsafe void CopyRegionTrustedV2(
        ReadOnlySpan<byte> data, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset,
        int minX, int minY, int minZ, int sizeX, int sizeY, int sizeZ, Span<T> destination)
    {
        int side = 1 << levels;
        if (sizeX < 0 || sizeY < 0 || sizeZ < 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX), "Region sizes must be non-negative.");
        if (minX < 0 || minY < 0 || minZ < 0 ||
            minX + sizeX > side || minY + sizeY > side || minZ + sizeZ > side)
            throw new ArgumentOutOfRangeException(nameof(minX), "Region lies outside the volume.");
        long totalLong = (long)sizeX * sizeY * sizeZ;
        if (totalLong > int.MaxValue || destination.Length < (int)totalLong)
            throw new ArgumentException("Destination span is smaller than region voxel count.", nameof(destination));
        if (totalLong == 0) return;
        int total = (int)totalLong;

        if (kind == Tree64StorageKind.Empty) { destination.Slice(0, total).Clear(); return; }
        if (kind == Tree64StorageKind.Uniform) { destination.Slice(0, total).Fill(ReadValueUnchecked(data, valuesOffset, 0)); return; }
        if (kind == Tree64StorageKind.Dense)
        {
            CopyRegionTrusted(data, levels, kind, valuesOffset, minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
            return;
        }

        if (minX == 0 && minY == 0 && minZ == 0 && sizeX == side && sizeY == side && sizeZ == side)
        {
            CopyToFastV2(data, levels, kind, leafNodesOffset, valuesOffset, destination, DenseVoxelLayout.Linear);
            return;
        }

        if (!BitConverter.IsLittleEndian)
        {
            ref byte dr = ref MemoryMarshal.GetReference(data);
            int dstIdx = 0;
            for (int x = minX; x < minX + sizeX; x++)
            for (int y = minY; y < minY + sizeY; y++)
            for (int z = minZ; z < minZ + sizeZ; z++)
                destination[dstIdx++] = GetTreeTrustedV2(ref dr, levels, leafNodesOffset, valuesOffset, (uint)x, (uint)y, (uint)z, out _);
            return;
        }

        int rootShift = Tree64Codec.RootShift(levels);
        fixed (byte* dPtr = data)
        fixed (T* dstPtr = destination)
        {
            var ctx = new CopyRegionCtxV2(dPtr, dPtr + leafNodesOffset, (T*)(dPtr + valuesOffset), dstPtr,
                minX, minY, minZ, sizeX, sizeY, sizeZ);
            if (rootShift == 0)
                CopyRegionLeaf4V2(in ctx, 0u, 0, 0, 0);
            else
                CopyRegionNodeV2(in ctx, 0u, 0, 0, 0, rootShift);
        }
    }

    private static unsafe void CopyRegionLeaf4V2(in CopyRegionCtxV2 ctx, uint leafIndex, int nodeX, int nodeY, int nodeZ)
    {
        byte* lr = ctx.LeafPtr + ((nuint)leafIndex << 4);
        ulong leafMask = *(ulong*)lr;

        int lx0 = Math.Max(ctx.MinX, nodeX) - nodeX;
        int lx1 = Math.Min(ctx.MaxX, nodeX + 4) - nodeX;
        int ly0 = Math.Max(ctx.MinY, nodeY) - nodeY;
        int ly1 = Math.Min(ctx.MaxY, nodeY + 4) - nodeY;
        int lz0 = Math.Max(ctx.MinZ, nodeZ) - nodeZ;
        int lz1 = Math.Min(ctx.MaxZ, nodeZ + 4) - nodeZ;
        int zLen = lz1 - lz0;
        int dstBase = (nodeX + lx0 - ctx.MinX) * ctx.PlaneStride + (nodeY + ly0 - ctx.MinY) * ctx.SizeZ + (nodeZ + lz0 - ctx.MinZ);

        if (leafMask == 0UL)
        {
            for (int lx = 0; lx < lx1 - lx0; lx++)
            {
                int row = dstBase + lx * ctx.PlaneStride;
                for (int ly = 0; ly < ly1 - ly0; ly++, row += ctx.SizeZ)
                    new Span<T>(ctx.DstPtr + row, zLen).Clear();
            }
            return;
        }

        uint firstVal = *(uint*)(lr + 8);
        T* valSrc = ctx.ValBasePtr + firstVal;

        if (leafMask == ulong.MaxValue)
        {
            for (int lx = lx0; lx < lx1; lx++)
            {
                int row = dstBase + (lx - lx0) * ctx.PlaneStride;
                for (int ly = ly0; ly < ly1; ly++, row += ctx.SizeZ)
                    new ReadOnlySpan<T>(valSrc + (lx << 4) + (ly << 2) + lz0, zLen).CopyTo(new Span<T>(ctx.DstPtr + row, zLen));
            }
            return;
        }

        if (lx0 == 0 && lx1 == 4 && ly0 == 0 && ly1 == 4 && lz0 == 0 && lz1 == 4)
        {
            for (int lx = 0; lx < 4; lx++)
            {
                int row = dstBase + lx * ctx.PlaneStride;
                for (int ly = 0; ly < 4; ly++, row += ctx.SizeZ)
                    new Span<T>(ctx.DstPtr + row, 4).Clear();
            }
            nuint v = 0;
            ulong rem = leafMask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                ctx.DstPtr[dstBase + ((b >> 4) & 3) * ctx.PlaneStride + ((b >> 2) & 3) * ctx.SizeZ + (b & 3)] = valSrc[v++];
            }
            return;
        }

        for (int lx = lx0; lx < lx1; lx++)
        {
            int row = dstBase + (lx - lx0) * ctx.PlaneStride;
            for (int ly = ly0; ly < ly1; ly++, row += ctx.SizeZ)
            {
                int slotBase = (lx << 4) | (ly << 2);
                uint nib = (uint)((leafMask >> slotBase) & 0xFu);
                if (nib == 0u) { new Span<T>(ctx.DstPtr + row, zLen).Clear(); continue; }
                for (int lz = lz0; lz < lz1; lz++)
                {
                    int b = slotBase | lz;
                    ctx.DstPtr[row + (lz - lz0)] = (leafMask & (1UL << b)) != 0UL
                        ? valSrc[Tree64BitOps.PopCountPrefix(leafMask, b)]
                        : default;
                }
            }
        }
    }

    private static unsafe void CopyRegionNodeV2(in CopyRegionCtxV2 ctx, uint nodeIndex, int nodeX, int nodeY, int nodeZ, int shift)
    {
        byte* nr = ctx.DataPtr + Tree64Codec.HeaderSizeV2 + ((nuint)nodeIndex << 5);
        ulong childMask = *(ulong*)nr;
        ulong leafMask = *(ulong*)(nr + 8);
        uint firstChild = *(uint*)(nr + 16);
        uint firstVal = *(uint*)(nr + 20);

        int childSide = 1 << shift;
        int cx0 = Math.Max(0, (ctx.MinX - nodeX) >> shift);
        int cx1 = Math.Min(3, (ctx.MaxX - 1 - nodeX) >> shift);
        int cy0 = Math.Max(0, (ctx.MinY - nodeY) >> shift);
        int cy1 = Math.Min(3, (ctx.MaxY - 1 - nodeY) >> shift);
        int cz0 = Math.Max(0, (ctx.MinZ - nodeZ) >> shift);
        int cz1 = Math.Min(3, (ctx.MaxZ - 1 - nodeZ) >> shift);

        for (int cx = cx0; cx <= cx1; cx++)
        {
            int subX = nodeX + (cx << shift);
            int rx0 = Math.Max(ctx.MinX, subX);
            int rx1 = Math.Min(ctx.MaxX, subX + childSide);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int subY = nodeY + (cy << shift);
                int ry0 = Math.Max(ctx.MinY, subY);
                int ry1 = Math.Min(ctx.MaxY, subY + childSide);
                int slotBase = (cx << 4) | (cy << 2);
                for (int cz = cz0; cz <= cz1; cz++)
                {
                    int b = slotBase | cz;
                    ulong bit = 1UL << b;
                    int subZ = nodeZ + (cz << shift);

                    if ((childMask & bit) != 0UL)
                    {
                        uint childIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                        if (shift == 2)
                            CopyRegionLeaf4V2(in ctx, childIdx, subX, subY, subZ);
                        else
                            CopyRegionNodeV2(in ctx, childIdx, subX, subY, subZ, shift - 2);
                    }
                    else
                    {
                        int rz0 = Math.Max(ctx.MinZ, subZ);
                        int rz1 = Math.Min(ctx.MaxZ, subZ + childSide);
                        int zLen = rz1 - rz0;
                        int baseOff = (rx0 - ctx.MinX) * ctx.PlaneStride + (ry0 - ctx.MinY) * ctx.SizeZ + (rz0 - ctx.MinZ);
                        if ((leafMask & bit) != 0UL)
                        {
                            T val = ctx.ValBasePtr[firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)];
                            for (int x = 0; x < rx1 - rx0; x++)
                            {
                                int row = baseOff + x * ctx.PlaneStride;
                                for (int y = 0; y < ry1 - ry0; y++, row += ctx.SizeZ)
                                    new Span<T>(ctx.DstPtr + row, zLen).Fill(val);
                            }
                        }
                        else
                        {
                            for (int x = 0; x < rx1 - rx0; x++)
                            {
                                int row = baseOff + x * ctx.PlaneStride;
                                for (int y = 0; y < ry1 - ry0; y++, row += ctx.SizeZ)
                                    new Span<T>(ctx.DstPtr + row, zLen).Clear();
                            }
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Format v2 CopyTo (Full Parity: Linear, Brick4x4x4, Morton, Strided + SSE2 Transpose)
    // -------------------------------------------------------------------------

    private unsafe struct CopyToParallelV2State
    {
        public byte* DataPtr;
        public byte* LeafPtr;
        public T* ValBasePtr;
        public T* DstPtr;
        public nuint SafeExpandEnd;
        public byte* RootKind;       // 0 = Empty, 1 = Uniform, 2 = Child
        public uint* RootChildIdx;
        public T* RootUniformVal;
        public int Levels;
        public int Side;
        public int PlaneStride;
        public int RootShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static unsafe void CopyToFastV2(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset,
        Span<T> destination,
        DenseVoxelLayout layout)
    {
        if ((uint)levels > Octree.MaxLevels)
            throw new NotSupportedException("Dense expansion requires levels <= 9.");
        DenseVoxel.Validate(layout);
        int count = 1 << (levels * 3);
        if (destination.Length < count)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        var dst = destination.Slice(0, count);
        if (kind == Tree64StorageKind.Empty) { dst.Clear(); return; }
        if (kind == Tree64StorageKind.Uniform) { dst.Fill(ReadValueUnchecked(data, valuesOffset, 0)); return; }
        if (kind == Tree64StorageKind.Dense)
        {
            CopyToFast(data, levels, kind, valuesOffset, destination, layout);
            return;
        }

        int side = 1 << levels;
        if (!BitConverter.IsLittleEndian && ValueSize > 1)
        {
            ref byte dr = ref MemoryMarshal.GetReference(data);
            for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
            for (int z = 0; z < side; z++)
                dst[DenseVoxel.Index(x, y, z, side, layout)] = GetTreeTrustedV2(ref dr, levels, leafNodesOffset, valuesOffset, (uint)x, (uint)y, (uint)z, out _);
            return;
        }

        ref byte dataRef = ref MemoryMarshal.GetReference(data);
        ref byte leafBase = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ref T dstRef = ref MemoryMarshal.GetReference(dst);

        if (levels == 1)
        {
            dst.Clear();
            ulong lm = Unsafe.ReadUnaligned<ulong>(ref leafBase) & Tree64Codec.OddRootActiveMask;
            nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref leafBase, 8));
            while (lm != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(lm);
                int x = (b >> 4) & 1;
                int y = (b >> 2) & 1;
                int z = b & 1;
                Unsafe.Add(ref dstRef, (nuint)(uint)DenseVoxel.Index(x, y, z, 2, layout)) = Unsafe.Add(ref valBase, vc++);
                lm &= lm - 1UL;
            }
            return;
        }

        nuint totalValElems = (nuint)((data.Length - (int)valuesOffset) / ValueSize);
        nuint safeExpandEnd = totalValElems > 70 ? totalValElems - 70 : 0;

        if (levels == 2)
        {
            if (layout == DenseVoxelLayout.Brick4x4x4 || layout == DenseVoxelLayout.Linear)
                ExpandLeaf4Brick4x4x4V2(ref leafBase, ref valBase, 0u, ref dstRef, 0, safeExpandEnd);
            else if (layout == DenseVoxelLayout.Morton)
                ExpandLeaf4MortonV2(ref leafBase, ref valBase, 0u, ref dstRef, 0, safeExpandEnd);
            else
            {
                var st2 = new LinearStrides(layout, 4);
                ExpandLeaf4StridedV2(ref leafBase, ref valBase, 0u, ref dstRef, 0, st2.X, st2.Y, st2.Z, safeExpandEnd);
            }
            return;
        }

        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);

        if (levels >= 6)
        {
            int taskCount = (levels & 1) == 0 ? 16 : 4;
            var profile = levels == 6 ? VoxelWorkProfile.CoherenceSensitive : VoxelWorkProfile.BandwidthBound;
            if (VoxelWorkScheduler.ComputeTargetConcurrency(taskCount, profile) > 1)
            {
                CopyToParallelV2(data, dst, levels, leafNodesOffset, valuesOffset, safeExpandEnd, layout, taskCount, profile);
                return;
            }
        }

        if (layout == DenseVoxelLayout.Linear)
            ExpandNodeLinearV2(ref dataRef, ref leafBase, ref valBase, 0u, ref dstRef, 0, side, side * side, rootShift, rootMask, safeExpandEnd);
        else if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            int brickSide = side >> 2;
            ExpandNodeBrick4x4x4V2(ref dataRef, ref leafBase, ref valBase, 0u, ref dstRef,
                0, 0, 0, brickSide, brickSide * brickSide, rootShift, rootMask, safeExpandEnd);
        }
        else if (layout == DenseVoxelLayout.Morton)
            ExpandNodeMortonV2(ref dataRef, ref leafBase, ref valBase, 0u, ref dstRef, 0, rootShift, rootMask, safeExpandEnd);
        else
        {
            var strides = new LinearStrides(layout, side);
            ExpandNodeStridedV2(ref dataRef, ref leafBase, ref valBase, 0u, ref dstRef,
                0, strides.X, strides.Y, strides.Z, rootShift, rootMask, safeExpandEnd);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe void CopyToParallelV2(
        ReadOnlySpan<byte> data,
        Span<T> dst,
        int levels,
        uint leafNodesOffset,
        uint valuesOffset,
        nuint safeExpandEnd,
        DenseVoxelLayout layout,
        int taskCount,
        VoxelWorkProfile profile)
    {
        byte* rootKind = stackalloc byte[64];
        uint* rootChildIdx = stackalloc uint[64];
        T* rootUniformVal = stackalloc T[64];
        new Span<byte>(rootKind, 64).Clear();

        ref byte dataRef = ref MemoryMarshal.GetReference(data);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ref byte nr = ref Unsafe.Add(ref dataRef, Tree64Codec.HeaderSizeV2);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr) & rootMask;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & rootMask;
        uint childCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
        nuint valCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

        ulong remL = leafMask;
        while (remL != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(remL);
            rootKind[b] = 1;
            rootUniformVal[b] = Unsafe.Add(ref valBase, valCursor++);
            remL &= remL - 1UL;
        }
        ulong remC = childMask;
        while (remC != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(remC);
            rootKind[b] = 2;
            rootChildIdx[b] = childCursor++;
            remC &= remC - 1UL;
        }

        int side = 1 << levels;
        fixed (byte* dPtr = data)
        fixed (T* dstPtr = dst)
        {
            var st = new CopyToParallelV2State
            {
                DataPtr = dPtr,
                LeafPtr = dPtr + leafNodesOffset,
                ValBasePtr = (T*)(dPtr + valuesOffset),
                DstPtr = dstPtr,
                SafeExpandEnd = safeExpandEnd,
                RootKind = rootKind,
                RootChildIdx = rootChildIdx,
                RootUniformVal = rootUniformVal,
                Levels = levels,
                Side = side,
                PlaneStride = side * side,
                RootShift = Tree64Codec.RootShift(levels),
                Layout = layout,
                Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton && layout != DenseVoxelLayout.Brick4x4x4
                    ? new LinearStrides(layout, side)
                    : default
            };
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(taskCount, profile, &CopyToParallelV2Worker, null, (nint)(&st));
#else
            nint addr = (nint)(&st);
            VoxelWorkScheduler.Execute(taskCount, profile, t => CopyToParallelV2Worker(null, addr, t));
#endif
        }
    }

    private static unsafe void CopyToParallelV2Worker(object? _, nint stateAddr, int task)
    {
        ref readonly var s = ref *(CopyToParallelV2State*)stateAddr;
        ref byte dataRef = ref Unsafe.AsRef<byte>(s.DataPtr);
        ref byte leafBase = ref Unsafe.AsRef<byte>(s.LeafPtr);
        ref T valBase = ref Unsafe.AsRef<T>(s.ValBasePtr);
        ref T dstRef = ref Unsafe.AsRef<T>(s.DstPtr);

        bool isEven = (s.Levels & 1) == 0;
        int innerCount = isEven ? 4 : 2;
        int a0 = isEven ? (task >> 2) : (task >> 1);
        int a1 = isEven ? (task & 3) : (task & 1);
        int shift = s.RootShift;
        int step = 1 << shift;
        int nextShift = shift - 2;
        var layout = s.Layout;

        if (layout == DenseVoxelLayout.Linear)
        {
            nuint stepX = (nuint)(uint)(s.PlaneStride << shift);
            nuint stepY = (nuint)(uint)(s.Side << shift);
            nuint stepZ = (nuint)(uint)step;
            nuint baseXY = (nuint)(uint)a0 * stepX + (nuint)(uint)a1 * stepY;

            for (int cz = 0; cz < innerCount; cz++)
            {
                int b = (a0 << 4) | (a1 << 2) | cz;
                nuint slotOff = baseXY + (nuint)(uint)cz * stepZ;
                byte k = s.RootKind[b];
                if (k == 0)
                    FillCubeLinearZero(ref dstRef, slotOff, s.Side, s.PlaneStride, step);
                else if (k == 1)
                    FillCubeLinear(ref dstRef, slotOff, s.Side, s.PlaneStride, step, s.RootUniformVal[b]);
                else if (nextShift == 0)
                    ExpandLeaf4LinearV2(ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, (nuint)(uint)s.Side, (nuint)(uint)s.PlaneStride, s.SafeExpandEnd);
                else
                    ExpandNodeLinearV2(ref dataRef, ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, s.Side, s.PlaneStride, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
            }
            return;
        }

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            int brickSide = s.Side >> 2;
            int brickPlane = brickSide * brickSide;
            int brickStep = 1 << nextShift;
            int baseBX = a0 * brickStep;
            int baseBY = a1 * brickStep;

            for (int cz = 0; cz < innerCount; cz++)
            {
                int b = (a0 << 4) | (a1 << 2) | cz;
                int baseBZ = cz * brickStep;
                byte k = s.RootKind[b];
                if (k == 0)
                    FillBrickCubeZero(ref dstRef, baseBX, baseBY, baseBZ, brickSide, brickPlane, brickStep);
                else if (k == 1)
                    FillBrickCube(ref dstRef, baseBX, baseBY, baseBZ, brickSide, brickPlane, brickStep, s.RootUniformVal[b]);
                else if (nextShift == 0)
                    ExpandLeaf4Brick4x4x4V2(ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, baseBX * brickPlane + baseBY * brickSide + baseBZ, s.SafeExpandEnd);
                else
                    ExpandNodeBrick4x4x4V2(ref dataRef, ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, baseBX, baseBY, baseBZ, brickSide, brickPlane, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
            }
            return;
        }

        if (layout == DenseVoxelLayout.Morton)
        {
            int subVoxelShift = shift * 3;
            int subCount = 1 << subVoxelShift;
            ref byte t2mRef = ref MemoryMarshal.GetReference(Tree64LookupTables.Tree64ToMorton64);

            for (int cz = 0; cz < innerCount; cz++)
            {
                int b = (a0 << 4) | (a1 << 2) | cz;
                nuint slotMorton = (nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b) << subVoxelShift;
                byte k = s.RootKind[b];
                if (k == 0)
                    MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, slotMorton), subCount).Clear();
                else if (k == 1)
                    MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, slotMorton), subCount).Fill(s.RootUniformVal[b]);
                else if (nextShift == 0)
                    ExpandLeaf4MortonV2(ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotMorton, s.SafeExpandEnd);
                else
                    ExpandNodeMortonV2(ref dataRef, ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotMorton, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
            }
            return;
        }

        // General strided layouts: map (a0, a1, inner) onto the layout's (major, mid, unit-stride) axes for 0 false sharing!
        int sx = s.Strides.X, sy = s.Strides.Y, sz = s.Strides.Z;
        nuint stepSX = (nuint)(uint)(sx << shift);
        nuint stepSY = (nuint)(uint)(sy << shift);
        nuint stepSZ = (nuint)(uint)(sz << shift);

        for (int inner = 0; inner < innerCount; inner++)
        {
            int cx, cy, cz;
            switch (layout)
            {
                case DenseVoxelLayout.LinearXZY: cx = a0; cz = a1; cy = inner; break;
                case DenseVoxelLayout.LinearYXZ: cy = a0; cx = a1; cz = inner; break;
                case DenseVoxelLayout.LinearYZX: cy = a0; cz = a1; cx = inner; break;
                case DenseVoxelLayout.LinearZXY: cz = a0; cx = a1; cy = inner; break;
                default: /* LinearZYX */         cz = a0; cy = a1; cx = inner; break;
            }

            int b = (cx << 4) | (cy << 2) | cz;
            nuint slotOff = (nuint)(uint)cx * stepSX + (nuint)(uint)cy * stepSY + (nuint)(uint)cz * stepSZ;
            byte k = s.RootKind[b];
            if (k == 0)
                FillCubeStridedZero(ref dstRef, slotOff, sx, sy, sz, step);
            else if (k == 1)
                FillCubeStrided(ref dstRef, slotOff, sx, sy, sz, step, s.RootUniformVal[b]);
            else if (nextShift == 0)
                ExpandLeaf4StridedV2(ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, sx, sy, sz, s.SafeExpandEnd);
            else
                ExpandNodeStridedV2(ref dataRef, ref leafBase, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4Brick4x4x4V2(ref byte leafBase, ref T valBase, uint leafIdx, ref T dstRef, int brickIdx, nuint safeExpandEnd)
    {
        ref byte lr = ref Unsafe.Add(ref leafBase, (nuint)leafIdx << 4);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
        ref T dstBrick = ref Unsafe.Add(ref dstRef, (nuint)(uint)(brickIdx << 6));

        if (leafMask == 0UL) { ClearContiguous64(ref dstBrick); return; }

        uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
        ref T src = ref Unsafe.Add(ref valBase, (nuint)firstVal);

        if (leafMask == ulong.MaxValue)
        {
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<T, byte>(ref dstBrick), ref Unsafe.As<T, byte>(ref src), (uint)(64 * ValueSize));
            return;
        }

#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported && (nuint)firstVal < safeExpandEnd)
        {
            ExpandLeaf4Brick4x4x4UInt32PartialAvx2(leafMask, ref Unsafe.As<T, uint>(ref valBase), firstVal,
                ref Unsafe.As<T, uint>(ref dstBrick));
            return;
        }
#endif

        ClearContiguous64(ref dstBrick);
        nuint vIdx = 0;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            rem &= rem - 1UL;
            Unsafe.Add(ref dstBrick, (nuint)(uint)b) = Unsafe.Add(ref src, vIdx++);
        }
    }

    private static void ExpandNodeBrick4x4x4V2(
        ref byte dataRef, ref byte leafBase, ref T valBase, uint nodeIdx, ref T dstRef,
        int baseBX, int baseBY, int baseBZ, int brickSide, int brickPlane, int childShift, ulong activeMask, nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr) & activeMask;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & activeMask;
        uint childCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
        nuint valCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

        int nextShift = childShift - 2;
        int brickStep = 1 << nextShift;

        ulong rem = activeMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int bx = baseBX + ((b >> 4) & 3) * brickStep;
            int by = baseBY + ((b >> 2) & 3) * brickStep;
            int bz = baseBZ + (b & 3) * brickStep;

            if ((childMask & bit) != 0UL)
            {
                uint cIdx = childCursor++;
                if (nextShift == 0)
                    ExpandLeaf4Brick4x4x4V2(ref leafBase, ref valBase, cIdx, ref dstRef, bx * brickPlane + by * brickSide + bz, safeExpandEnd);
                else
                    ExpandNodeBrick4x4x4V2(ref dataRef, ref leafBase, ref valBase, cIdx, ref dstRef, bx, by, bz, brickSide, brickPlane, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            }
            else if ((leafMask & bit) != 0UL)
            {
                T lv = Unsafe.Add(ref valBase, valCursor++);
                FillBrickCube(ref dstRef, bx, by, bz, brickSide, brickPlane, brickStep, lv);
            }
            else
            {
                FillBrickCubeZero(ref dstRef, bx, by, bz, brickSide, brickPlane, brickStep);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4LinearV2(
        ref byte leafBase, ref T valBase, uint leafIdx, ref T dstRef,
        nuint baseOff, nuint rowStride, nuint planeStride, nuint safeExpandEnd)
    {
        ref byte lr = ref Unsafe.Add(ref leafBase, (nuint)leafIdx << 4);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));

        if (leafMask == 0UL)
        {
            nuint px = baseOff;
            for (int x = 0; x < 4; x++, px += planeStride)
            {
                WriteRow4Zero(ref dstRef, px);
                WriteRow4Zero(ref dstRef, px + rowStride);
                WriteRow4Zero(ref dstRef, px + rowStride * 2);
                WriteRow4Zero(ref dstRef, px + rowStride * 3);
            }
            return;
        }

        if (leafMask == ulong.MaxValue)
        {
            nuint px = baseOff;
            for (int x = 0; x < 4; x++, px += planeStride, vc += 16)
            {
                CopyRow4(ref valBase, vc, ref dstRef, px);
                CopyRow4(ref valBase, vc + 4, ref dstRef, px + rowStride);
                CopyRow4(ref valBase, vc + 8, ref dstRef, px + rowStride * 2);
                CopyRow4(ref valBase, vc + 12, ref dstRef, px + rowStride * 3);
            }
            return;
        }

#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported && vc < safeExpandEnd)
        {
            ExpandLeaf4LinearUInt32PartialAvx2(leafMask, ref Unsafe.As<T, uint>(ref valBase), vc,
                ref Unsafe.As<T, uint>(ref dstRef), baseOff, rowStride, planeStride);
            return;
        }
#endif

        nuint ox = baseOff;
        for (int x = 0; x < 4; x++, ox += planeStride)
        {
            uint pm = (uint)(leafMask >> (x << 4)) & 0xFFFFu;
            if (pm == 0u)
            {
                WriteRow4Zero(ref dstRef, ox);
                WriteRow4Zero(ref dstRef, ox + rowStride);
                WriteRow4Zero(ref dstRef, ox + rowStride * 2);
                WriteRow4Zero(ref dstRef, ox + rowStride * 3);
                continue;
            }
            nuint oy = ox;
            for (int y = 0; y < 4; y++, oy += rowStride, pm >>= 4)
            {
                uint nib = pm & 0xFu;
                if (nib == 0u)
                {
                    WriteRow4Zero(ref dstRef, oy);
                }
                else if (nib == 0xFu)
                {
                    CopyRow4(ref valBase, vc, ref dstRef, oy);
                    vc += 4;
                }
                else
                {
                    WriteRow4Zero(ref dstRef, oy);
                    do
                    {
                        int dz = Tree64BitOps.TrailingZeroCount(nib);
                        Unsafe.Add(ref dstRef, oy + (nuint)(uint)dz) = Unsafe.Add(ref valBase, vc++);
                        nib &= nib - 1u;
                    } while (nib != 0u);
                }
            }
        }
    }

    private static void ExpandNodeLinearV2(
        ref byte dataRef, ref byte leafBase, ref T valBase, uint nodeIdx, ref T dstRef,
        nuint baseOff, int side, int planeStride, int shift, ulong activeMask, nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr) & activeMask;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & activeMask;
        uint childCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
        nuint valCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

        int step = 1 << shift;
        nuint stepX = (nuint)(uint)(planeStride << shift);
        nuint stepY = (nuint)(uint)(side << shift);
        nuint stepZ = (nuint)(uint)step;

        ulong emptyMask = activeMask & ~(childMask | leafMask);
        while (emptyMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(emptyMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            FillCubeLinearZero(ref dstRef, off, side, planeStride, step);
            emptyMask &= emptyMask - 1UL;
        }

        while (leafMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(leafMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            FillCubeLinear(ref dstRef, off, side, planeStride, step, Unsafe.Add(ref valBase, valCursor++));
            leafMask &= leafMask - 1UL;
        }

        int nextShift = shift - 2;
        nuint uSide = (nuint)(uint)side;
        nuint uPlane = (nuint)(uint)planeStride;
        while (childMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(childMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            if (nextShift == 0)
                ExpandLeaf4LinearV2(ref leafBase, ref valBase, childCursor++, ref dstRef, off, uSide, uPlane, safeExpandEnd);
            else
                ExpandNodeLinearV2(ref dataRef, ref leafBase, ref valBase, childCursor++, ref dstRef, off, side, planeStride, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

    private static void ExpandNodeMortonV2(
        ref byte dataRef, ref byte leafBase, ref T valBase, uint nodeIdx, ref T dstRef,
        nuint mortonBase, int shift, ulong activeMask, nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr) & activeMask;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & activeMask;
        uint childCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
        nuint valCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

        int subVoxelShift = shift * 3;
        int subCount = 1 << subVoxelShift;
        ref byte t2mRef = ref MemoryMarshal.GetReference(Tree64LookupTables.Tree64ToMorton64);

        ulong emptyMask = activeMask & ~(childMask | leafMask);
        while (emptyMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(emptyMask);
            nuint off = mortonBase + ((nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b) << subVoxelShift);
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, off), subCount).Clear();
            emptyMask &= emptyMask - 1UL;
        }

        while (leafMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(leafMask);
            nuint off = mortonBase + ((nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b) << subVoxelShift);
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, off), subCount).Fill(Unsafe.Add(ref valBase, valCursor++));
            leafMask &= leafMask - 1UL;
        }

        int nextShift = shift - 2;
        while (childMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(childMask);
            nuint off = mortonBase + ((nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b) << subVoxelShift);
            if (nextShift == 0)
                ExpandLeaf4MortonV2(ref leafBase, ref valBase, childCursor++, ref dstRef, off, safeExpandEnd);
            else
                ExpandNodeMortonV2(ref dataRef, ref leafBase, ref valBase, childCursor++, ref dstRef, off, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4MortonV2(
        ref byte leafBase, ref T valBase, uint leafIdx, ref T dstRef, nuint mortonBase, nuint safeExpandEnd)
    {
        ref byte lr = ref Unsafe.Add(ref leafBase, (nuint)leafIdx << 4);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
        ref T blockRef = ref Unsafe.Add(ref dstRef, mortonBase);

#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported)
        {
            ExpandLeaf4MortonUInt32Avx2(leafMask, ref Unsafe.As<T, uint>(ref valBase), vc, safeExpandEnd,
                ref Unsafe.As<T, uint>(ref blockRef));
            return;
        }
#endif

        if (leafMask != ulong.MaxValue)
            MemoryMarshal.CreateSpan(ref blockRef, 64).Clear();

        if (leafMask == 0UL)
            return;

        ref byte t2mRef = ref MemoryMarshal.GetReference(Tree64LookupTables.Tree64ToMorton64);
        if (leafMask == ulong.MaxValue)
        {
            for (nuint b = 0; b < 64; b++)
                Unsafe.Add(ref blockRef, (nuint)Unsafe.Add(ref t2mRef, b)) = Unsafe.Add(ref valBase, vc + b);
            return;
        }

        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            Unsafe.Add(ref blockRef, (nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b)) = Unsafe.Add(ref valBase, vc++);
            rem &= rem - 1UL;
        }
    }

    private static void ExpandNodeStridedV2(
        ref byte dataRef, ref byte leafBase, ref T valBase, uint nodeIdx, ref T dstRef,
        nuint baseOff, int sx, int sy, int sz, int shift, ulong activeMask, nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIdx << 5));
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nr) & activeMask;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & activeMask;
        uint childCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
        nuint valCursor = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

        int step = 1 << shift;
        nuint stepX = (nuint)(uint)(sx << shift);
        nuint stepY = (nuint)(uint)(sy << shift);
        nuint stepZ = (nuint)(uint)(sz << shift);

        ulong emptyMask = activeMask & ~(childMask | leafMask);
        while (emptyMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(emptyMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            FillCubeStridedZero(ref dstRef, off, sx, sy, sz, step);
            emptyMask &= emptyMask - 1UL;
        }

        while (leafMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(leafMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            FillCubeStrided(ref dstRef, off, sx, sy, sz, step, Unsafe.Add(ref valBase, valCursor++));
            leafMask &= leafMask - 1UL;
        }

        int nextShift = shift - 2;
        while (childMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(childMask);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * stepX + (nuint)((b >> 2) & 3) * stepY + (nuint)(b & 3) * stepZ;
            if (nextShift == 0)
                ExpandLeaf4StridedV2(ref leafBase, ref valBase, childCursor++, ref dstRef, off, sx, sy, sz, safeExpandEnd);
            else
                ExpandNodeStridedV2(ref dataRef, ref leafBase, ref valBase, childCursor++, ref dstRef, off, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4StridedV2(
        ref byte leafBase, ref T valBase, uint leafIdx, ref T dstRef,
        nuint baseOff, int sx, int sy, int sz, nuint safeExpandEnd)
    {
        ref byte lr = ref Unsafe.Add(ref leafBase, (nuint)leafIdx << 4);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));

        if (leafMask == 0UL)
        {
            FillCubeStridedZero(ref dstRef, baseOff, sx, sy, sz, 4);
            return;
        }

#if NET10_0_OR_GREATER
        if (sx == 1 && Unsafe.SizeOf<T>() == 4 && Sse2.IsSupported)
        {
            ExpandLeaf4StridedUnitXUInt32(leafMask, ref Unsafe.As<T, uint>(ref valBase), vc, safeExpandEnd,
                ref Unsafe.As<T, uint>(ref dstRef), baseOff, (nuint)(uint)sy, (nuint)(uint)sz);
            return;
        }
#endif

        if (leafMask != ulong.MaxValue)
            FillCubeStridedZero(ref dstRef, baseOff, sx, sy, sz, 4);

        nuint ux = (nuint)(uint)sx;
        nuint uy = (nuint)(uint)sy;
        nuint uz = (nuint)(uint)sz;

        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            nuint off = baseOff + (nuint)((b >> 4) & 3) * ux + (nuint)((b >> 2) & 3) * uy + (nuint)(b & 3) * uz;
            Unsafe.Add(ref dstRef, off) = Unsafe.Add(ref valBase, vc++);
            rem &= rem - 1UL;
        }
    }

    // -------------------------------------------------------------------------
    // Format v2 -> Octree<T> v2 (Direct Single-Pass & Parallel L3 Fusion via V2OctreeReader!)
    // -------------------------------------------------------------------------

    internal static byte[] ToOctreeV2FromPacketV2(
        ReadOnlySpan<byte> data, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset) =>
        ToOctreeV2OwnedCore<V2OctreeReader>(data, levels, kind, leafNodesOffset, valuesOffset);

    internal static bool TryToOctreeV2FromPacketV2(
        ReadOnlySpan<byte> data, int levels, Tree64StorageKind kind, uint leafNodesOffset, uint valuesOffset,
        Span<byte> destination, out int bytesWritten) =>
        TryToOctreeV2Core<V2OctreeReader>(data, levels, kind, leafNodesOffset, valuesOffset, destination, out bytesWritten);

    internal static byte[] TranscodeV2ToV1Owned(ReadOnlySpan<byte> v2Data, int levels, Tree64StorageKind kind, uint internalCount, uint leafCount, uint leafNodesOffset, uint valueCount, uint valuesOffset)
    {
        if (kind == Tree64StorageKind.Empty) return BuildUniformOwned(default, levels);
        if (kind == Tree64StorageKind.Uniform) return BuildUniformOwned(ReadValueUnchecked(v2Data, valuesOffset, 0), levels);
        if (kind == Tree64StorageKind.Dense)
        {
            int voxels = 1 << (levels * 3);
            int total = Tree64Codec.HeaderSize + Tree64Codec.AlignUp(voxels * ValueSize, 4);
            byte[] v1Dense = AllocatePacketBytes(total);
            Tree64Codec.WriteHeader(v1Dense, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Dense, 0u, (uint)voxels, Tree64Codec.HeaderSize);
            v2Data.Slice((int)valuesOffset, voxels * ValueSize).CopyTo(v1Dense.AsSpan(Tree64Codec.HeaderSize));
            return v1Dense;
        }

        int totalNodes = checked((int)(internalCount + leafCount));
        var v1Nodes = ArrayPool<Tree64Node>.Shared.Rent(totalNodes);
        try
        {
            int rootShift = Tree64Codec.RootShift(levels);
            if (rootShift == 0)
            {
                var l0 = Tree64Codec.ReadLeafNodeV2Unchecked(v2Data, leafNodesOffset, 0u);
                v1Nodes[0] = new Tree64Node(0UL, l0.LeafMask, 0u, l0.FirstValueIndex);
            }
            else
            {
                // Internal nodes keep indices [0 .. internalCount); leaf nodes sit at [internalCount .. internalCount + leafCount).
                // Remap shift==2 internal nodes' FirstChildIndex += internalCount via BFS walk of internals.
                var q = ArrayPool<BfsEntryV2>.Shared.Rent((int)internalCount);
                try
                {
                    q[0] = new BfsEntryV2 { V1Index = 0u, Shift = (byte)rootShift };
                    int qh = 0, qt = 1;
                    while (qh < qt)
                    {
                        var cur = q[qh++];
                        var n = Tree64Codec.ReadInternalNodeV2Unchecked(v2Data, cur.V1Index);
                        uint fc = n.FirstChildIndex;
                        int cc = Tree64BitOps.PopCount(n.ChildMask);
                        if (cc > 0)
                        {
                            if (cur.Shift == 2)
                                fc += internalCount;
                            else
                                for (int c = 0; c < cc; c++)
                                    q[qt++] = new BfsEntryV2 { V1Index = n.FirstChildIndex + (uint)c, Shift = (byte)(cur.Shift - 2) };
                        }
                        v1Nodes[(int)cur.V1Index] = new Tree64Node(n.ChildMask, n.LeafMask, fc, n.FirstValueIndex);
                    }
                }
                finally { ArrayPool<BfsEntryV2>.Shared.Return(q); }

                for (uint l = 0; l < leafCount; l++)
                {
                    var ln = Tree64Codec.ReadLeafNodeV2Unchecked(v2Data, leafNodesOffset, l);
                    v1Nodes[(int)(internalCount + l)] = new Tree64Node(0UL, ln.LeafMask, 0u, ln.FirstValueIndex);
                }
            }

            int totalV1Bytes = ComputeTreeByteLength(totalNodes, (int)valueCount, out int v1ValOff);
            byte[] v1 = AllocatePacketBytes(totalV1Bytes);
            Tree64Codec.WriteHeader(v1, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree, (uint)totalNodes, valueCount, (uint)v1ValOff);
            int rawEnd = Tree64Codec.HeaderSize + totalNodes * Tree64Node.ByteSize;
            if (v1ValOff > rawEnd) v1.AsSpan(rawEnd, v1ValOff - rawEnd).Clear();
            int valEnd = v1ValOff + (int)valueCount * ValueSize;
            if (totalV1Bytes > valEnd) v1.AsSpan(valEnd, totalV1Bytes - valEnd).Clear();

            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(v1Nodes.AsSpan(0, totalNodes)).CopyTo(v1.AsSpan(Tree64Codec.HeaderSize));
                if (valueCount > 0)
                    v2Data.Slice((int)valuesOffset, (int)valueCount * ValueSize).CopyTo(v1.AsSpan(v1ValOff));
            }
            else
            {
                for (int i = 0; i < totalNodes; i++) Tree64Codec.WriteNodeUnchecked(v1, i, in v1Nodes[i]);
                for (int i = 0; i < (int)valueCount; i++) WriteValueUnchecked(v1, v1ValOff, i, ReadValueUnchecked(v2Data, valuesOffset, (uint)i));
            }
            return v1;
        }
        finally
        {
            ArrayPool<Tree64Node>.Shared.Return(v1Nodes);
        }
    }

    internal static byte[] TranscodeV1ToV2Owned(ReadOnlySpan<byte> v1Data)
    {
        Tree64Codec.TryReadHeader(v1Data, VoxelType<T>.SizeCode, out int levels, out var kind,
            out uint nodeCount, out uint valueCount, out uint valuesOffset);
        if (kind == Tree64StorageKind.Empty) return BuildUniformOwnedV2(default, levels);
        if (kind == Tree64StorageKind.Uniform) return BuildUniformOwnedV2(ReadValueUnchecked(v1Data, valuesOffset, 0), levels);
        if (kind == Tree64StorageKind.Dense)
        {
            int voxels = 1 << (levels * 3);
            int total = Tree64Codec.HeaderSizeV2 + Tree64Codec.AlignUp(voxels * ValueSize, 4);
            byte[] v2Dense = AllocatePacketBytes(total);
            Tree64Codec.WriteHeaderV2(v2Dense, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Dense,
                0u, 0u, Tree64Codec.HeaderSizeV2, (uint)voxels, Tree64Codec.HeaderSizeV2);
            v1Data.Slice((int)valuesOffset, voxels * ValueSize).CopyTo(v2Dense.AsSpan(Tree64Codec.HeaderSizeV2));
            return v2Dense;
        }

        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<Tree64Node> nodes = MemoryMarshal.Cast<byte, Tree64Node>(v1Data.Slice(Tree64Codec.HeaderSize, (int)nodeCount * Tree64Node.ByteSize));
            ReadOnlySpan<T> vals = MemoryMarshal.Cast<byte, T>(v1Data.Slice((int)valuesOffset, (int)valueCount * ValueSize));
            TrySerializeNodesAndValuesV2(nodes, vals, levels, Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true);
            return owned!;
        }

        var tmpNodes = ArrayPool<Tree64Node>.Shared.Rent((int)nodeCount);
        var tmpVals = ArrayPool<T>.Shared.Rent(Math.Max(1, (int)valueCount));
        try
        {
            for (int i = 0; i < (int)nodeCount; i++) tmpNodes[i] = Tree64Codec.ReadNodeUnchecked(v1Data, (uint)i);
            for (int i = 0; i < (int)valueCount; i++) tmpVals[i] = ReadValueUnchecked(v1Data, valuesOffset, (uint)i);
            TrySerializeNodesAndValuesV2(tmpNodes.AsSpan(0, (int)nodeCount), tmpVals.AsSpan(0, (int)valueCount), levels,
                Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true);
            return owned!;
        }
        finally
        {
            ArrayPool<Tree64Node>.Shared.Return(tmpNodes);
            ArrayPool<T>.Shared.Return(tmpVals);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static byte[] ApplyLeafMixedDirectV2(
        ReadOnlySpan<byte> srcData, int levels,
        uint internalCount, uint leafCount, uint leafNodesOffset, uint valueCount, uint valuesOffset,
        uint leafIdx, ulong oldLeafMask, uint oldFirstVal,
        ulong newLeafMask, ReadOnlySpan<T> newLeafVals)
    {
        int oldCnt = Tree64BitOps.PopCount(oldLeafMask);
        int newCnt = newLeafVals.Length;
        int delta = newCnt - oldCnt;
        int newValCount = (int)valueCount + delta;

        int totalBytes = ComputeTreeV2ByteLength((int)internalCount, (int)leafCount, newValCount, out int newLeafOff, out int newValOff);
        byte[] encoded = AllocatePacketBytes(totalBytes);
        Tree64Codec.WriteHeaderV2(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            internalCount, leafCount, (uint)newLeafOff, (uint)newValCount, (uint)newValOff);

        int rawLeafEnd = newLeafOff + (int)leafCount * Tree64LeafNodeV2.ByteSize;
        if (newValOff > rawLeafEnd)
            encoded.AsSpan(rawLeafEnd, newValOff - rawLeafEnd).Clear();
        int rawValEnd = newValOff + newValCount * ValueSize;
        if (totalBytes > rawValEnd)
            encoded.AsSpan(rawValEnd, totalBytes - rawValEnd).Clear();

        // Copy internals + leaves directly (100% same counts/offsets).
        if (internalCount > 0u)
            srcData.Slice(Tree64Codec.HeaderSizeV2, (int)internalCount * Tree64InternalNodeV2.ByteSize)
                .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSizeV2, (int)internalCount * Tree64InternalNodeV2.ByteSize));
        srcData.Slice((int)leafNodesOffset, (int)leafCount * Tree64LeafNodeV2.ByteSize)
            .CopyTo(encoded.AsSpan(newLeafOff, (int)leafCount * Tree64LeafNodeV2.ByteSize));

        Span<Tree64LeafNodeV2> dstLeaves = MemoryMarshal.Cast<byte, Tree64LeafNodeV2>(
            encoded.AsSpan(newLeafOff, (int)leafCount * Tree64LeafNodeV2.ByteSize));
        dstLeaves[(int)leafIdx] = new Tree64LeafNodeV2(newLeafMask, oldFirstVal, (uint)newCnt);

        if (delta != 0)
        {
            uint threshold = oldFirstVal + (uint)oldCnt;
            if (internalCount > 0u)
            {
                Span<Tree64InternalNodeV2> dstInts = MemoryMarshal.Cast<byte, Tree64InternalNodeV2>(
                    encoded.AsSpan(Tree64Codec.HeaderSizeV2, (int)internalCount * Tree64InternalNodeV2.ByteSize));
                ref Tree64InternalNodeV2 ir = ref MemoryMarshal.GetReference(dstInts);
                nuint iLen = internalCount;
                for (nuint i = 0; i < iLen; i++)
                {
                    ref Tree64InternalNodeV2 cur = ref Unsafe.Add(ref ir, i);
                    if (cur.LeafMask != 0UL && cur.FirstValueIndex >= threshold)
                        cur = new Tree64InternalNodeV2(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex, (uint)((int)cur.FirstValueIndex + delta), cur.Flags);
                }
            }
            ref Tree64LeafNodeV2 lr = ref MemoryMarshal.GetReference(dstLeaves);
            nuint lLen = leafCount;
            nuint skipLeaf = leafIdx;
            for (nuint i = 0; i < lLen; i++)
            {
                if (i == skipLeaf) continue;
                ref Tree64LeafNodeV2 cur = ref Unsafe.Add(ref lr, i);
                if (cur.FirstValueIndex >= threshold)
                    cur = new Tree64LeafNodeV2(cur.LeafMask, (uint)((int)cur.FirstValueIndex + delta), cur.ValuePopCount);
            }
        }

        // Splice values directly in 2 contiguous block copies + new leaf slice.
        int prefixBytes = (int)oldFirstVal * ValueSize;
        if (prefixBytes > 0)
            srcData.Slice((int)valuesOffset, prefixBytes).CopyTo(encoded.AsSpan(newValOff, prefixBytes));

        int leafBytes = newCnt * ValueSize;
        MemoryMarshal.AsBytes(newLeafVals).CopyTo(encoded.AsSpan(newValOff + prefixBytes, leafBytes));

        int oldEnd = (int)oldFirstVal + oldCnt;
        int suffixBytes = ((int)valueCount - oldEnd) * ValueSize;
        if (suffixBytes > 0)
            srcData.Slice((int)valuesOffset + oldEnd * ValueSize, suffixBytes)
                .CopyTo(encoded.AsSpan(newValOff + prefixBytes + leafBytes, suffixBytes));

        return encoded;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static byte[] ApplyCoarseSplitDirectV2(
        ReadOnlySpan<byte> srcData, int levels,
        uint internalCount, uint leafCount, uint leafNodesOffset, uint valueCount, uint valuesOffset,
        uint parentIdx, int curSlot, int splitShift, T bg,
        int targetX, int targetY, int targetZ,
        ulong newLeafMask, ReadOnlySpan<T> newLeafVals)
    {
        ulong curBit = 1UL << curSlot;
        bool bgNonZero = !IsZero(in bg);
        Tree64InternalNodeV2 parentNode = Tree64Codec.ReadInternalNodeV2Unchecked(srcData, parentIdx);

        int extraInternals = (splitShift >> 1) - 1; // 0 when splitShift==2, 1 when splitShift==4, ...
        int newInternalCount = (int)internalCount + extraInternals;
        int newLeafCount = (int)leafCount + 1;

        int remValPos = bgNonZero
            ? (int)parentNode.FirstValueIndex + Tree64BitOps.PopCountPrefix(parentNode.LeafMask, curSlot)
            : -1;
        uint oldParentValEnd = bgNonZero
            ? parentNode.FirstValueIndex + (uint)Tree64BitOps.PopCount(parentNode.LeafMask)
            : uint.MaxValue;

        int baseValCount = (int)valueCount - (bgNonZero ? 1 : 0);
        int addedInterVals = bgNonZero ? extraInternals * 63 : 0;
        int newValCount = baseValCount + addedInterVals + newLeafVals.Length;

        int totalBytes = ComputeTreeV2ByteLength(newInternalCount, newLeafCount, newValCount, out int newLeafOff, out int newValOff);
        byte[] encoded = AllocatePacketBytes(totalBytes);
        Tree64Codec.WriteHeaderV2(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)newInternalCount, (uint)newLeafCount, (uint)newLeafOff, (uint)newValCount, (uint)newValOff);

        int rawLeafEnd = newLeafOff + newLeafCount * Tree64LeafNodeV2.ByteSize;
        if (newValOff > rawLeafEnd)
            encoded.AsSpan(rawLeafEnd, newValOff - rawLeafEnd).Clear();
        int rawValEnd = newValOff + newValCount * ValueSize;
        if (totalBytes > rawValEnd)
            encoded.AsSpan(rawValEnd, totalBytes - rawValEnd).Clear();

        Span<Tree64InternalNodeV2> dstInts = MemoryMarshal.Cast<byte, Tree64InternalNodeV2>(
            encoded.AsSpan(Tree64Codec.HeaderSizeV2, newInternalCount * Tree64InternalNodeV2.ByteSize));
        Span<Tree64LeafNodeV2> dstLeaves = MemoryMarshal.Cast<byte, Tree64LeafNodeV2>(
            encoded.AsSpan(newLeafOff, newLeafCount * Tree64LeafNodeV2.ByteSize));

        int oldParentChildCnt = Tree64BitOps.PopCount(parentNode.ChildMask);
        int insertPos = Tree64BitOps.PopCountPrefix(parentNode.ChildMask, curSlot);

        // Copy values (removing 1 slot at remValPos if bgNonZero) before writing new spine/leaf values.
        if (bgNonZero)
        {
            int preBytes = remValPos * ValueSize;
            if (preBytes > 0)
                srcData.Slice((int)valuesOffset, preBytes).CopyTo(encoded.AsSpan(newValOff, preBytes));
            int postCount = (int)valueCount - (remValPos + 1);
            if (postCount > 0)
                srcData.Slice((int)valuesOffset + (remValPos + 1) * ValueSize, postCount * ValueSize)
                    .CopyTo(encoded.AsSpan(newValOff + preBytes, postCount * ValueSize));
        }
        else if (valueCount > 0u)
        {
            srcData.Slice((int)valuesOffset, (int)valueCount * ValueSize)
                .CopyTo(encoded.AsSpan(newValOff, (int)valueCount * ValueSize));
        }

        Span<T> dstVals = MemoryMarshal.Cast<byte, T>(encoded.AsSpan(newValOff, newValCount * ValueSize));
        int valCursor = baseValCount;

        // Walk source internals once from root to know which internals are shift==2 vs shift>=4 (layout-independent!).
        int rootShift = Tree64Codec.RootShift(levels);
        uint[]? rentedWalkIdx = null;
        byte[]? rentedWalkShift = null;
        Span<uint> walkIdx = internalCount <= 128u
            ? stackalloc uint[128]
            : (rentedWalkIdx = ArrayPool<uint>.Shared.Rent((int)internalCount));
        Span<byte> walkShift = internalCount <= 128u
            ? stackalloc byte[128]
            : (rentedWalkShift = ArrayPool<byte>.Shared.Rent((int)internalCount));

        try
        {
            if (extraInternals == 0)
            {
                // splitShift == 2: internals stay at exact indices; insert 1 leaf at leafInsertIdx!
                int leafInsertIdx = oldParentChildCnt == 0 ? (int)leafCount : (int)parentNode.FirstChildIndex + insertPos;

                srcData.Slice(Tree64Codec.HeaderSizeV2, (int)internalCount * Tree64InternalNodeV2.ByteSize)
                    .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSizeV2, (int)internalCount * Tree64InternalNodeV2.ByteSize));

                if (leafInsertIdx > 0)
                    srcData.Slice((int)leafNodesOffset, leafInsertIdx * Tree64LeafNodeV2.ByteSize)
                        .CopyTo(encoded.AsSpan(newLeafOff, leafInsertIdx * Tree64LeafNodeV2.ByteSize));
                int tailLeaves = (int)leafCount - leafInsertIdx;
                if (tailLeaves > 0)
                    srcData.Slice((int)leafNodesOffset + leafInsertIdx * Tree64LeafNodeV2.ByteSize, tailLeaves * Tree64LeafNodeV2.ByteSize)
                        .CopyTo(encoded.AsSpan(newLeafOff + (leafInsertIdx + 1) * Tree64LeafNodeV2.ByteSize, tailLeaves * Tree64LeafNodeV2.ByteSize));

                // Fix up shift==2 internal nodes' FirstChildIndex (+1 for >= leafInsertIdx) via root walk on srcData.
                uint childThresh = (uint)leafInsertIdx;
                int wHead = 0, wTail = 1;
                walkIdx[0] = 0u;
                walkShift[0] = (byte)rootShift;
                while (wHead < wTail)
                {
                    uint ni = walkIdx[wHead];
                    int sh = walkShift[wHead++];
                    var srcN = Tree64Codec.ReadInternalNodeV2Unchecked(srcData, ni);
                    if (sh == 2)
                    {
                        if (ni != parentIdx && srcN.ChildMask != 0UL && srcN.FirstChildIndex >= childThresh)
                        {
                            ref Tree64InternalNodeV2 d = ref dstInts[(int)ni];
                            d = new Tree64InternalNodeV2(d.ChildMask, d.LeafMask, d.FirstChildIndex + 1u, d.FirstValueIndex, d.Flags);
                        }
                    }
                    else
                    {
                        int cc = Tree64BitOps.PopCount(srcN.ChildMask);
                        byte nsh = (byte)(sh - 2);
                        for (int c = 0; c < cc; c++)
                        {
                            walkIdx[wTail] = srcN.FirstChildIndex + (uint)c;
                            walkShift[wTail++] = nsh;
                        }
                    }
                }

                if (bgNonZero)
                {
                    for (int i = 0; i < (int)internalCount; i++)
                    {
                        if (i == (int)parentIdx) continue;
                        ref Tree64InternalNodeV2 cur = ref dstInts[i];
                        if (cur.LeafMask != 0UL && cur.FirstValueIndex >= oldParentValEnd)
                            cur = new Tree64InternalNodeV2(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex, cur.FirstValueIndex - 1u, cur.Flags);
                    }
                    for (int i = 0; i < newLeafCount; i++)
                    {
                        if (i == leafInsertIdx) continue;
                        ref Tree64LeafNodeV2 cur = ref dstLeaves[i];
                        if (cur.FirstValueIndex >= oldParentValEnd)
                            cur = new Tree64LeafNodeV2(cur.LeafMask, cur.FirstValueIndex - 1u, cur.ValuePopCount);
                    }
                }

                ulong newParentLeafMask = bgNonZero ? (parentNode.LeafMask & ~curBit) : parentNode.LeafMask;
                dstInts[(int)parentIdx] = new Tree64InternalNodeV2(
                    parentNode.ChildMask | curBit,
                    newParentLeafMask,
                    oldParentChildCnt == 0 ? (uint)leafInsertIdx : parentNode.FirstChildIndex,
                    newParentLeafMask != 0UL ? parentNode.FirstValueIndex : 0u,
                    parentNode.Flags);

                uint leafFv = (uint)valCursor;
                newLeafVals.CopyTo(dstVals.Slice(valCursor, newLeafVals.Length));
                dstLeaves[leafInsertIdx] = new Tree64LeafNodeV2(newLeafMask, leafFv, (uint)newLeafVals.Length);
            }
            else
            {
                // splitShift >= 4: insert first new internal at intInsertIdx, append remaining internals & 1 leaf at end!
                int intInsertIdx = oldParentChildCnt == 0 ? (int)internalCount : (int)parentNode.FirstChildIndex + insertPos;
                int parentIdxNew = intInsertIdx <= (int)parentIdx ? (int)parentIdx + 1 : (int)parentIdx;

                if (intInsertIdx > 0)
                    srcData.Slice(Tree64Codec.HeaderSizeV2, intInsertIdx * Tree64InternalNodeV2.ByteSize)
                        .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSizeV2, intInsertIdx * Tree64InternalNodeV2.ByteSize));
                int tailInts = (int)internalCount - intInsertIdx;
                if (tailInts > 0)
                    srcData.Slice(Tree64Codec.HeaderSizeV2 + intInsertIdx * Tree64InternalNodeV2.ByteSize, tailInts * Tree64InternalNodeV2.ByteSize)
                        .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSizeV2 + (intInsertIdx + 1) * Tree64InternalNodeV2.ByteSize, tailInts * Tree64InternalNodeV2.ByteSize));

                // Leaves keep exact indices [0..leafCount), new leaf appends at leafCount!
                if (leafCount > 0u)
                    srcData.Slice((int)leafNodesOffset, (int)leafCount * Tree64LeafNodeV2.ByteSize)
                        .CopyTo(encoded.AsSpan(newLeafOff, (int)leafCount * Tree64LeafNodeV2.ByteSize));

                // Fix up shift>=4 internal nodes' FirstChildIndex (+1 for >= intInsertIdx) via root walk on srcData.
                uint childThresh = (uint)intInsertIdx;
                int wHead = 0, wTail = 1;
                walkIdx[0] = 0u;
                walkShift[0] = (byte)rootShift;
                while (wHead < wTail)
                {
                    uint ni = walkIdx[wHead];
                    int sh = walkShift[wHead++];
                    if (sh <= 2) continue;
                    var srcN = Tree64Codec.ReadInternalNodeV2Unchecked(srcData, ni);
                    if (ni != parentIdx && srcN.ChildMask != 0UL && srcN.FirstChildIndex >= childThresh)
                    {
                        int dstI = (int)(ni >= childThresh ? ni + 1u : ni);
                        ref Tree64InternalNodeV2 d = ref dstInts[dstI];
                        d = new Tree64InternalNodeV2(d.ChildMask, d.LeafMask, d.FirstChildIndex + 1u, d.FirstValueIndex, d.Flags);
                    }
                    int cc = Tree64BitOps.PopCount(srcN.ChildMask);
                    byte nsh = (byte)(sh - 2);
                    for (int c = 0; c < cc; c++)
                    {
                        walkIdx[wTail] = srcN.FirstChildIndex + (uint)c;
                        walkShift[wTail++] = nsh;
                    }
                }

                if (bgNonZero)
                {
                    int oldIntEnd = (int)internalCount + 1;
                    for (int i = 0; i < oldIntEnd; i++)
                    {
                        if (i == intInsertIdx || i == parentIdxNew) continue;
                        ref Tree64InternalNodeV2 cur = ref dstInts[i];
                        if (cur.LeafMask != 0UL && cur.FirstValueIndex >= oldParentValEnd)
                            cur = new Tree64InternalNodeV2(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex, cur.FirstValueIndex - 1u, cur.Flags);
                    }
                    for (int i = 0; i < (int)leafCount; i++)
                    {
                        ref Tree64LeafNodeV2 cur = ref dstLeaves[i];
                        if (cur.FirstValueIndex >= oldParentValEnd)
                            cur = new Tree64LeafNodeV2(cur.LeafMask, cur.FirstValueIndex - 1u, cur.ValuePopCount);
                    }
                }

                ulong newParentLeafMask = bgNonZero ? (parentNode.LeafMask & ~curBit) : parentNode.LeafMask;
                dstInts[parentIdxNew] = new Tree64InternalNodeV2(
                    parentNode.ChildMask | curBit,
                    newParentLeafMask,
                    oldParentChildCnt == 0 ? (uint)intInsertIdx : parentNode.FirstChildIndex,
                    newParentLeafMask != 0UL ? parentNode.FirstValueIndex : 0u,
                    parentNode.Flags);

                // Emit new intermediate internals (first at intInsertIdx, rest at internalCount + 1 ..) + new leaf at leafCount!
                int curWriteIntIdx = intInsertIdx;
                int appendIntCursor = (int)internalCount + 1;
                for (int cs = splitShift - 2; cs >= 2; cs -= 2)
                {
                    int nextSlot = (((targetX >> cs) & 3) << 4) | (((targetY >> cs) & 3) << 2) | ((targetZ >> cs) & 3);
                    ulong nextBit = 1UL << nextSlot;
                    ulong interLeafMask = bgNonZero ? (Tree64Codec.FullActiveMask & ~nextBit) : 0UL;
                    uint interFv = 0u;
                    if (bgNonZero)
                    {
                        interFv = (uint)valCursor;
                        dstVals.Slice(valCursor, 63).Fill(bg);
                        valCursor += 63;
                    }
                    uint nextChild = cs == 2 ? leafCount : (uint)appendIntCursor++;
                    dstInts[curWriteIntIdx] = new Tree64InternalNodeV2(nextBit, interLeafMask, nextChild, interFv);
                    curWriteIntIdx = (int)nextChild;
                }

                uint leafFv = (uint)valCursor;
                newLeafVals.CopyTo(dstVals.Slice(valCursor, newLeafVals.Length));
                dstLeaves[(int)leafCount] = new Tree64LeafNodeV2(newLeafMask, leafFv, (uint)newLeafVals.Length);
            }
        }
        finally
        {
            if (rentedWalkIdx is not null) ArrayPool<uint>.Shared.Return(rentedWalkIdx);
            if (rentedWalkShift is not null) ArrayPool<byte>.Shared.Return(rentedWalkShift);
        }

        return encoded;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static byte[]? WithVoxelOwnedV2(
        ReadOnlySpan<byte> srcData, int levels, Tree64StorageKind kind,
        uint internalCount, uint leafCount, uint leafNodesOffset, uint valueCount, uint valuesOffset,
        int x, int y, int z, T value, out bool unchanged)
    {
        if ((uint)(x | y | z) >= (uint)(1 << levels))
            Tree64ThrowHelper.ThrowCoordsOutOfRange();

        unchanged = false;

        // Direct single-copy V2 fast paths (no-op, in-place value overwrite, Mixed->Mixed leaf splice, and coarse split)!
        if (kind == Tree64StorageKind.Tree && BitConverter.IsLittleEndian)
        {
            ref byte dataRef = ref MemoryMarshal.GetReference(srcData);
            int s = Tree64Codec.RootShift(levels);
            ulong leafMask = 0UL;
            uint firstVal = 0u;
            uint leafIdx = 0u;
            uint parentIdx = 0u;
            int parentSlot = 0;
            T coarseCur = default;
            int localSlot = ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
            bool atLeaf = false;

            if (s == 0)
            {
                ReadLeafNodeV2Raw(ref dataRef, leafNodesOffset, 0u, out leafMask, out firstVal);
                atLeaf = true;
            }
            else
            {
                uint curIdx = 0u;
                while (true)
                {
                    ReadInternalNodeV2Raw(ref dataRef, curIdx, out ulong cm, out ulong lm, out uint fc, out uint fv);
                    int b = (((x >> s) & 3) << 4) | (((y >> s) & 3) << 2) | ((z >> s) & 3);
                    ulong bit = 1UL << b;
                    if ((cm & bit) != 0UL)
                    {
                        uint childIdx = fc + (uint)Tree64BitOps.PopCountPrefix(cm, b);
                        if (s == 2)
                        {
                            leafIdx = childIdx;
                            ReadLeafNodeV2Raw(ref dataRef, leafNodesOffset, childIdx, out leafMask, out firstVal);
                            atLeaf = true;
                            break;
                        }
                        curIdx = childIdx;
                        s -= 2;
                        continue;
                    }
                    parentIdx = curIdx;
                    parentSlot = b;
                    coarseCur = (lm & bit) != 0UL ? ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(lm, b)) : default;
                    if (AreEqual(in coarseCur, in value)) { unchanged = true; return null; }
                    break;
                }
            }

            if (atLeaf)
            {
                ulong bit = 1UL << localSlot;
                bool hasLeaf = (leafMask & bit) != 0UL;
                uint rank = hasLeaf ? (uint)Tree64BitOps.PopCountPrefix(leafMask, localSlot) : 0u;
                T curVal = hasLeaf ? ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + rank) : default;
                if (AreEqual(in curVal, in value)) { unchanged = true; return null; }

                ulong activeMask = levels == 1 ? Tree64Codec.OddRootActiveMask : Tree64Codec.FullActiveMask;

                if (hasLeaf && !IsZero(in value))
                {
                    bool mayCollapse = leafMask == activeMask;
                    if (mayCollapse)
                    {
                        int cnt = Tree64BitOps.PopCount(leafMask);
                        bool allMatch = true;
                        for (uint i = 0; i < (uint)cnt; i++)
                        {
                            if (i == rank) continue;
                            T other = ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + i);
                            if (!AreEqual(in other, in value)) { allMatch = false; break; }
                        }
                        if (!allMatch) mayCollapse = false;
                    }
                    if (!mayCollapse)
                    {
                        byte[] copy = AllocatePacketBytes(srcData.Length);
                        srcData.CopyTo(copy);
                        WriteValueUnchecked(copy, (int)valuesOffset, (int)(firstVal + rank), value);
                        return copy;
                    }
                }
                else
                {
                    // Mixed -> Mixed value insert (0 -> nz) or remove (nz -> 0): direct single-copy V2 splice!
                    ulong newLeafMask = !IsZero(in value) ? (leafMask | bit) : (leafMask & ~bit);
                    if (newLeafMask != 0UL)
                    {
                        Span<T> newLeafVals = stackalloc T[64];
                        int outCnt = 0;
                        T firstNz = default;
                        bool allSame = true;
                        uint srcCursor = 0;
                        ulong scan = leafMask | bit;
                        while (scan != 0UL)
                        {
                            int b = Tree64BitOps.TrailingZeroCount(scan);
                            scan &= scan - 1UL;
                            T v;
                            if (b == localSlot)
                            {
                                if (hasLeaf) srcCursor++;
                                if (IsZero(in value)) continue;
                                v = value;
                            }
                            else
                            {
                                v = ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + srcCursor++);
                            }
                            if (outCnt == 0) firstNz = v;
                            else if (allSame && !AreEqual(in v, in firstNz)) allSame = false;
                            newLeafVals[outCnt++] = v;
                        }

                        if (!(newLeafMask == activeMask && allSame))
                        {
                            return ApplyLeafMixedDirectV2(
                                srcData, levels, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset,
                                leafIdx, leafMask, firstVal, newLeafMask, newLeafVals.Slice(0, outCnt));
                        }
                    }
                }
            }
            else
            {
                // Coarse split directly on Format v2 (1 allocation, 0 transcode)!
                Span<T> leafVals = stackalloc T[64];
                int newCnt;
                ulong newLeafMask;
                ulong localBit = 1UL << localSlot;

                if (IsZero(in coarseCur))
                {
                    newLeafMask = localBit;
                    leafVals[0] = value;
                    newCnt = 1;
                }
                else if (IsZero(in value))
                {
                    newLeafMask = Tree64Codec.FullActiveMask & ~localBit;
                    leafVals.Slice(0, 63).Fill(coarseCur);
                    newCnt = 63;
                }
                else
                {
                    newLeafMask = Tree64Codec.FullActiveMask;
                    leafVals.Fill(coarseCur);
                    leafVals[localSlot] = value;
                    newCnt = 64;
                }

                return ApplyCoarseSplitDirectV2(
                    srcData, levels, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset,
                    parentIdx, parentSlot, s, coarseCur, x, y, z, newLeafMask, leafVals.Slice(0, newCnt));
            }
        }

        // Rare collapse / non-Tree / big-endian fallback: transcode to v1 -> surgical patch -> emit Format v2!
        using var v1Scope = Tree64Codec.ScopeFormatVersion(Tree64FormatVersion.V1);
        byte[] v1Src = TranscodeV2ToV1Owned(srcData, levels, kind, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset);
        Tree64Codec.TryReadHeader(v1Src, VoxelType<T>.SizeCode, out _, out var v1Kind, out uint v1Nc, out uint v1Vc, out uint v1Vo);
        byte[]? v1Updated = WithVoxelOwnedV1(v1Src, levels, v1Kind, v1Nc, v1Vc, v1Vo, x, y, z, value, out unchanged);
        if (unchanged) return null;
        return TranscodeV1ToV2Owned(v1Updated!);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static byte[]? WithBrick4x4x4OwnedV2(
        ReadOnlySpan<byte> srcData, int levels, Tree64StorageKind kind,
        uint internalCount, uint leafCount, uint leafNodesOffset, uint valueCount, uint valuesOffset,
        int brickX, int brickY, int brickZ, ReadOnlySpan<T> brick64, out bool unchanged)
    {
        if (levels < 2)
            throw new InvalidOperationException("WithBrick4x4x4 requires a Tree64 with Levels >= 2 (SideLength >= 4).");
        int brickSide = 1 << (levels - 2);
        if ((uint)(brickX | brickY | brickZ) >= (uint)brickSide)
            throw new ArgumentOutOfRangeException(nameof(brickX), "Brick coordinates are outside the volume.");
        if (brick64.Length < 64)
            throw new ArgumentException("Brick span must contain at least 64 elements.", nameof(brick64));

        unchanged = false;

        // Direct single-copy V2 fast paths for Mixed brick edits (unchanged, existing leaf splice, and coarse split)!
        if (kind == Tree64StorageKind.Tree && BitConverter.IsLittleEndian)
        {
            Span<T> compacted = stackalloc T[64];
            BrickAnalysisKind bKind = AnalyzeBrick4x4x4(
                ref MemoryMarshal.GetReference(brick64),
                out ulong bLeafMask,
                out T bUniform,
                ref MemoryMarshal.GetReference(compacted),
                out int bCount);

            int baseX = brickX << 2;
            int baseY = brickY << 2;
            int baseZ = brickZ << 2;

            ref byte dataRef = ref MemoryMarshal.GetReference(srcData);
            int s = Tree64Codec.RootShift(levels);
            uint curIdx = 0u;
            bool atLeaf = s == 0;
            uint leafIdx = 0u;
            uint parentIdx = 0u;
            int parentSlot = 0;
            T coarseCur = default;

            while (!atLeaf)
            {
                ReadInternalNodeV2Raw(ref dataRef, curIdx, out ulong cm, out ulong lm, out uint fc, out uint fv);
                int b = (((baseX >> s) & 3) << 4) | (((baseY >> s) & 3) << 2) | ((baseZ >> s) & 3);
                ulong bit = 1UL << b;
                if ((cm & bit) != 0UL)
                {
                    uint childIdx = fc + (uint)Tree64BitOps.PopCountPrefix(cm, b);
                    if (s == 2) { leafIdx = childIdx; atLeaf = true; break; }
                    curIdx = childIdx;
                    s -= 2;
                    continue;
                }
                parentIdx = curIdx;
                parentSlot = b;
                coarseCur = (lm & bit) != 0UL ? ReadValueUnchecked(ref dataRef, valuesOffset, fv + (uint)Tree64BitOps.PopCountPrefix(lm, b)) : default;
                break;
            }

            if (atLeaf)
            {
                if (bKind == BrickAnalysisKind.Mixed)
                {
                    ReadLeafNodeV2Raw(ref dataRef, leafNodesOffset, leafIdx, out ulong oldMask, out uint oldFv);
                    if (oldMask == bLeafMask)
                    {
                        bool sameVals = true;
                        for (int i = 0; i < bCount; i++)
                        {
                            T existing = ReadValueUnchecked(ref dataRef, valuesOffset, oldFv + (uint)i);
                            if (!AreEqual(in existing, in compacted[i])) { sameVals = false; break; }
                        }
                        if (sameVals) { unchanged = true; return null; }
                    }
                    return ApplyLeafMixedDirectV2(
                        srcData, levels, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset,
                        leafIdx, oldMask, oldFv, bLeafMask, compacted.Slice(0, bCount));
                }
            }
            else
            {
                if ((bKind == BrickAnalysisKind.Empty && IsZero(in coarseCur)) ||
                    (bKind == BrickAnalysisKind.Uniform && AreEqual(in bUniform, in coarseCur)))
                {
                    unchanged = true;
                    return null;
                }
                if (bKind == BrickAnalysisKind.Mixed)
                {
                    return ApplyCoarseSplitDirectV2(
                        srcData, levels, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset,
                        parentIdx, parentSlot, s, coarseCur, baseX, baseY, baseZ, bLeafMask, compacted.Slice(0, bCount));
                }
            }
        }

        using var v1Scope = Tree64Codec.ScopeFormatVersion(Tree64FormatVersion.V1);
        byte[] v1Src = TranscodeV2ToV1Owned(srcData, levels, kind, internalCount, leafCount, leafNodesOffset, valueCount, valuesOffset);
        Tree64Codec.TryReadHeader(v1Src, VoxelType<T>.SizeCode, out _, out var v1Kind, out uint v1Nc, out uint v1Vc, out uint v1Vo);
        byte[]? v1Updated = WithBrick4x4x4OwnedV1(v1Src, levels, v1Kind, v1Nc, v1Vc, v1Vo, brickX, brickY, brickZ, brick64, out unchanged);
        if (unchanged) return null;
        return TranscodeV1ToV2Owned(v1Updated!);
    }
}
