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

internal static partial class Tree64Codec<T> where T : unmanaged
{
    // -------------------------------------------------------------------------
    // Phase 6A: O(depth) Surgical Voxel & 4x4x4 Brick Patching + Brick Analyzer
    // -------------------------------------------------------------------------

    internal enum BrickAnalysisKind : byte
    {
        Empty = 0,
        Uniform = 1,
        Mixed = 2
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static BrickAnalysisKind AnalyzeBrick4x4x4(
        ref T brickRef,
        out ulong leafMask,
        out T uniformValue,
        ref T compactedOut,
        out int compactedCount)
    {
#if NET10_0_OR_GREATER
        if (Avx2.IsSupported)
        {
            if (ValueSize == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref brickRef);
                Vector256<uint> v0 = Vector256.LoadUnsafe(ref uRef, 0);
                Vector256<uint> v1 = Vector256.LoadUnsafe(ref uRef, 8);
                Vector256<uint> v2 = Vector256.LoadUnsafe(ref uRef, 16);
                Vector256<uint> v3 = Vector256.LoadUnsafe(ref uRef, 24);
                Vector256<uint> v4 = Vector256.LoadUnsafe(ref uRef, 32);
                Vector256<uint> v5 = Vector256.LoadUnsafe(ref uRef, 40);
                Vector256<uint> v6 = Vector256.LoadUnsafe(ref uRef, 48);
                Vector256<uint> v7 = Vector256.LoadUnsafe(ref uRef, 56);

                Vector256<uint> z = Vector256<uint>.Zero;
                if (((v0 | v1) | (v2 | v3) | (v4 | v5) | (v6 | v7)) == z)
                {
                    leafMask = 0UL;
                    uniformValue = default;
                    compactedCount = 0;
                    return BrickAnalysisKind.Empty;
                }

                Vector256<uint> first = Vector256.Create(uRef);
                if ((((v0 ^ first) | (v1 ^ first)) | ((v2 ^ first) | (v3 ^ first)) |
                     ((v4 ^ first) | (v5 ^ first)) | ((v6 ^ first) | (v7 ^ first))) == z)
                {
                    leafMask = ulong.MaxValue;
                    uniformValue = brickRef;
                    compactedCount = 0;
                    return BrickAnalysisKind.Uniform;
                }

                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 8) |
                    ((ulong)Vector256.Equals(v2, z).ExtractMostSignificantBits() << 16) |
                    ((ulong)Vector256.Equals(v3, z).ExtractMostSignificantBits() << 24) |
                    ((ulong)Vector256.Equals(v4, z).ExtractMostSignificantBits() << 32) |
                    ((ulong)Vector256.Equals(v5, z).ExtractMostSignificantBits() << 40) |
                    ((ulong)Vector256.Equals(v6, z).ExtractMostSignificantBits() << 48) |
                    ((ulong)Vector256.Equals(v7, z).ExtractMostSignificantBits() << 56);
                leafMask = ~zm;
                uniformValue = default;

                if (leafMask == ulong.MaxValue)
                {
                    ref uint dFull = ref Unsafe.As<T, uint>(ref compactedOut);
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 8);
                    v2.StoreUnsafe(ref dFull, 16); v3.StoreUnsafe(ref dFull, 24);
                    v4.StoreUnsafe(ref dFull, 32); v5.StoreUnsafe(ref dFull, 40);
                    v6.StoreUnsafe(ref dFull, 48); v7.StoreUnsafe(ref dFull, 56);
                    compactedCount = 64;
                    return BrickAnalysisKind.Mixed;
                }

                // compactedOut must have 72-element slack when caller invokes SIMD compaction; use stack buffer then copy exact count safely.
                Span<uint> tmp = stackalloc uint[72];
                ref uint dRef = ref MemoryMarshal.GetReference(tmp);
                ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
                nuint o = 0;
                o = CompactVec8UInt32(v0, (uint)(leafMask & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v1, (uint)((leafMask >> 8) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v2, (uint)((leafMask >> 16) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v3, (uint)((leafMask >> 24) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v4, (uint)((leafMask >> 32) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v5, (uint)((leafMask >> 40) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v6, (uint)((leafMask >> 48) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v7, (uint)(leafMask >> 56), ref permRef, ref dRef, o);
                compactedCount = (int)o;
                Unsafe.CopyBlockUnaligned(
                    ref Unsafe.As<T, byte>(ref compactedOut),
                    ref Unsafe.As<uint, byte>(ref dRef),
                    (uint)(compactedCount * 4));
                return BrickAnalysisKind.Mixed;
            }

            if (ValueSize == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref brickRef);
                Vector256<byte> v0 = Vector256.LoadUnsafe(ref bRef, 0);
                Vector256<byte> v1 = Vector256.LoadUnsafe(ref bRef, 32);
                Vector256<byte> z = Vector256<byte>.Zero;
                if ((v0 | v1) == z)
                {
                    leafMask = 0UL;
                    uniformValue = default;
                    compactedCount = 0;
                    return BrickAnalysisKind.Empty;
                }
                Vector256<byte> first = Vector256.Create(bRef);
                if (((v0 ^ first) | (v1 ^ first)) == z)
                {
                    leafMask = ulong.MaxValue;
                    uniformValue = brickRef;
                    compactedCount = 0;
                    return BrickAnalysisKind.Uniform;
                }
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 32);
                leafMask = ~zm;
                uniformValue = default;
                if (leafMask == ulong.MaxValue)
                {
                    ref byte dFull = ref Unsafe.As<T, byte>(ref compactedOut);
                    v0.StoreUnsafe(ref dFull, 0);
                    v1.StoreUnsafe(ref dFull, 32);
                    compactedCount = 64;
                    return BrickAnalysisKind.Mixed;
                }
                Span<byte> tmp = stackalloc byte[72];
                ref byte dRef = ref MemoryMarshal.GetReference(tmp);
                Compact64BytesAvx2(ref bRef, leafMask, ref dRef);
                compactedCount = BitOperations.PopCount(leafMask);
                Unsafe.CopyBlockUnaligned(ref Unsafe.As<T, byte>(ref compactedOut), ref dRef, (uint)compactedCount);
                return BrickAnalysisKind.Mixed;
            }

            if (ValueSize == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref brickRef);
                Vector256<ushort> v0 = Vector256.LoadUnsafe(ref sRef, 0);
                Vector256<ushort> v1 = Vector256.LoadUnsafe(ref sRef, 16);
                Vector256<ushort> v2 = Vector256.LoadUnsafe(ref sRef, 32);
                Vector256<ushort> v3 = Vector256.LoadUnsafe(ref sRef, 48);
                Vector256<ushort> z = Vector256<ushort>.Zero;
                if (((v0 | v1) | (v2 | v3)) == z)
                {
                    leafMask = 0UL;
                    uniformValue = default;
                    compactedCount = 0;
                    return BrickAnalysisKind.Empty;
                }
                Vector256<ushort> first = Vector256.Create(sRef);
                if ((((v0 ^ first) | (v1 ^ first)) | ((v2 ^ first) | (v3 ^ first))) == z)
                {
                    leafMask = ulong.MaxValue;
                    uniformValue = brickRef;
                    compactedCount = 0;
                    return BrickAnalysisKind.Uniform;
                }
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 16) |
                    ((ulong)Vector256.Equals(v2, z).ExtractMostSignificantBits() << 32) |
                    ((ulong)Vector256.Equals(v3, z).ExtractMostSignificantBits() << 48);
                leafMask = ~zm;
                uniformValue = default;
                if (leafMask == ulong.MaxValue)
                {
                    ref ushort dFull = ref Unsafe.As<T, ushort>(ref compactedOut);
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 16);
                    v2.StoreUnsafe(ref dFull, 32); v3.StoreUnsafe(ref dFull, 48);
                    compactedCount = 64;
                    return BrickAnalysisKind.Mixed;
                }
                Span<ushort> tmp = stackalloc ushort[72];
                ref ushort dRef = ref MemoryMarshal.GetReference(tmp);
                Compact64UInt16Avx2(ref sRef, leafMask, ref dRef);
                compactedCount = BitOperations.PopCount(leafMask);
                Unsafe.CopyBlockUnaligned(
                    ref Unsafe.As<T, byte>(ref compactedOut),
                    ref Unsafe.As<ushort, byte>(ref dRef),
                    (uint)(compactedCount * 2));
                return BrickAnalysisKind.Mixed;
            }
        }
#endif
        T firstVal = brickRef;
        bool allSame = true;
        ulong mask = 0UL;
        nuint outIdx = 0;
        for (nuint i = 0; i < 64; i++)
        {
            T v = Unsafe.Add(ref brickRef, i);
            if (!AreEqual(in v, in firstVal)) allSame = false;
            if (!IsZero(in v))
            {
                mask |= 1UL << (int)i;
                Unsafe.Add(ref compactedOut, outIdx++) = v;
            }
        }
        if (mask == 0UL)
        {
            leafMask = 0UL;
            uniformValue = default;
            compactedCount = 0;
            return BrickAnalysisKind.Empty;
        }
        if (mask == ulong.MaxValue && allSame)
        {
            leafMask = ulong.MaxValue;
            uniformValue = firstVal;
            compactedCount = 0;
            return BrickAnalysisKind.Uniform;
        }
        leafMask = mask;
        uniformValue = default;
        compactedCount = (int)outIdx;
        return BrickAnalysisKind.Mixed;
    }

    private static byte[] AllocatePacketBytes(int length)
    {
#if NET10_0_OR_GREATER
        return GC.AllocateUninitializedArray<byte>(length);
#else
        return new byte[length];
#endif
    }

    // -------------------------------------------------------------------------
    // Public-facing surgical WithVoxel & WithBrick4x4x4 (Format v1)
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static byte[]? WithVoxelOwnedV1(
        ReadOnlySpan<byte> srcData,
        int levels,
        Tree64StorageKind kind,
        uint nodeCount,
        uint valueCount,
        uint valuesOffset,
        int x,
        int y,
        int z,
        T value,
        out bool unchanged)
    {
        if ((uint)(x | y | z) >= (uint)(1 << levels))
            Tree64ThrowHelper.ThrowCoordsOutOfRange();

        unchanged = false;

        if (levels == 0)
        {
            T cur0 = kind == Tree64StorageKind.Uniform ? ReadValueUnchecked(srcData, valuesOffset, 0) : default;
            if (AreEqual(in cur0, in value)) { unchanged = true; return null; }
            return BuildUniformOwned(value, 0);
        }

        if (kind == Tree64StorageKind.Empty || kind == Tree64StorageKind.Uniform)
        {
            T bg = kind == Tree64StorageKind.Uniform ? ReadValueUnchecked(srcData, valuesOffset, 0) : default;
            if (AreEqual(in bg, in value)) { unchanged = true; return null; }
            return BuildSingleVoxelSpineFromUniform(levels, bg, x, y, z, value);
        }

        if (kind == Tree64StorageKind.Dense)
        {
            int side = 1 << levels;
            uint idx = (uint)((x * side + y) * side + z);
            T cur = ReadValueUnchecked(srcData, valuesOffset, idx);
            if (AreEqual(in cur, in value)) { unchanged = true; return null; }
            byte[] copy = AllocatePacketBytes(srcData.Length);
            srcData.CopyTo(copy);
            WriteValueUnchecked(copy, (int)valuesOffset, (int)idx, value);
            return copy;
        }

        // StorageKind.Tree: walk root-to-leaf path first to check no-op and O(1) in-place overwrite fast path.
        Span<int> pathNodes = stackalloc int[6];
        Span<int> pathSlots = stackalloc int[6];
        int depth = 0;

        uint curNode = 0u;
        int s = Tree64Codec.RootShift(levels);
        ref byte dataRef = ref MemoryMarshal.GetReference(srcData);

        while (true)
        {
            int slot = (((x >> s) & 3) << 4) | (((y >> s) & 3) << 2) | ((z >> s) & 3);
            ulong bit = 1UL << slot;
            pathNodes[depth] = (int)curNode;
            pathSlots[depth] = slot;
            depth++;

            ReadNodeRaw(srcData, ref dataRef, curNode, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal);

            if ((childMask & bit) != 0UL)
            {
                curNode = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, slot);
                s -= 2;
                continue;
            }

            // Reached terminating slot at shift s.
            bool hasLeaf = (leafMask & bit) != 0UL;
            uint valRank = hasLeaf ? (uint)Tree64BitOps.PopCountPrefix(leafMask, slot) : 0u;
            T curVal = hasLeaf ? ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + valRank) : default;

            if (AreEqual(in curVal, in value))
            {
                unchanged = true;
                return null;
            }

            // Fast Path A: s == 0, existing non-zero voxel replaced by another non-zero voxel without collapsing!
            if (s == 0 && hasLeaf && !IsZero(in value))
            {
                ulong activeMask = levels == 1 ? Tree64Codec.OddRootActiveMask : Tree64Codec.FullActiveMask;
                bool mayCollapse = leafMask == activeMask;
                if (mayCollapse)
                {
                    int cnt = Tree64BitOps.PopCount(leafMask);
                    bool allMatchNew = true;
                    for (uint i = 0; i < (uint)cnt; i++)
                    {
                        if (i == valRank) continue;
                        T other = ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + i);
                        if (!AreEqual(in other, in value))
                        {
                            allMatchNew = false;
                            break;
                        }
                    }
                    if (!allMatchNew) mayCollapse = false;
                }

                if (!mayCollapse)
                {
                    byte[] copy = AllocatePacketBytes(srcData.Length);
                    srcData.CopyTo(copy);
                    WriteValueUnchecked(copy, (int)valuesOffset, (int)(firstVal + valRank), value);
                    return copy;
                }
            }

            // General Path B: surgical patch on rented flat node/value arrays.
            if (s == 0)
            {
                ulong activeMask = levels == 1 ? Tree64Codec.OddRootActiveMask : Tree64Codec.FullActiveMask;
                Span<T> newLeafVals = stackalloc T[64];
                ulong newLeafMask = leafMask;
                int oldCnt = Tree64BitOps.PopCount(leafMask);

                int outCnt = 0;
                T firstNonZero = default;
                bool allSame = true;

                if (!IsZero(in value))
                    newLeafMask |= bit;
                else
                    newLeafMask &= ~bit;

                // Build compacted leaf values directly from existing leaf values + edited slot.
                uint srcCursor = 0;
                ulong scan = leafMask | bit;
                while (scan != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(scan);
                    ulong bBit = 1UL << b;
                    scan &= scan - 1UL;
                    T v;
                    if (b == slot)
                    {
                        if (hasLeaf) srcCursor++;
                        if (IsZero(in value)) continue;
                        v = value;
                    }
                    else
                    {
                        v = ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + srcCursor++);
                    }
                    if (outCnt == 0) firstNonZero = v;
                    else if (allSame && !AreEqual(in v, in firstNonZero)) allSame = false;
                    newLeafVals[outCnt++] = v;
                }
                _ = oldCnt;

                BrickAnalysisKind outcomeKind = outCnt == 0
                    ? BrickAnalysisKind.Empty
                    : (newLeafMask == activeMask && allSame ? BrickAnalysisKind.Uniform : BrickAnalysisKind.Mixed);

                return ApplyLeafOutcomeToTreeV1(
                    srcData, levels, (int)nodeCount, (int)valueCount, valuesOffset,
                    pathNodes, pathSlots, depth,
                    outcomeKind, newLeafMask, firstNonZero, newLeafVals.Slice(0, outCnt));
            }
            else
            {
                // Split coarse Empty/Uniform slot at shift s > 0 down to shift 0!
                Span<T> leafVals = stackalloc T[64];
                int leafCount = 0;
                ulong newLeafMask;
                int localSlot = ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
                ulong localBit = 1UL << localSlot;

                if (IsZero(in curVal))
                {
                    // Coarse Empty -> single non-zero voxel at localSlot!
                    newLeafMask = localBit;
                    leafVals[0] = value;
                    leafCount = 1;
                }
                else
                {
                    // Coarse Uniform(curVal) -> 63 copies of curVal + value (if non-zero) at localSlot!
                    if (IsZero(in value))
                    {
                        newLeafMask = Tree64Codec.FullActiveMask & ~localBit;
                        leafVals.Slice(0, 63).Fill(curVal);
                        leafCount = 63;
                    }
                    else
                    {
                        newLeafMask = Tree64Codec.FullActiveMask;
                        leafVals.Fill(curVal);
                        leafVals[localSlot] = value;
                        leafCount = 64;
                    }
                }

                return ApplyCoarseSplitToTreeV1(
                    srcData, levels, (int)nodeCount, (int)valueCount, valuesOffset,
                    pathNodes, pathSlots, depth, s, curVal, x, y, z,
                    BrickAnalysisKind.Mixed, newLeafMask, default, leafVals.Slice(0, leafCount));
            }
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static byte[]? WithBrick4x4x4OwnedV1(
        ReadOnlySpan<byte> srcData,
        int levels,
        Tree64StorageKind kind,
        uint nodeCount,
        uint valueCount,
        uint valuesOffset,
        int brickX,
        int brickY,
        int brickZ,
        ReadOnlySpan<T> brick64,
        out bool unchanged)
    {
        if (levels < 2)
            throw new InvalidOperationException("WithBrick4x4x4 requires a Tree64 with Levels >= 2 (SideLength >= 4).");
        int brickSide = 1 << (levels - 2);
        if ((uint)(brickX | brickY | brickZ) >= (uint)brickSide)
            throw new ArgumentOutOfRangeException(nameof(brickX), "Brick coordinates are outside the volume.");
        if (brick64.Length < 64)
            throw new ArgumentException("Brick span must contain at least 64 elements.", nameof(brick64));

        unchanged = false;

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

        if (kind == Tree64StorageKind.Empty || kind == Tree64StorageKind.Uniform)
        {
            T bg = kind == Tree64StorageKind.Uniform ? ReadValueUnchecked(srcData, valuesOffset, 0) : default;
            if ((bKind == BrickAnalysisKind.Empty && IsZero(in bg)) ||
                (bKind == BrickAnalysisKind.Uniform && AreEqual(in bUniform, in bg)))
            {
                unchanged = true;
                return null;
            }
            return BuildSingleBrickSpineFromUniform(levels, bg, baseX, baseY, baseZ,
                bKind, bLeafMask, bUniform, compacted.Slice(0, bCount));
        }

        if (kind == Tree64StorageKind.Dense)
        {
            int side = 1 << levels;
            byte[] copy = AllocatePacketBytes(srcData.Length);
            srcData.CopyTo(copy);
            for (int lx = 0; lx < 4; lx++)
            for (int ly = 0; ly < 4; ly++)
            for (int lz = 0; lz < 4; lz++)
            {
                int slot = (lx << 4) | (ly << 2) | lz;
                int idx = ((baseX + lx) * side + (baseY + ly)) * side + (baseZ + lz);
                WriteValueUnchecked(copy, (int)valuesOffset, idx, brick64[slot]);
            }
            return copy;
        }

        // StorageKind.Tree: walk down to shift 0 (or coarse leaf at shift >= 2).
        Span<int> pathNodes = stackalloc int[6];
        Span<int> pathSlots = stackalloc int[6];
        int depth = 0;

        uint curNode = 0u;
        int s = Tree64Codec.RootShift(levels);
        ref byte dataRef = ref MemoryMarshal.GetReference(srcData);

        while (true)
        {
            if (s == 0)
            {
                // Reached existing 4x4x4 leaf node directly!
                pathNodes[depth] = (int)curNode;
                pathSlots[depth] = 0;
                depth++;

                // Fast check if identical to existing leaf node (Mixed with same LeafMask & values)
                if (bKind == BrickAnalysisKind.Mixed)
                {
                    ReadNodeRaw(srcData, ref dataRef, curNode, out _, out ulong oldMask, out _, out uint oldFirstVal);
                    if (oldMask == bLeafMask)
                    {
                        bool sameVals = true;
                        for (int i = 0; i < bCount; i++)
                        {
                            T existing = ReadValueUnchecked(ref dataRef, valuesOffset, oldFirstVal + (uint)i);
                            if (!AreEqual(in existing, in compacted[i])) { sameVals = false; break; }
                        }
                        if (sameVals) { unchanged = true; return null; }

                        // Same mask, same value count -> 1 memcpy + 1 contiguous overwrite!
                        byte[] copy = AllocatePacketBytes(srcData.Length);
                        srcData.CopyTo(copy);
                        int byteOff = (int)valuesOffset + (int)oldFirstVal * ValueSize;
                        if (BitConverter.IsLittleEndian)
                        {
                            MemoryMarshal.AsBytes(compacted.Slice(0, bCount)).CopyTo(copy.AsSpan(byteOff, bCount * ValueSize));
                        }
                        else
                        {
                            for (int i = 0; i < bCount; i++)
                                WriteValueUnchecked(copy, (int)valuesOffset, (int)oldFirstVal + i, compacted[i]);
                        }
                        return copy;
                    }
                }

                return ApplyLeafOutcomeToTreeV1(
                    srcData, levels, (int)nodeCount, (int)valueCount, valuesOffset,
                    pathNodes, pathSlots, depth,
                    bKind, bLeafMask, bUniform, compacted.Slice(0, bCount));
            }

            int slot = (((baseX >> s) & 3) << 4) | (((baseY >> s) & 3) << 2) | ((baseZ >> s) & 3);
            ulong bit = 1UL << slot;
            pathNodes[depth] = (int)curNode;
            pathSlots[depth] = slot;
            depth++;

            ReadNodeRaw(srcData, ref dataRef, curNode, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal);

            if ((childMask & bit) != 0UL)
            {
                curNode = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, slot);
                s -= 2;
                continue;
            }

            // Coarse Empty/Uniform slot at shift s >= 2!
            bool hasLeaf = (leafMask & bit) != 0UL;
            T curVal = hasLeaf
                ? ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, slot))
                : default;

            if ((bKind == BrickAnalysisKind.Empty && IsZero(in curVal)) ||
                (bKind == BrickAnalysisKind.Uniform && AreEqual(in bUniform, in curVal)))
            {
                unchanged = true;
                return null;
            }

            if (s == 2 && bKind != BrickAnalysisKind.Mixed)
            {
                // Directly updating a 4x4x4 slot inside a shift==2 parent from Empty<->Uniform or UniformA->UniformB!
                return ApplyDirectSlotUniformEditToTreeV1(
                    srcData, levels, (int)nodeCount, (int)valueCount, valuesOffset,
                    pathNodes, pathSlots, depth, bKind, bUniform);
            }

            return ApplyCoarseSplitToTreeV1(
                srcData, levels, (int)nodeCount, (int)valueCount, valuesOffset,
                pathNodes, pathSlots, depth, s, curVal, baseX, baseY, baseZ,
                bKind, bLeafMask, bUniform, compacted.Slice(0, bCount));
        }
    }

    // -------------------------------------------------------------------------
    // Spine builders (from Empty / Uniform)
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static byte[] BuildSingleVoxelSpineFromUniform(int levels, T bg, int x, int y, int z, T value)
    {
        ulong leafActive = levels == 1 ? Tree64Codec.OddRootActiveMask : Tree64Codec.FullActiveMask;
        int localSlot = ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
        ulong localBit = 1UL << localSlot;

        var scratch = new TopDownScratch(8, 320);
        try
        {
            Span<T> leafVals = stackalloc T[64];
            ulong leafMask;
            int leafCnt;
            if (IsZero(in bg))
            {
                leafMask = localBit;
                leafVals[0] = value;
                leafCnt = 1;
            }
            else
            {
                if (IsZero(in value))
                {
                    leafMask = leafActive & ~localBit;
                    leafCnt = Tree64BitOps.PopCount(leafMask);
                    leafVals.Slice(0, leafCnt).Fill(bg);
                }
                else
                {
                    leafMask = leafActive;
                    leafCnt = Tree64BitOps.PopCount(leafMask);
                    leafVals.Slice(0, leafCnt).Fill(bg);
                    int rank = Tree64BitOps.PopCountPrefix(leafMask, localSlot);
                    leafVals[rank] = value;
                }
            }

            uint fv0 = scratch.AppendValues(leafVals.Slice(0, leafCnt));
            var outcome = SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fv0));
            return FinishSpineUp(ref scratch, levels, bg, x, y, z, outcome);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static byte[] BuildSingleBrickSpineFromUniform(
        int levels,
        T bg,
        int baseX,
        int baseY,
        int baseZ,
        BrickAnalysisKind bKind,
        ulong bLeafMask,
        T bUniform,
        ReadOnlySpan<T> compacted)
    {
        if (levels == 2)
        {
            if (bKind == BrickAnalysisKind.Empty) return BuildUniformOwned(default, 2);
            if (bKind == BrickAnalysisKind.Uniform) return BuildUniformOwned(bUniform, 2);
        }

        var scratch = new TopDownScratch(8, 320);
        try
        {
            SubtreeOutcome outcome;
            if (bKind == BrickAnalysisKind.Empty)
                outcome = SubtreeOutcome.Empty;
            else if (bKind == BrickAnalysisKind.Uniform)
                outcome = SubtreeOutcome.Uniform(bUniform);
            else
            {
                uint fv = scratch.AppendValues(compacted);
                outcome = SubtreeOutcome.FromNode(new Tree64Node(0UL, bLeafMask, 0u, fv));
            }
            return FinishSpineUp(ref scratch, levels, bg, baseX, baseY, baseZ, outcome);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static byte[] FinishSpineUp(
        ref TopDownScratch scratch,
        int levels,
        T bg,
        int x,
        int y,
        int z,
        SubtreeOutcome childOutcome)
    {
        int rootShift = Tree64Codec.RootShift(levels);
        Span<T> fillBuf = stackalloc T[64];
        Span<T> vals = stackalloc T[64];
        Span<Tree64Node> oneNode = stackalloc Tree64Node[1];
        bool bgNonZero = !IsZero(in bg);
        if (bgNonZero) fillBuf.Fill(bg);

        for (int s = 2; s <= rootShift; s += 2)
        {
            ulong am = s == rootShift ? Tree64Codec.RootActiveMask(levels) : Tree64Codec.FullActiveMask;
            int slot = (((x >> s) & 3) << 4) | (((y >> s) & 3) << 2) | ((z >> s) & 3);
            ulong bit = 1UL << slot;

            ulong subMask = 0UL;
            uint firstChild = 0u;
            ulong lMask = bgNonZero ? (am & ~bit) : 0UL;

            if (childOutcome.Kind == SubtreeKind.Node)
            {
                subMask = bit;
                oneNode[0] = childOutcome.Node;
                firstChild = scratch.AppendChildren(oneNode);
            }
            else if (childOutcome.Kind == SubtreeKind.Uniform)
            {
                lMask |= bit;
            }

            uint firstVal = 0u;
            if (lMask != 0UL)
            {
                int lCnt = Tree64BitOps.PopCount(lMask);
                if (childOutcome.Kind == SubtreeKind.Uniform)
                {
                    vals.Slice(0, lCnt).Fill(bg);
                    int rank = Tree64BitOps.PopCountPrefix(lMask, slot);
                    vals[rank] = childOutcome.UniformValue;
                    firstVal = scratch.AppendValues(vals.Slice(0, lCnt));
                }
                else
                {
                    firstVal = scratch.AppendValues(fillBuf.Slice(0, lCnt));
                }
            }

            childOutcome = SubtreeOutcome.FromNode(new Tree64Node(subMask, lMask, firstChild, firstVal));
        }

        return FinalizeOwned(ref scratch, levels, in childOutcome);
    }

    // -------------------------------------------------------------------------
    // Surgical flat-array patch helpers (nodes[] + values[] -> Format v1 packet)
    // -------------------------------------------------------------------------

    private struct PatchArena
    {
        public Tree64Node[] Nodes;
        public T[] Values;
        public int NodeCount;
        public int ValueCount;

        public PatchArena(ReadOnlySpan<byte> srcData, int nodeCount, int valueCount, uint valuesOffset, int extraNodes, int extraValues)
        {
            Nodes = ArrayPool<Tree64Node>.Shared.Rent(nodeCount + extraNodes);
            Values = ArrayPool<T>.Shared.Rent(Math.Max(64, valueCount + extraValues));
            NodeCount = nodeCount;
            ValueCount = valueCount;

            if (BitConverter.IsLittleEndian)
            {
                if (nodeCount > 0)
                    srcData.Slice(Tree64Codec.HeaderSize, nodeCount * Tree64Node.ByteSize)
                        .CopyTo(MemoryMarshal.AsBytes(Nodes.AsSpan(0, nodeCount)));
                if (valueCount > 0)
                    srcData.Slice((int)valuesOffset, valueCount * ValueSize)
                        .CopyTo(MemoryMarshal.AsBytes(Values.AsSpan(0, valueCount)));
            }
            else
            {
                for (int i = 0; i < nodeCount; i++)
                    Nodes[i] = Tree64Codec.ReadNodeUnchecked(srcData, (uint)i);
                for (int i = 0; i < valueCount; i++)
                    Values[i] = ReadValueUnchecked(srcData, valuesOffset, (uint)i);
            }
        }

        public void EnsureValueCapacity(int needed)
        {
            if (needed <= Values.Length) return;
            var next = ArrayPool<T>.Shared.Rent(Math.Max(needed, Values.Length * 2));
            Values.AsSpan(0, ValueCount).CopyTo(next);
            ArrayPool<T>.Shared.Return(Values);
            Values = next;
        }

        public void EnsureNodeCapacity(int needed)
        {
            if (needed <= Nodes.Length) return;
            var next = ArrayPool<Tree64Node>.Shared.Rent(Math.Max(needed, Nodes.Length * 2));
            Nodes.AsSpan(0, NodeCount).CopyTo(next);
            ArrayPool<Tree64Node>.Shared.Return(Nodes);
            Nodes = next;
        }

        public void ReplaceNodeLeafValues(int nodeIdx, ulong newLeafMask, ReadOnlySpan<T> newVals)
        {
            var n = Nodes[nodeIdx];
            int oldCnt = Tree64BitOps.PopCount(n.LeafMask);
            uint oldFirst = n.FirstValueIndex;
            int newCnt = newVals.Length;

            if (oldCnt == 0 && newCnt == 0)
            {
                Nodes[nodeIdx] = new Tree64Node(n.ChildMask, 0UL, n.FirstChildIndex, 0u);
                return;
            }

            if (oldCnt == newCnt)
            {
                newVals.CopyTo(Values.AsSpan((int)oldFirst, newCnt));
                Nodes[nodeIdx] = new Tree64Node(n.ChildMask, newLeafMask, n.FirstChildIndex, oldFirst);
                return;
            }

            if (oldCnt == 0)
            {
                EnsureValueCapacity(ValueCount + newCnt);
                uint fv = (uint)ValueCount;
                newVals.CopyTo(Values.AsSpan(ValueCount, newCnt));
                ValueCount += newCnt;
                Nodes[nodeIdx] = new Tree64Node(n.ChildMask, newLeafMask, n.FirstChildIndex, fv);
                return;
            }

            int delta = newCnt - oldCnt;
            EnsureValueCapacity(ValueCount + Math.Max(0, delta));
            int oldEnd = (int)oldFirst + oldCnt;
            int tailCount = ValueCount - oldEnd;
            if (tailCount > 0)
                Values.AsSpan(oldEnd, tailCount).CopyTo(Values.AsSpan((int)oldFirst + newCnt, tailCount));
            if (newCnt > 0)
                newVals.CopyTo(Values.AsSpan((int)oldFirst, newCnt));
            ValueCount += delta;

            Nodes[nodeIdx] = new Tree64Node(n.ChildMask, newLeafMask, n.FirstChildIndex, newCnt > 0 ? oldFirst : 0u);

            // Adjust FirstValueIndex on all other nodes whose value block started at or after oldEnd.
            uint threshold = (uint)oldEnd;
            for (int i = 0; i < NodeCount; i++)
            {
                if (i == nodeIdx) continue;
                var cur = Nodes[i];
                if (cur.LeafMask != 0UL && cur.FirstValueIndex >= threshold)
                    Nodes[i] = new Tree64Node(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex, (uint)(cur.FirstValueIndex + delta));
            }
        }

        public int InsertChild(int parentIdx, int slot, in Tree64Node childNode, Span<int> pathNodes, int pathLen)
        {
            EnsureNodeCapacity(NodeCount + 1);
            var p = Nodes[parentIdx];
            int oldChildCnt = Tree64BitOps.PopCount(p.ChildMask);
            int insertPos = Tree64BitOps.PopCountPrefix(p.ChildMask, slot);
            int insertIdx = oldChildCnt == 0 ? NodeCount : (int)p.FirstChildIndex + insertPos;

            int tailCount = NodeCount - insertIdx;
            if (tailCount > 0)
                Nodes.AsSpan(insertIdx, tailCount).CopyTo(Nodes.AsSpan(insertIdx + 1, tailCount));
            NodeCount++;

            if (insertIdx <= parentIdx)
                parentIdx++;
            for (int k = 0; k < pathLen; k++)
            {
                if (pathNodes[k] >= insertIdx)
                    pathNodes[k]++;
            }

            Nodes[insertIdx] = childNode;

            uint threshold = (uint)insertIdx;
            for (int i = 0; i < NodeCount; i++)
            {
                if (i == parentIdx || i == insertIdx) continue;
                var cur = Nodes[i];
                if (cur.ChildMask != 0UL && cur.FirstChildIndex >= threshold)
                    Nodes[i] = new Tree64Node(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex + 1u, cur.FirstValueIndex);
            }

            var updatedP = Nodes[parentIdx];
            uint newFirstChild = oldChildCnt == 0 ? (uint)insertIdx : updatedP.FirstChildIndex;
            Nodes[parentIdx] = new Tree64Node(updatedP.ChildMask | (1UL << slot), updatedP.LeafMask, newFirstChild, updatedP.FirstValueIndex);
            return insertIdx;
        }

        public void RemoveChild(int parentIdx, int slot, Span<int> pathNodes, int pathLen)
        {
            var p = Nodes[parentIdx];
            int remPos = Tree64BitOps.PopCountPrefix(p.ChildMask, slot);
            int removeIdx = (int)p.FirstChildIndex + remPos;

            int tailCount = NodeCount - (removeIdx + 1);
            if (tailCount > 0)
                Nodes.AsSpan(removeIdx + 1, tailCount).CopyTo(Nodes.AsSpan(removeIdx, tailCount));
            NodeCount--;

            if (removeIdx < parentIdx)
                parentIdx--;
            for (int k = 0; k < pathLen; k++)
            {
                if (pathNodes[k] > removeIdx)
                    pathNodes[k]--;
            }

            uint threshold = (uint)removeIdx;
            for (int i = 0; i < NodeCount; i++)
            {
                if (i == parentIdx) continue;
                var cur = Nodes[i];
                if (cur.ChildMask != 0UL && cur.FirstChildIndex > threshold)
                    Nodes[i] = new Tree64Node(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex - 1u, cur.FirstValueIndex);
            }

            var updatedP = Nodes[parentIdx];
            ulong newChildMask = updatedP.ChildMask & ~(1UL << slot);
            Nodes[parentIdx] = new Tree64Node(newChildMask, updatedP.LeafMask, newChildMask != 0UL ? updatedP.FirstChildIndex : 0u, updatedP.FirstValueIndex);
        }

        public void SetOrClearSlotLeafValue(int nodeIdx, int slot, bool setNonZero, T value)
        {
            var n = Nodes[nodeIdx];
            ulong bit = 1UL << slot;
            bool hadLeaf = (n.LeafMask & bit) != 0UL;
            int oldCnt = Tree64BitOps.PopCount(n.LeafMask);
            int rank = Tree64BitOps.PopCountPrefix(n.LeafMask, slot);

            Span<T> buf = stackalloc T[64];
            if (oldCnt > 0)
                Values.AsSpan((int)n.FirstValueIndex, oldCnt).CopyTo(buf);

            if (setNonZero)
            {
                if (hadLeaf)
                {
                    buf[rank] = value;
                    ReplaceNodeLeafValues(nodeIdx, n.LeafMask, buf.Slice(0, oldCnt));
                }
                else
                {
                    if (rank < oldCnt)
                        buf.Slice(rank, oldCnt - rank).CopyTo(buf.Slice(rank + 1, oldCnt - rank));
                    buf[rank] = value;
                    ReplaceNodeLeafValues(nodeIdx, n.LeafMask | bit, buf.Slice(0, oldCnt + 1));
                }
            }
            else if (hadLeaf)
            {
                if (rank + 1 < oldCnt)
                    buf.Slice(rank + 1, oldCnt - rank - 1).CopyTo(buf.Slice(rank, oldCnt - rank - 1));
                ReplaceNodeLeafValues(nodeIdx, n.LeafMask & ~bit, buf.Slice(0, oldCnt - 1));
            }
        }

        public byte[] SerializeV1(int levels)
        {
            int totalBytes = ComputeTreeByteLength(NodeCount, ValueCount, out int valuesOffset);
            byte[] encoded = AllocatePacketBytes(totalBytes);
            Tree64Codec.WriteHeader(
                encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                (uint)NodeCount, (uint)ValueCount, (uint)valuesOffset);

            int rawNodeEnd = Tree64Codec.HeaderSize + NodeCount * Tree64Node.ByteSize;
            if (valuesOffset > rawNodeEnd)
                encoded.AsSpan(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

            int rawValuesEnd = valuesOffset + ValueCount * ValueSize;
            if (totalBytes > rawValuesEnd)
                encoded.AsSpan(rawValuesEnd, totalBytes - rawValuesEnd).Clear();

            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(Nodes.AsSpan(0, NodeCount))
                    .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSize, NodeCount * Tree64Node.ByteSize));
                if (ValueCount > 0)
                    MemoryMarshal.AsBytes(Values.AsSpan(0, ValueCount))
                        .CopyTo(encoded.AsSpan(valuesOffset, ValueCount * ValueSize));
            }
            else
            {
                for (int i = 0; i < NodeCount; i++)
                    Tree64Codec.WriteNodeUnchecked(encoded, i, in Nodes[i]);
                for (int i = 0; i < ValueCount; i++)
                    WriteValueUnchecked(encoded, valuesOffset, i, Values[i]);
            }
            return encoded;
        }

        public void Dispose()
        {
            if (Nodes is not null) { ArrayPool<Tree64Node>.Shared.Return(Nodes); Nodes = null!; }
            if (Values is not null) { ArrayPool<T>.Shared.Return(Values); Values = null!; }
        }
    }

    private static byte[] ApplyLeafOutcomeToTreeV1(
        ReadOnlySpan<byte> srcData,
        int levels,
        int nodeCount,
        int valueCount,
        uint valuesOffset,
        Span<int> pathNodes,
        Span<int> pathSlots,
        int depth,
        BrickAnalysisKind outcomeKind,
        ulong newLeafMask,
        T uniformVal,
        ReadOnlySpan<T> newLeafVals)
    {
        if (depth == 1)
        {
            if (outcomeKind == BrickAnalysisKind.Empty) return BuildUniformOwned(default, levels);
            if (outcomeKind == BrickAnalysisKind.Uniform) return BuildUniformOwned(uniformVal, levels);
        }

        // Fast direct-splice path: node count is unchanged (Mixed -> Mixed) on little-endian!
        // Streams directly from srcData -> encoded in 1 copy instead of 3 (zero PatchArena / ArrayPool!).
        if (outcomeKind == BrickAnalysisKind.Mixed && BitConverter.IsLittleEndian)
        {
            int leafNodeIdx = pathNodes[depth - 1];
            Tree64Node oldLeaf = Tree64Codec.ReadNodeUnchecked(srcData, (uint)leafNodeIdx);
            int oldCnt = Tree64BitOps.PopCount(oldLeaf.LeafMask);
            uint oldFirst = oldLeaf.FirstValueIndex;
            int newCnt = newLeafVals.Length;
            int delta = newCnt - oldCnt;
            int newValCount = valueCount + delta;

            int newTotalBytes = ComputeTreeByteLength(nodeCount, newValCount, out int newValuesOffset);
            byte[] encoded = AllocatePacketBytes(newTotalBytes);
            Tree64Codec.WriteHeader(
                encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                (uint)nodeCount, (uint)newValCount, (uint)newValuesOffset);

            int rawNodeEnd = Tree64Codec.HeaderSize + nodeCount * Tree64Node.ByteSize;
            if (newValuesOffset > rawNodeEnd)
                encoded.AsSpan(rawNodeEnd, newValuesOffset - rawNodeEnd).Clear();
            int rawValuesEnd = newValuesOffset + newValCount * ValueSize;
            if (newTotalBytes > rawValuesEnd)
                encoded.AsSpan(rawValuesEnd, newTotalBytes - rawValuesEnd).Clear();

            // Copy all nodes directly and patch leaf + downstream FirstValueIndex offsets in-place.
            srcData.Slice(Tree64Codec.HeaderSize, nodeCount * Tree64Node.ByteSize)
                .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSize, nodeCount * Tree64Node.ByteSize));

            Span<Tree64Node> dstNodes = MemoryMarshal.Cast<byte, Tree64Node>(
                encoded.AsSpan(Tree64Codec.HeaderSize, nodeCount * Tree64Node.ByteSize));
            dstNodes[leafNodeIdx] = new Tree64Node(0UL, newLeafMask, 0u, oldFirst);

            if (delta != 0)
            {
                uint threshold = (uint)((int)oldFirst + oldCnt);
                ref Tree64Node nr = ref MemoryMarshal.GetReference(dstNodes);
                nuint nLen = (nuint)(uint)nodeCount;
                nuint skip = (nuint)(uint)leafNodeIdx;
                for (nuint i = 0; i < nLen; i++)
                {
                    if (i == skip) continue;
                    ref Tree64Node cur = ref Unsafe.Add(ref nr, i);
                    if (cur.LeafMask != 0UL && cur.FirstValueIndex >= threshold)
                        cur = new Tree64Node(cur.ChildMask, cur.LeafMask, cur.FirstChildIndex, (uint)(cur.FirstValueIndex + delta));
                }
            }

            // Splice values directly from srcData -> encoded in 2 contiguous block copies + tiny leaf write.
            int prefixBytes = (int)oldFirst * ValueSize;
            if (prefixBytes > 0)
                srcData.Slice((int)valuesOffset, prefixBytes).CopyTo(encoded.AsSpan(newValuesOffset, prefixBytes));

            int leafBytes = newCnt * ValueSize;
            MemoryMarshal.AsBytes(newLeafVals).CopyTo(encoded.AsSpan(newValuesOffset + prefixBytes, leafBytes));

            int oldEnd = (int)oldFirst + oldCnt;
            int suffixBytes = (valueCount - oldEnd) * ValueSize;
            if (suffixBytes > 0)
                srcData.Slice((int)valuesOffset + oldEnd * ValueSize, suffixBytes)
                    .CopyTo(encoded.AsSpan(newValuesOffset + prefixBytes + leafBytes, suffixBytes));

            return encoded;
        }

        var arena = new PatchArena(srcData, nodeCount, valueCount, valuesOffset, extraNodes: 2, extraValues: 64);
        try
        {
            int leafNodeIdx = pathNodes[depth - 1];
            if (outcomeKind == BrickAnalysisKind.Mixed)
            {
                arena.ReplaceNodeLeafValues(leafNodeIdx, newLeafMask, newLeafVals);
                return arena.SerializeV1(levels);
            }

            // Leaf collapsed to Empty or Uniform -> clear leaf values and bubble up!
            arena.ReplaceNodeLeafValues(leafNodeIdx, 0UL, ReadOnlySpan<T>.Empty);
            return BubbleUpCollapseV1(ref arena, levels, pathNodes, pathSlots, depth - 2, outcomeKind, uniformVal);
        }
        finally
        {
            arena.Dispose();
        }
    }

    private static byte[] ApplyDirectSlotUniformEditToTreeV1(
        ReadOnlySpan<byte> srcData,
        int levels,
        int nodeCount,
        int valueCount,
        uint valuesOffset,
        Span<int> pathNodes,
        Span<int> pathSlots,
        int depth,
        BrickAnalysisKind bKind,
        T bUniform)
    {
        var arena = new PatchArena(srcData, nodeCount, valueCount, valuesOffset, extraNodes: 2, extraValues: 64);
        try
        {
            int pIdx = pathNodes[depth - 1];
            int slot = pathSlots[depth - 1];
            arena.SetOrClearSlotLeafValue(pIdx, slot, bKind == BrickAnalysisKind.Uniform, bUniform);
            return CheckAndBubbleUpNodeV1(ref arena, levels, pathNodes, pathSlots, depth - 1);
        }
        finally
        {
            arena.Dispose();
        }
    }

    private static byte[] BubbleUpCollapseV1(
        ref PatchArena arena,
        int levels,
        Span<int> pathNodes,
        Span<int> pathSlots,
        int d,
        BrickAnalysisKind childKind,
        T childUniform)
    {
        while (d >= 0)
        {
            int slot = pathSlots[d];
            arena.RemoveChild(pathNodes[d], slot, pathNodes, d + 1);
            int pIdx = pathNodes[d];

            if (childKind == BrickAnalysisKind.Uniform)
                arena.SetOrClearSlotLeafValue(pIdx, slot, setNonZero: true, childUniform);

            var p = arena.Nodes[pIdx];
            if (p.ChildMask != 0UL)
                return arena.SerializeV1(levels);

            if (p.LeafMask == 0UL)
            {
                if (d == 0)
                    return BuildUniformOwned(default, levels);
                childKind = BrickAnalysisKind.Empty;
                childUniform = default;
                d--;
                continue;
            }

            ulong am = d == 0 ? Tree64Codec.RootActiveMask(levels) : Tree64Codec.FullActiveMask;
            if (p.LeafMask == am)
            {
                int cnt = Tree64BitOps.PopCount(am);
                T first = arena.Values[p.FirstValueIndex];
                bool allSame = true;
                for (int i = 1; i < cnt; i++)
                {
                    if (!AreEqual(in arena.Values[p.FirstValueIndex + i], in first))
                    {
                        allSame = false;
                        break;
                    }
                }
                if (allSame)
                {
                    arena.ReplaceNodeLeafValues(pIdx, 0UL, ReadOnlySpan<T>.Empty);
                    if (d == 0)
                        return BuildUniformOwned(first, levels);
                    childKind = BrickAnalysisKind.Uniform;
                    childUniform = first;
                    d--;
                    continue;
                }
            }

            return arena.SerializeV1(levels);
        }

        return arena.SerializeV1(levels);
    }

    private static byte[] CheckAndBubbleUpNodeV1(
        ref PatchArena arena,
        int levels,
        Span<int> pathNodes,
        Span<int> pathSlots,
        int d)
    {
        int pIdx = pathNodes[d];
        var p = arena.Nodes[pIdx];
        if (p.ChildMask != 0UL)
            return arena.SerializeV1(levels);

        if (p.LeafMask == 0UL)
        {
            if (d == 0) return BuildUniformOwned(default, levels);
            return BubbleUpCollapseV1(ref arena, levels, pathNodes, pathSlots, d - 1, BrickAnalysisKind.Empty, default);
        }

        ulong am = d == 0 ? Tree64Codec.RootActiveMask(levels) : Tree64Codec.FullActiveMask;
        if (p.LeafMask == am)
        {
            int cnt = Tree64BitOps.PopCount(am);
            T first = arena.Values[p.FirstValueIndex];
            bool allSame = true;
            for (int i = 1; i < cnt; i++)
            {
                if (!AreEqual(in arena.Values[p.FirstValueIndex + i], in first))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
            {
                arena.ReplaceNodeLeafValues(pIdx, 0UL, ReadOnlySpan<T>.Empty);
                if (d == 0) return BuildUniformOwned(first, levels);
                return BubbleUpCollapseV1(ref arena, levels, pathNodes, pathSlots, d - 1, BrickAnalysisKind.Uniform, first);
            }
        }

        return arena.SerializeV1(levels);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static byte[] ApplyCoarseSplitToTreeV1(
        ReadOnlySpan<byte> srcData,
        int levels,
        int nodeCount,
        int valueCount,
        uint valuesOffset,
        Span<int> pathNodes,
        Span<int> pathSlots,
        int depth,
        int splitShift,
        T bg,
        int targetX,
        int targetY,
        int targetZ,
        BrickAnalysisKind leafKind,
        ulong leafMask,
        T leafUniform,
        ReadOnlySpan<T> leafVals)
    {
        // Fast single-copy direct splice for Mixed leaf outcomes on little-endian (eliminates PatchArena 3x copy!).
        if (leafKind == BrickAnalysisKind.Mixed && BitConverter.IsLittleEndian)
        {
            int parentIdx = pathNodes[depth - 1];
            int curSlot = pathSlots[depth - 1];
            ulong curBit = 1UL << curSlot;
            bool bgNonZero = !IsZero(in bg);
            Tree64Node parentNode = Tree64Codec.ReadNodeUnchecked(srcData, (uint)parentIdx);

            int extraNodes = splitShift >> 1; // 1 for shift==2, 2 for shift==4, etc.
            int interCount = extraNodes - 1;
            int oldParentChildCnt = Tree64BitOps.PopCount(parentNode.ChildMask);
            int insertPos = Tree64BitOps.PopCountPrefix(parentNode.ChildMask, curSlot);
            int insertIdx = oldParentChildCnt == 0 ? nodeCount : (int)parentNode.FirstChildIndex + insertPos;
            int parentIdxNew = insertIdx <= parentIdx ? parentIdx + 1 : parentIdx;

            int remValPos = bgNonZero
                ? (int)parentNode.FirstValueIndex + Tree64BitOps.PopCountPrefix(parentNode.LeafMask, curSlot)
                : -1;
            uint oldParentValEnd = bgNonZero
                ? parentNode.FirstValueIndex + (uint)Tree64BitOps.PopCount(parentNode.LeafMask)
                : uint.MaxValue;

            int newNodeCount = nodeCount + extraNodes;
            int baseValCount = valueCount - (bgNonZero ? 1 : 0);
            int addedInterVals = bgNonZero ? interCount * 63 : 0;
            int newValCount = baseValCount + addedInterVals + leafVals.Length;

            int newTotalBytes = ComputeTreeByteLength(newNodeCount, newValCount, out int newValuesOffset);
            byte[] encoded = AllocatePacketBytes(newTotalBytes);
            Tree64Codec.WriteHeader(
                encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                (uint)newNodeCount, (uint)newValCount, (uint)newValuesOffset);

            int rawNodeEnd = Tree64Codec.HeaderSize + newNodeCount * Tree64Node.ByteSize;
            if (newValuesOffset > rawNodeEnd)
                encoded.AsSpan(rawNodeEnd, newValuesOffset - rawNodeEnd).Clear();
            int rawValuesEnd = newValuesOffset + newValCount * ValueSize;
            if (newTotalBytes > rawValuesEnd)
                encoded.AsSpan(rawValuesEnd, newTotalBytes - rawValuesEnd).Clear();

            // 1. Copy old nodes directly into destination with a 1-node gap at insertIdx.
            if (insertIdx > 0)
                srcData.Slice(Tree64Codec.HeaderSize, insertIdx * Tree64Node.ByteSize)
                    .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSize, insertIdx * Tree64Node.ByteSize));
            int tailNodes = nodeCount - insertIdx;
            if (tailNodes > 0)
                srcData.Slice(Tree64Codec.HeaderSize + insertIdx * Tree64Node.ByteSize, tailNodes * Tree64Node.ByteSize)
                    .CopyTo(encoded.AsSpan(Tree64Codec.HeaderSize + (insertIdx + 1) * Tree64Node.ByteSize, tailNodes * Tree64Node.ByteSize));

            Span<Tree64Node> dstNodes = MemoryMarshal.Cast<byte, Tree64Node>(
                encoded.AsSpan(Tree64Codec.HeaderSize, newNodeCount * Tree64Node.ByteSize));

            // Fix up shifted FirstChildIndex (+1 for >= insertIdx) and FirstValueIndex (-1 for >= oldParentValEnd) in one sweep.
            uint childThresh = (uint)insertIdx;
            ref Tree64Node nr = ref MemoryMarshal.GetReference(dstNodes);
            nuint oldSpanEnd = (nuint)(uint)(nodeCount + 1);
            nuint skipIns = (nuint)(uint)insertIdx;
            nuint skipPar = (nuint)(uint)parentIdxNew;
            for (nuint i = 0; i < oldSpanEnd; i++)
            {
                if (i == skipIns || i == skipPar) continue;
                ref Tree64Node cur = ref Unsafe.Add(ref nr, i);
                bool modChild = cur.ChildMask != 0UL && cur.FirstChildIndex >= childThresh;
                bool modVal = bgNonZero && cur.LeafMask != 0UL && cur.FirstValueIndex >= oldParentValEnd;
                if (modChild | modVal)
                {
                    cur = new Tree64Node(
                        cur.ChildMask, cur.LeafMask,
                        modChild ? cur.FirstChildIndex + 1u : cur.FirstChildIndex,
                        modVal ? cur.FirstValueIndex - 1u : cur.FirstValueIndex);
                }
            }

            // Update parent node directly.
            ulong newParentLeafMask = bgNonZero ? (parentNode.LeafMask & ~curBit) : parentNode.LeafMask;
            dstNodes[parentIdxNew] = new Tree64Node(
                parentNode.ChildMask | curBit,
                newParentLeafMask,
                oldParentChildCnt == 0 ? (uint)insertIdx : parentNode.FirstChildIndex,
                newParentLeafMask != 0UL ? parentNode.FirstValueIndex : 0u);

            // 2. Copy old values directly (removing 1 slot at remValPos if bgNonZero) and append new spine/leaf values.
            if (bgNonZero)
            {
                int preBytes = remValPos * ValueSize;
                if (preBytes > 0)
                    srcData.Slice((int)valuesOffset, preBytes).CopyTo(encoded.AsSpan(newValuesOffset, preBytes));
                int postCount = valueCount - (remValPos + 1);
                if (postCount > 0)
                    srcData.Slice((int)valuesOffset + (remValPos + 1) * ValueSize, postCount * ValueSize)
                        .CopyTo(encoded.AsSpan(newValuesOffset + preBytes, postCount * ValueSize));
            }
            else if (valueCount > 0)
            {
                srcData.Slice((int)valuesOffset, valueCount * ValueSize)
                    .CopyTo(encoded.AsSpan(newValuesOffset, valueCount * ValueSize));
            }

            Span<T> dstVals = MemoryMarshal.Cast<byte, T>(
                encoded.AsSpan(newValuesOffset, newValCount * ValueSize));
            int valCursor = baseValCount;

            // 3. Emit spine nodes: first at insertIdx, remaining appended contiguously at nodeCount + 1 .. newNodeCount - 1!
            int curWriteNodeIdx = insertIdx;
            int appendNodeCursor = nodeCount + 1;
            for (int cs = splitShift - 2; cs >= 0; cs -= 2)
            {
                if (cs == 0)
                {
                    uint leafFv = (uint)valCursor;
                    leafVals.CopyTo(dstVals.Slice(valCursor, leafVals.Length));
                    valCursor += leafVals.Length;
                    dstNodes[curWriteNodeIdx] = new Tree64Node(0UL, leafMask, 0u, leafFv);
                }
                else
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
                    int nextChildIdx = appendNodeCursor++;
                    dstNodes[curWriteNodeIdx] = new Tree64Node(nextBit, interLeafMask, (uint)nextChildIdx, interFv);
                    curWriteNodeIdx = nextChildIdx;
                }
            }

            return encoded;
        }

        var arena = new PatchArena(srcData, nodeCount, valueCount, valuesOffset, extraNodes: 8, extraValues: 384);
        try
        {
            int curParentIdx = pathNodes[depth - 1];
            int curSlot = pathSlots[depth - 1];
            bool bgNonZero = !IsZero(in bg);

            // Clear the coarse uniform leaf entry on curParentIdx if it was non-zero.
            if (bgNonZero)
                arena.SetOrClearSlotLeafValue(curParentIdx, curSlot, setNonZero: false, default);

            Span<T> fillBuf = stackalloc T[64];
            if (bgNonZero) fillBuf.Fill(bg);

            // Descend from splitShift - 2 down to 0, creating intermediate nodes along the path.
            for (int cs = splitShift - 2; cs >= 0; cs -= 2)
            {
                if (cs == 0)
                {
                    // Bottom 4x4x4 leaf level!
                    if (leafKind == BrickAnalysisKind.Mixed)
                    {
                        arena.EnsureValueCapacity(arena.ValueCount + leafVals.Length);
                        uint fv = (uint)arena.ValueCount;
                        leafVals.CopyTo(arena.Values.AsSpan(arena.ValueCount, leafVals.Length));
                        arena.ValueCount += leafVals.Length;
                        var leafNode = new Tree64Node(0UL, leafMask, 0u, fv);
                        arena.InsertChild(curParentIdx, curSlot, in leafNode, Span<int>.Empty, 0);
                    }
                    else if (leafKind == BrickAnalysisKind.Uniform)
                    {
                        arena.SetOrClearSlotLeafValue(curParentIdx, curSlot, setNonZero: true, leafUniform);
                    }
                    // If Empty, slot is simply left 0 in both ChildMask and LeafMask!
                }
                else
                {
                    int nextSlot = (((targetX >> cs) & 3) << 4) | (((targetY >> cs) & 3) << 2) | ((targetZ >> cs) & 3);
                    ulong nextBit = 1UL << nextSlot;
                    ulong interLeafMask = bgNonZero ? (Tree64Codec.FullActiveMask & ~nextBit) : 0UL;
                    uint interFv = 0u;
                    if (interLeafMask != 0UL)
                    {
                        arena.EnsureValueCapacity(arena.ValueCount + 63);
                        interFv = (uint)arena.ValueCount;
                        fillBuf.Slice(0, 63).CopyTo(arena.Values.AsSpan(arena.ValueCount, 63));
                        arena.ValueCount += 63;
                    }
                    var interNode = new Tree64Node(0UL, interLeafMask, 0u, interFv);
                    curParentIdx = arena.InsertChild(curParentIdx, curSlot, in interNode, Span<int>.Empty, 0);
                    curSlot = nextSlot;
                }
            }

            return arena.SerializeV1(levels);
        }
        finally
        {
            arena.Dispose();
        }
    }
}
