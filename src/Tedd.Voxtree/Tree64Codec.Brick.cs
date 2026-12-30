using System;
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
    // Phase 5: Zero-Transpose Contiguous 4x4x4 Brick-Native Kernels
    // Every 4x4x4 leaf brick in DenseVoxelLayout.Brick4x4x4 is 64 contiguous T
    // values in exact Tree64Node bit order ((lx << 4) | (ly << 2) | lz).
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildBrick4x4x4Leaf(
        ref T srcRef,
        int brickIdx,
        ref TopDownScratch scratch)
    {
        ref T brickRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)(brickIdx << 6));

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

                Vector256<uint> orAll = (v0 | v1) | (v2 | v3) | (v4 | v5) | (v6 | v7);
                if (orAll == Vector256<uint>.Zero)
                    return SubtreeOutcome.Empty;

                Vector256<uint> first = Vector256.Create(uRef);
                Vector256<uint> diff =
                    ((v0 ^ first) | (v1 ^ first)) | ((v2 ^ first) | (v3 ^ first)) |
                    ((v4 ^ first) | (v5 ^ first)) | ((v6 ^ first) | (v7 ^ first));
                if (diff == Vector256<uint>.Zero)
                    return SubtreeOutcome.Uniform(brickRef);

                Vector256<uint> z = Vector256<uint>.Zero;
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 8) |
                    ((ulong)Vector256.Equals(v2, z).ExtractMostSignificantBits() << 16) |
                    ((ulong)Vector256.Equals(v3, z).ExtractMostSignificantBits() << 24) |
                    ((ulong)Vector256.Equals(v4, z).ExtractMostSignificantBits() << 32) |
                    ((ulong)Vector256.Equals(v5, z).ExtractMostSignificantBits() << 40) |
                    ((ulong)Vector256.Equals(v6, z).ExtractMostSignificantBits() << 48) |
                    ((ulong)Vector256.Equals(v7, z).ExtractMostSignificantBits() << 56);

                ulong leafMask = ~zm;
                if (leafMask == ulong.MaxValue)
                {
                    ref T dstFull = ref scratch.ReserveValues(64, out uint fullIdx);
                    ref uint dFull = ref Unsafe.As<T, uint>(ref dstFull);
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 8);
                    v2.StoreUnsafe(ref dFull, 16); v3.StoreUnsafe(ref dFull, 24);
                    v4.StoreUnsafe(ref dFull, 32); v5.StoreUnsafe(ref dFull, 40);
                    v6.StoreUnsafe(ref dFull, 48); v7.StoreUnsafe(ref dFull, 56);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fullIdx));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref T dst = ref scratch.ReserveValuesWithSlack(cnt, 8, out uint firstValIdx);
                ref uint dRef = ref Unsafe.As<T, uint>(ref dst);
                ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
                nuint o = 0;
                o = CompactVec8UInt32(v0, (uint)(leafMask & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v1, (uint)((leafMask >> 8) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v2, (uint)((leafMask >> 16) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v3, (uint)((leafMask >> 24) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v4, (uint)((leafMask >> 32) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v5, (uint)((leafMask >> 40) & 0xFFu), ref permRef, ref dRef, o);
                o = CompactVec8UInt32(v6, (uint)((leafMask >> 48) & 0xFFu), ref permRef, ref dRef, o);
                CompactVec8UInt32(v7, (uint)(leafMask >> 56), ref permRef, ref dRef, o);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
            }

            if (ValueSize == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref brickRef);
                Vector256<byte> v0 = Vector256.LoadUnsafe(ref bRef, 0);
                Vector256<byte> v1 = Vector256.LoadUnsafe(ref bRef, 32);
                if ((v0 | v1) == Vector256<byte>.Zero)
                    return SubtreeOutcome.Empty;

                Vector256<byte> first = Vector256.Create(bRef);
                if (((v0 ^ first) | (v1 ^ first)) == Vector256<byte>.Zero)
                    return SubtreeOutcome.Uniform(brickRef);

                Vector256<byte> z = Vector256<byte>.Zero;
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 32);
                ulong leafMask = ~zm;
                if (leafMask == ulong.MaxValue)
                {
                    ref T dstFull = ref scratch.ReserveValues(64, out uint fullIdx);
                    ref byte dFull = ref Unsafe.As<T, byte>(ref dstFull);
                    v0.StoreUnsafe(ref dFull, 0);
                    v1.StoreUnsafe(ref dFull, 32);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fullIdx));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref T dst = ref scratch.ReserveValuesWithSlack(cnt, 8, out uint firstValIdx);
                Compact64BytesAvx2(ref bRef, leafMask, ref Unsafe.As<T, byte>(ref dst));
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
            }

            if (ValueSize == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref brickRef);
                Vector256<ushort> v0 = Vector256.LoadUnsafe(ref sRef, 0);
                Vector256<ushort> v1 = Vector256.LoadUnsafe(ref sRef, 16);
                Vector256<ushort> v2 = Vector256.LoadUnsafe(ref sRef, 32);
                Vector256<ushort> v3 = Vector256.LoadUnsafe(ref sRef, 48);
                if (((v0 | v1) | (v2 | v3)) == Vector256<ushort>.Zero)
                    return SubtreeOutcome.Empty;

                Vector256<ushort> first = Vector256.Create(sRef);
                if ((((v0 ^ first) | (v1 ^ first)) | ((v2 ^ first) | (v3 ^ first))) == Vector256<ushort>.Zero)
                    return SubtreeOutcome.Uniform(brickRef);

                Vector256<ushort> z = Vector256<ushort>.Zero;
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 16) |
                    ((ulong)Vector256.Equals(v2, z).ExtractMostSignificantBits() << 32) |
                    ((ulong)Vector256.Equals(v3, z).ExtractMostSignificantBits() << 48);
                ulong leafMask = ~zm;
                if (leafMask == ulong.MaxValue)
                {
                    ref T dstFull = ref scratch.ReserveValues(64, out uint fullIdx);
                    ref ushort dFull = ref Unsafe.As<T, ushort>(ref dstFull);
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 16);
                    v2.StoreUnsafe(ref dFull, 32); v3.StoreUnsafe(ref dFull, 48);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fullIdx));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref T dst = ref scratch.ReserveValuesWithSlack(cnt, 8, out uint firstValIdx);
                Compact64UInt16Avx2(ref sRef, leafMask, ref Unsafe.As<T, ushort>(ref dst));
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
            }
        }
#endif

        // Scalar fallback for 8B/16B types and netstandard2.1
        T firstVal = brickRef;
        bool allSame = true;
        ulong mask = 0UL;
        int nonZero = 0;
        for (nuint i = 0; i < 64; i++)
        {
            T v = Unsafe.Add(ref brickRef, i);
            if (!AreEqual(in v, in firstVal)) allSame = false;
            if (!IsZero(in v)) { mask |= 1UL << (int)i; nonZero++; }
        }
        if (mask == 0UL) return SubtreeOutcome.Empty;
        if (mask == ulong.MaxValue && allSame) return SubtreeOutcome.Uniform(firstVal);

        ref T d = ref scratch.ReserveValues(nonZero, out uint fIdx);
        if (mask == ulong.MaxValue)
        {
            for (nuint i = 0; i < 64; i++) Unsafe.Add(ref d, i) = Unsafe.Add(ref brickRef, i);
        }
        else
        {
            nuint o = 0;
            ulong rem = mask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                Unsafe.Add(ref d, o++) = Unsafe.Add(ref brickRef, (nuint)(uint)b);
            }
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, mask, 0u, fIdx));
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint CompactVec8UInt32(Vector256<uint> v, uint m8, ref ulong permRef, ref uint dstRef, nuint outIdx)
    {
        if (m8 == 0u) return outIdx;
        ulong perm8 = Unsafe.Add(ref permRef, (nuint)m8);
        Vector256<int> idx = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(perm8).AsByte());
        Avx2.PermuteVar8x32(v, idx.AsUInt32()).StoreUnsafe(ref dstRef, outIdx);
        return outIdx + (nuint)(uint)BitOperations.PopCount(m8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Compact64BytesAvx2(ref byte srcRef, ulong mask, ref byte dstRef)
    {
        ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
        nuint o = 0;
        for (int g = 0; g < 8; g++)
        {
            uint m8 = (uint)((mask >> (g << 3)) & 0xFFu);
            if (m8 == 0u) continue;
            Vector128<byte> v = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, (nuint)(uint)(g << 3)))).AsByte();
            Vector128<byte> ctrl = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)m8)).AsByte();
            Vector128<byte> packed = Ssse3.Shuffle(v, ctrl);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, o), packed.AsUInt64().ToScalar());
            o += (nuint)(uint)BitOperations.PopCount(m8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Compact64UInt16Avx2(ref ushort srcRef, ulong mask, ref ushort dstRef)
    {
        ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
        Vector128<byte> addOne = Vector128.Create((byte)0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1);
        nuint o = 0;
        for (int g = 0; g < 8; g++)
        {
            uint m8 = (uint)((mask >> (g << 3)) & 0xFFu);
            if (m8 == 0u) continue;
            Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)(uint)(g << 3)).AsByte();
            Vector128<byte> idx8 = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)m8)).AsByte();
            Vector128<byte> dbl = Sse2.Add(idx8, idx8);
            Vector128<byte> ctrl = Sse2.Add(Sse2.UnpackLow(dbl, dbl), addOne);
            Vector128<byte> packed = Ssse3.Shuffle(v, ctrl);
            packed.AsUInt16().StoreUnsafe(ref dstRef, o);
            o += (nuint)(uint)BitOperations.PopCount(m8);
        }
    }
#endif

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildBrick4x4x4Node(
        ref T srcRef,
        int baseBX, int baseBY, int baseBZ,
        int brickSide, int brickPlane,
        int childShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
        {
            int brickIdx = baseBX * brickPlane + baseBY * brickSide + baseBZ;
            return BuildBrick4x4x4Leaf(ref srcRef, brickIdx, ref scratch);
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        int nextShift = childShift - 2;
        int brickStep = 1 << nextShift; // childShift == 2 -> brickStep == 1 (1 brick per child!)
        ulong rem = activeMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int bx = baseBX + ((b >> 4) & 3) * brickStep;
            int by = baseBY + ((b >> 2) & 3) * brickStep;
            int bz = baseBZ + (b & 3) * brickStep;

            var child = nextShift == 0
                ? BuildBrick4x4x4Leaf(ref srcRef, bx * brickPlane + by * brickSide + bz, ref scratch)
                : BuildBrick4x4x4Node(ref srcRef, bx, by, bz, brickSide, brickPlane, nextShift, Tree64Codec.FullActiveMask, ref scratch);

            if (child.Kind == SubtreeKind.Node)
            {
                subMask |= bit;
                readyChildren[readyCount++] = child.Node;
            }
            else if (child.Kind == SubtreeKind.Uniform)
            {
                leafMask |= bit;
                leafValues[b] = child.UniformValue;
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask,
            readyChildren.Slice(0, readyCount), leafValues, ref scratch);
    }

    // Coarse-LOD builder for Brick4x4x4 when stopShift >= 2 (samples origin voxel of each coarse cell).
    private static SubtreeOutcome BuildBrick4x4x4CoarseNode(
        ref T srcRef,
        int baseX, int baseY, int baseZ,
        int side,
        int effShift,
        ulong activeMask,
        int stopShift,
        ref TopDownScratch scratch)
    {
        if (effShift == 0)
        {
            Span<T> buf = stackalloc T[64];
            T first = default;
            bool hasFirst = false;
            bool allSame = true;
            ulong leafMask = 0UL;
            int nonZero = 0;
            int step = 1 << stopShift;
            ulong rem = activeMask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                int x = baseX + ((b >> 4) & 3) * step;
                int y = baseY + ((b >> 2) & 3) * step;
                int z = baseZ + (b & 3) * step;
                T v = Unsafe.Add(ref srcRef, (nuint)(uint)default(Brick4x4x4Layout).Index(x, y, z, side));
                if (!hasFirst) { first = v; hasFirst = true; }
                else if (!AreEqual(in v, in first)) allSame = false;
                if (!IsZero(in v)) { leafMask |= 1UL << b; buf[nonZero++] = v; }
            }
            if (leafMask == 0UL) return SubtreeOutcome.Empty;
            if (leafMask == activeMask && allSame) return SubtreeOutcome.Uniform(first);
            uint fv = scratch.AppendValues(buf.Slice(0, nonZero));
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fv));
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyCount = 0;
        ulong subMask = 0UL;
        ulong lMask = 0UL;
        int nextEff = effShift - 2;
        int childStep = 1 << (effShift + stopShift);
        ulong r = activeMask;
        while (r != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(r);
            ulong bit = 1UL << b;
            r &= r - 1UL;
            var child = BuildBrick4x4x4CoarseNode(ref srcRef,
                baseX + ((b >> 4) & 3) * childStep,
                baseY + ((b >> 2) & 3) * childStep,
                baseZ + (b & 3) * childStep,
                side, nextEff, Tree64Codec.FullActiveMask, stopShift, ref scratch);
            if (child.Kind == SubtreeKind.Node) { subMask |= bit; readyChildren[readyCount++] = child.Node; }
            else if (child.Kind == SubtreeKind.Uniform) { lMask |= bit; leafValues[b] = child.UniformValue; }
        }
        return FinalizeInternalNode(subMask, lMask, activeMask, readyChildren.Slice(0, readyCount), leafValues, ref scratch);
    }

    // -------------------------------------------------------------------------
    // Zero-Transpose Contiguous CopyTo Expander for Brick4x4x4
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearContiguous64(ref T dstBrick)
    {
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated)
        {
            ref byte d = ref Unsafe.As<T, byte>(ref dstBrick);
            nuint bytes = (nuint)(64 * ValueSize);
            for (nuint off = 0; off < bytes; off += 32)
                Vector256<byte>.Zero.StoreUnsafe(ref d, off);
            return;
        }
#endif
        for (nuint i = 0; i < 64; i++)
            Unsafe.Add(ref dstBrick, i) = default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillContiguous64(ref T dstBrick, T value)
    {
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated)
        {
            if (ValueSize == 4)
            {
                ref uint d = ref Unsafe.As<T, uint>(ref dstBrick);
                Vector256<uint> v = Vector256.Create(Unsafe.As<T, uint>(ref value));
                v.StoreUnsafe(ref d, 0);  v.StoreUnsafe(ref d, 8);
                v.StoreUnsafe(ref d, 16); v.StoreUnsafe(ref d, 24);
                v.StoreUnsafe(ref d, 32); v.StoreUnsafe(ref d, 40);
                v.StoreUnsafe(ref d, 48); v.StoreUnsafe(ref d, 56);
                return;
            }
            if (ValueSize == 1)
            {
                ref byte d = ref Unsafe.As<T, byte>(ref dstBrick);
                Vector256<byte> v = Vector256.Create(Unsafe.As<T, byte>(ref value));
                v.StoreUnsafe(ref d, 0);
                v.StoreUnsafe(ref d, 32);
                return;
            }
            if (ValueSize == 2)
            {
                ref ushort d = ref Unsafe.As<T, ushort>(ref dstBrick);
                Vector256<ushort> v = Vector256.Create(Unsafe.As<T, ushort>(ref value));
                v.StoreUnsafe(ref d, 0);  v.StoreUnsafe(ref d, 16);
                v.StoreUnsafe(ref d, 32); v.StoreUnsafe(ref d, 48);
                return;
            }
        }
#endif
        for (nuint i = 0; i < 64; i++)
            Unsafe.Add(ref dstBrick, i) = value;
    }

    private static void FillBrickCubeZero(ref T dstRef, int baseBX, int baseBY, int baseBZ, int brickSide, int brickPlane, int brickCount)
    {
        if (brickCount == 1)
        {
            ClearContiguous64(ref Unsafe.Add(ref dstRef, (nuint)(uint)((baseBX * brickPlane + baseBY * brickSide + baseBZ) << 6)));
            return;
        }
        int runElems = brickCount << 6;
        for (int bx = 0; bx < brickCount; bx++)
        {
            int xOff = (baseBX + bx) * brickPlane;
            for (int by = 0; by < brickCount; by++)
            {
                nuint off = (nuint)(uint)((xOff + (baseBY + by) * brickSide + baseBZ) << 6);
                for (int b = 0; b < brickCount; b++)
                    ClearContiguous64(ref Unsafe.Add(ref dstRef, off + (nuint)(uint)(b << 6)));
            }
        }
        _ = runElems;
    }

    private static void FillBrickCube(ref T dstRef, int baseBX, int baseBY, int baseBZ, int brickSide, int brickPlane, int brickCount, T value)
    {
        if (brickCount == 1)
        {
            FillContiguous64(ref Unsafe.Add(ref dstRef, (nuint)(uint)((baseBX * brickPlane + baseBY * brickSide + baseBZ) << 6)), value);
            return;
        }
        for (int bx = 0; bx < brickCount; bx++)
        {
            int xOff = (baseBX + bx) * brickPlane;
            for (int by = 0; by < brickCount; by++)
            {
                nuint off = (nuint)(uint)((xOff + (baseBY + by) * brickSide + baseBZ) << 6);
                for (int b = 0; b < brickCount; b++)
                    FillContiguous64(ref Unsafe.Add(ref dstRef, off + (nuint)(uint)(b << 6)), value);
            }
        }
    }

    private static void ExpandLeaf4Brick4x4x4(
        ref byte dataRef,
        ref T valBase,
        uint nodeIdx,
        ref T dstRef,
        int brickIdx,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIdx * Tree64Node.ByteSize);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
        ref T dstBrick = ref Unsafe.Add(ref dstRef, (nuint)(uint)(brickIdx << 6));

        if (leafMask == 0UL)
        {
            ClearContiguous64(ref dstBrick);
            return;
        }

        uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
        ref T src = ref Unsafe.Add(ref valBase, (nuint)firstVal);

        if (leafMask == ulong.MaxValue)
        {
            // Direct contiguous 64-element copy (zero transpose, zero striding!).
            Unsafe.CopyBlockUnaligned(
                ref Unsafe.As<T, byte>(ref dstBrick),
                ref Unsafe.As<T, byte>(ref src),
                (uint)(64 * ValueSize));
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

    private static void ExpandNodeBrick4x4x4(
        ref byte dataRef,
        ref T valBase,
        uint nodeIdx,
        ref T dstRef,
        int baseBX, int baseBY, int baseBZ,
        int brickSide, int brickPlane,
        int childShift,
        ulong activeMask,
        nuint safeExpandEnd)
    {
        if (childShift == 0)
        {
            ExpandLeaf4Brick4x4x4(ref dataRef, ref valBase, nodeIdx, ref dstRef,
                baseBX * brickPlane + baseBY * brickSide + baseBZ, safeExpandEnd);
            return;
        }

        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIdx * Tree64Node.ByteSize);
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
                    ExpandLeaf4Brick4x4x4(ref dataRef, ref valBase, cIdx, ref dstRef, bx * brickPlane + by * brickSide + bz, safeExpandEnd);
                else
                    ExpandNodeBrick4x4x4(ref dataRef, ref valBase, cIdx, ref dstRef, bx, by, bz, brickSide, brickPlane, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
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

    // -------------------------------------------------------------------------
    // Shell Stage 1 & Stage 3 Native Brick4x4x4 Support
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildOccupancyBrick4x4x4Slice(
        ref T srcRef,
        ref ulong occRef,
        int side,
        int wordsPerRow,
        int bxStart,
        int bxEnd)
    {
        int brickSide = side >> 2;
        int brickPlane = brickSide * brickSide;
        int planeWords = side * wordsPerRow;
        ulong anySolid = 0UL;
        Span<ulong> bMasks = stackalloc ulong[16];
        int groupCount = brickSide < 16 ? brickSide : 16;

        for (int bx = bxStart; bx < bxEnd; bx++)
        {
            int xBase = bx << 2;
            int bxOff = bx * brickPlane;
            for (int by = 0; by < brickSide; by++)
            {
                int yBase = by << 2;
                int bxyOff = bxOff + by * brickSide;
                for (int wz = 0; wz < wordsPerRow; wz++)
                {
                    int bzBase = wz << 4;
                    ulong anyGroup = 0UL;
                    ulong allFull = brickSide >= 16 ? ulong.MaxValue : 0UL;
                    uint nzBricks = 0u;

                    for (int gb = 0; gb < groupCount; gb++)
                    {
                        int brickIdx = bxyOff + bzBase + gb;
                        ulong m = ComputeBrickNonZeroMask64(ref Unsafe.Add(ref srcRef, (nuint)(uint)(brickIdx << 6)));
                        bMasks[gb] = m;
                        anyGroup |= m;
                        allFull &= m;
                        if (m != 0UL) nzBricks |= 1u << gb;
                    }

                    int baseWord = xBase * planeWords + yBase * wordsPerRow + wz;

                    if (anyGroup == 0UL)
                    {
                        if (wordsPerRow == 1)
                        {
#if NET10_0_OR_GREATER
                            if (Vector256.IsHardwareAccelerated)
                            {
                                Vector256<ulong> vz = Vector256<ulong>.Zero;
                                vz.StoreUnsafe(ref occRef, (nuint)(uint)baseWord);
                                vz.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + planeWords));
                                vz.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + 2 * planeWords));
                                vz.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + 3 * planeWords));
                                continue;
                            }
#endif
                        }
                        for (int lx = 0; lx < 4; lx++)
                        {
                            int xw = baseWord + lx * planeWords;
                            Unsafe.Add(ref occRef, (nuint)(uint)xw) = 0UL;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + wordsPerRow)) = 0UL;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + 2 * wordsPerRow)) = 0UL;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + 3 * wordsPerRow)) = 0UL;
                        }
                        continue;
                    }

                    anySolid = 1UL;

                    if (allFull == ulong.MaxValue)
                    {
                        if (wordsPerRow == 1)
                        {
#if NET10_0_OR_GREATER
                            if (Vector256.IsHardwareAccelerated)
                            {
                                Vector256<ulong> vf = Vector256.Create(ulong.MaxValue);
                                vf.StoreUnsafe(ref occRef, (nuint)(uint)baseWord);
                                vf.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + planeWords));
                                vf.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + 2 * planeWords));
                                vf.StoreUnsafe(ref occRef, (nuint)(uint)(baseWord + 3 * planeWords));
                                continue;
                            }
#endif
                        }
                        for (int lx = 0; lx < 4; lx++)
                        {
                            int xw = baseWord + lx * planeWords;
                            Unsafe.Add(ref occRef, (nuint)(uint)xw) = ulong.MaxValue;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + wordsPerRow)) = ulong.MaxValue;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + 2 * wordsPerRow)) = ulong.MaxValue;
                            Unsafe.Add(ref occRef, (nuint)(uint)(xw + 3 * wordsPerRow)) = ulong.MaxValue;
                        }
                        continue;
                    }

                    for (int lx = 0; lx < 4; lx++)
                    {
                        int lxShift = lx << 4;
                        ulong y0 = 0UL, y1 = 0UL, y2 = 0UL, y3 = 0UL;
                        uint rem = nzBricks;
                        while (rem != 0u)
                        {
                            int gb = Tree64BitOps.TrailingZeroCount(rem);
                            rem &= rem - 1u;
                            ulong p = (bMasks[gb] >> lxShift) & 0xFFFFUL;
                            int sh = gb << 2;
                            y0 |= (p & 0xFUL) << sh;
                            y1 |= ((p >> 4) & 0xFUL) << sh;
                            y2 |= ((p >> 8) & 0xFUL) << sh;
                            y3 |= ((p >> 12) & 0xFUL) << sh;
                        }
                        int xw = baseWord + lx * planeWords;
                        Unsafe.Add(ref occRef, (nuint)(uint)xw) = y0;
                        Unsafe.Add(ref occRef, (nuint)(uint)(xw + wordsPerRow)) = y1;
                        Unsafe.Add(ref occRef, (nuint)(uint)(xw + 2 * wordsPerRow)) = y2;
                        Unsafe.Add(ref occRef, (nuint)(uint)(xw + 3 * wordsPerRow)) = y3;
                    }
                }
            }
        }
        return anySolid != 0UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeBrickNonZeroMask64(ref T brickRef)
    {
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated)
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
                    return 0UL;
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 8) |
                    ((ulong)Vector256.Equals(v2, z).ExtractMostSignificantBits() << 16) |
                    ((ulong)Vector256.Equals(v3, z).ExtractMostSignificantBits() << 24) |
                    ((ulong)Vector256.Equals(v4, z).ExtractMostSignificantBits() << 32) |
                    ((ulong)Vector256.Equals(v5, z).ExtractMostSignificantBits() << 40) |
                    ((ulong)Vector256.Equals(v6, z).ExtractMostSignificantBits() << 48) |
                    ((ulong)Vector256.Equals(v7, z).ExtractMostSignificantBits() << 56);
                return ~zm;
            }
            if (ValueSize == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref brickRef);
                Vector256<byte> v0 = Vector256.LoadUnsafe(ref bRef, 0);
                Vector256<byte> v1 = Vector256.LoadUnsafe(ref bRef, 32);
                Vector256<byte> z = Vector256<byte>.Zero;
                if ((v0 | v1) == z) return 0UL;
                Vector256<byte> e0 = Vector256.Equals(v0, z);
                Vector256<byte> e1 = Vector256.Equals(v1, z);
                if ((e0 | e1) == z) return ulong.MaxValue;
                return ~((ulong)e0.ExtractMostSignificantBits() | ((ulong)e1.ExtractMostSignificantBits() << 32));
            }
            if (ValueSize == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref brickRef);
                Vector256<ushort> v0 = Vector256.LoadUnsafe(ref sRef, 0);
                Vector256<ushort> v1 = Vector256.LoadUnsafe(ref sRef, 16);
                Vector256<ushort> v2 = Vector256.LoadUnsafe(ref sRef, 32);
                Vector256<ushort> v3 = Vector256.LoadUnsafe(ref sRef, 48);
                Vector256<ushort> z = Vector256<ushort>.Zero;
                if (((v0 | v1) | (v2 | v3)) == z) return 0UL;
                Vector256<ushort> e0 = Vector256.Equals(v0, z);
                Vector256<ushort> e1 = Vector256.Equals(v1, z);
                Vector256<ushort> e2 = Vector256.Equals(v2, z);
                Vector256<ushort> e3 = Vector256.Equals(v3, z);
                if (((e0 | e1) | (e2 | e3)) == z) return ulong.MaxValue;
                return ~((ulong)e0.ExtractMostSignificantBits() |
                         ((ulong)e1.ExtractMostSignificantBits() << 16) |
                         ((ulong)e2.ExtractMostSignificantBits() << 32) |
                         ((ulong)e3.ExtractMostSignificantBits() << 48));
            }
        }
#endif
        ulong m = 0UL;
        for (nuint i = 0; i < 64; i++)
            if (!IsZero(in Unsafe.Add(ref brickRef, i))) m |= 1UL << (int)i;
        return m;
    }

    private static bool BuildOccupancyBrick4x4x4(ReadOnlySpan<T> source, int side, int wordsPerRow, Span<ulong> occ)
    {
        return BuildOccupancyBrick4x4x4Slice(
            ref MemoryMarshal.GetReference(source),
            ref MemoryMarshal.GetReference(occ),
            side, wordsPerRow, 0, side >> 2);
    }

    private static SubtreeOutcome BuildShellBrick4x4x4Leaf(
        ref T srcRef,
        ref ulong shRef,
        int x, int y, int z,
        int side, int wordsPerRow,
        int brickIdx,
        ref TopDownScratch scratch)
    {
        ulong mask = ReadBrickMask4x4x4(ref shRef, x, y, z, side, wordsPerRow);
        if (mask == 0UL)
            return SubtreeOutcome.Empty;

        ref T brickRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)(brickIdx << 6));
        int count = Tree64BitOps.PopCount(mask);

#if NET10_0_OR_GREATER
        if (Avx2.IsSupported)
        {
            if (mask == ulong.MaxValue)
            {
                return BuildBrick4x4x4Leaf(ref srcRef, brickIdx, ref scratch);
            }
            if (ValueSize == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref brickRef);
                ref T dst = ref scratch.ReserveValuesWithSlack(count, 8, out uint fv);
                ref uint dRef = ref Unsafe.As<T, uint>(ref dst);
                ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
                nuint o = 0;
                ulong m = mask;
                for (nuint g = 0; m != 0UL; g += 8, m >>= 8)
                {
                    uint m8 = (uint)(m & 0xFFu);
                    if (m8 == 0u) continue;
                    o = CompactVec8UInt32(Vector256.LoadUnsafe(ref uRef, g), m8, ref permRef, ref dRef, o);
                }
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, mask, 0u, fv));
            }
            if (ValueSize == 1)
            {
                ref T dst = ref scratch.ReserveValuesWithSlack(count, 8, out uint fv);
                Compact64BytesAvx2(ref Unsafe.As<T, byte>(ref brickRef), mask, ref Unsafe.As<T, byte>(ref dst));
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, mask, 0u, fv));
            }
            if (ValueSize == 2)
            {
                ref T dst = ref scratch.ReserveValuesWithSlack(count, 8, out uint fv);
                Compact64UInt16Avx2(ref Unsafe.As<T, ushort>(ref brickRef), mask, ref Unsafe.As<T, ushort>(ref dst));
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, mask, 0u, fv));
            }
        }
#endif

        ref T d = ref scratch.ReserveValues(count, out uint firstValIdx);
        nuint outIdx = 0;
        ulong rem = mask;
        T firstVal = default;
        bool allSame = true;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            rem &= rem - 1UL;
            T v = Unsafe.Add(ref brickRef, (nuint)(uint)b);
            if (outIdx == 0) firstVal = v;
            else if (allSame && !AreEqual(in v, in firstVal)) allSame = false;
            Unsafe.Add(ref d, outIdx++) = v;
        }
        if (mask == ulong.MaxValue && allSame)
        {
            scratch.ValueCount -= count;
            return SubtreeOutcome.Uniform(firstVal);
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, mask, 0u, firstValIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildShellBrick4x4x4Node(
        ref T srcRef,
        ref ulong shRef,
        int baseX, int baseY, int baseZ,
        int side, int wordsPerRow,
        int childShift,
        ulong activeMask,
        ref TopDownScratch scratch)
    {
        int brickSide = side >> 2;
        int brickPlane = brickSide * brickSide;
        if (childShift == 0)
        {
            int brickIdx = (baseX >> 2) * brickPlane + (baseY >> 2) * brickSide + (baseZ >> 2);
            return BuildShellBrick4x4x4Leaf(ref srcRef, ref shRef, baseX, baseY, baseZ, side, wordsPerRow, brickIdx, ref scratch);
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        int step = 1 << childShift;
        int nextShift = childShift - 2;
        ulong rem = activeMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;
            int cx = baseX + ((b >> 4) & 3) * step;
            int cy = baseY + ((b >> 2) & 3) * step;
            int cz = baseZ + (b & 3) * step;

            var child = nextShift == 0
                ? BuildShellBrick4x4x4Leaf(ref srcRef, ref shRef, cx, cy, cz, side, wordsPerRow,
                    (cx >> 2) * brickPlane + (cy >> 2) * brickSide + (cz >> 2), ref scratch)
                : BuildShellBrick4x4x4Node(ref srcRef, ref shRef, cx, cy, cz, side, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

            if (child.Kind == SubtreeKind.Node) { subMask |= bit; readyChildren[readyCount++] = child.Node; }
            else if (child.Kind == SubtreeKind.Uniform) { leafMask |= bit; leafValues[b] = child.UniformValue; }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildShellBrick4x4x4Block16(
        ref T srcRef,
        ref ulong shRef,
        int baseX, int baseY, int baseZ,
        int side, int wordsPerRow,
        ulong brickMask,
        ref TopDownScratch scratch)
    {
        if (brickMask == 0UL) return SubtreeOutcome.Empty;
        int brickSide = side >> 2;
        int brickPlane = brickSide * brickSide;

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        ulong rem = brickMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;
            int cx = baseX + ((b >> 4) & 3) * 4;
            int cy = baseY + ((b >> 2) & 3) * 4;
            int cz = baseZ + (b & 3) * 4;
            int brickIdx = (cx >> 2) * brickPlane + (cy >> 2) * brickSide + (cz >> 2);

            var child = BuildShellBrick4x4x4Leaf(ref srcRef, ref shRef, cx, cy, cz, side, wordsPerRow, brickIdx, ref scratch);
            if (child.Kind == SubtreeKind.Node) { subMask |= bit; readyChildren[readyCount++] = child.Node; }
            else if (child.Kind == SubtreeKind.Uniform) { leafMask |= bit; leafValues[b] = child.UniformValue; }
        }

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask, readyChildren.Slice(0, readyCount), leafValues, ref scratch);
    }
}
