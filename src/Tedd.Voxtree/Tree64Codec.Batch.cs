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
    // Phase 2A: Batched Voxel Lookups (GetBatch) — Adaptive Coherent + 4-Way MLP
    // -------------------------------------------------------------------------

    internal static void GetBatchTrusted(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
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

        // Validate all coordinates up front with AVX2 OR-reduction so inner loops stay check-free (JIT-01, SIMD-06).
        nuint uLen = (nuint)(uint)n;
        ValidateCoordsBatch(ref xRef, ref yRef, ref zRef, uLen, uSide);

        if (!BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < n; i++)
            {
                T v = GetTreeTrustedBigEndian(ref dataRef, levels, valuesOffset,
                    Unsafe.Add(ref xRef, (nuint)(uint)i),
                    Unsafe.Add(ref yRef, (nuint)(uint)i),
                    Unsafe.Add(ref zRef, (nuint)(uint)i),
                    out int lod);
                Unsafe.Add(ref dstRef, (nuint)(uint)i) = v;
                if (writeLod) Unsafe.Add(ref lodRef, (nuint)(uint)i) = lod;
            }
            return;
        }

        // Fast 8-pair coherence probe: detect whether adjacent coordinates fall in the same 4x4x4 leaf brick!
        int rootShift = Tree64Codec.RootShift(levels);
        if (n >= 8 && rootShift >= 2)
        {
            int sameCount = 0;
            for (nuint i = 1; i < 8; i++)
            {
                int diff = (Unsafe.Add(ref xRef, i) ^ Unsafe.Add(ref xRef, i - 1))
                         | (Unsafe.Add(ref yRef, i) ^ Unsafe.Add(ref yRef, i - 1))
                         | (Unsafe.Add(ref zRef, i) ^ Unsafe.Add(ref zRef, i - 1));
                if ((diff & ~3) == 0)
                    sameCount++;
            }

            if (sameCount >= 3)
            {
#if NET10_0_OR_GREATER
                if (!writeLod && Sse41.IsSupported)
                {
                    ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
                    GetTreeBatchCoherentSimd4V1(ref dataRef, rootShift, ref valBase,
                        ref xRef, ref yRef, ref zRef, ref dstRef, uLen);
                    return;
                }
#endif
                if (writeLod)
                    GetTreeBatchCoherent<WriteLodPolicy>(ref dataRef, rootShift, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                else
                    GetTreeBatchCoherent<NoLodPolicy>(ref dataRef, rootShift, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                return;
            }

            if (n >= 16)
            {
                if (writeLod)
                    GetTreeBatchInterleaved4<WriteLodPolicy>(ref dataRef, rootShift, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                else
                    GetTreeBatchInterleaved4<NoLodPolicy>(ref dataRef, rootShift, valuesOffset,
                        ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen);
                return;
            }
        }

        GetTreeBatchScalar(ref dataRef, rootShift, valuesOffset,
            ref xRef, ref yRef, ref zRef, ref dstRef, ref lodRef, uLen, writeLod);
    }

    internal interface ILodWritePolicy
    {
        void Write(ref int lodRef, nuint index, int lod);
    }

    internal readonly struct NoLodPolicy : ILodWritePolicy
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(ref int lodRef, nuint index, int lod) { }
    }

    internal readonly struct WriteLodPolicy : ILodWritePolicy
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(ref int lodRef, nuint index, int lod) =>
            Unsafe.Add(ref lodRef, index) = lod;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateCoordsBatch(ref int xRef, ref int yRef, ref int zRef, nuint uLen, uint uSide)
    {
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated && uLen >= 8)
        {
            ref uint uxRef = ref Unsafe.As<int, uint>(ref xRef);
            ref uint uyRef = ref Unsafe.As<int, uint>(ref yRef);
            ref uint uzRef = ref Unsafe.As<int, uint>(ref zRef);
            Vector256<uint> vOr = Vector256<uint>.Zero;
            nuint i = 0;
            nuint last = uLen - 8;
            for (; i < last; i += 8)
            {
                vOr |= Vector256.LoadUnsafe(ref uxRef, i)
                     | Vector256.LoadUnsafe(ref uyRef, i)
                     | Vector256.LoadUnsafe(ref uzRef, i);
            }
            vOr |= Vector256.LoadUnsafe(ref uxRef, last)
                 | Vector256.LoadUnsafe(ref uyRef, last)
                 | Vector256.LoadUnsafe(ref uzRef, last);
            Vector128<uint> v128 = vOr.GetLower() | vOr.GetUpper();
            ulong v64 = v128.AsUInt64().GetElement(0) | v128.AsUInt64().GetElement(1);
            if (((uint)v64 | (uint)(v64 >> 32)) >= uSide)
                Tree64ThrowHelper.ThrowCoordsOutOfRange();
            return;
        }
#endif
        uint orAll = 0u;
        for (nuint i = 0; i < uLen; i++)
            orAll |= (uint)Unsafe.Add(ref xRef, i) | (uint)Unsafe.Add(ref yRef, i) | (uint)Unsafe.Add(ref zRef, i);
        if (orAll >= uSide)
            Tree64ThrowHelper.ThrowCoordsOutOfRange();
    }

    internal struct CoherentBrickMissState
    {
        public ulong LeafMask;
        public uint FirstVal;
        public int Lod;
        public T UniformVal;
        public uint CoarseMask;
        public uint CoarseX, CoarseY, CoarseZ;
        public int CoarseShift;
        public T CoarseVal;
        public uint ParentKeyPlus1;
        public ulong ParentChildMask;
        public ulong ParentLeafMask;
        public uint ParentFirstChild;
        public uint ParentFirstVal;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetBatchNonTreeTrusted(
        ref byte dataRef,
        int levels,
        uint uSide,
        Tree64StorageKind kind,
        uint valuesOffset,
        ref int xRef,
        ref int yRef,
        ref int zRef,
        Span<T> destination,
        Span<int> lodLevels,
        int n,
        bool writeLod)
    {
        nuint uLen = (nuint)(uint)n;
        ValidateCoordsBatch(ref xRef, ref yRef, ref zRef, uLen, uSide);

        if (kind == Tree64StorageKind.Empty)
        {
            destination.Slice(0, n).Clear();
            if (writeLod) lodLevels.Slice(0, n).Fill(levels);
            return;
        }
        if (kind == Tree64StorageKind.Uniform)
        {
            T uVal = ReadValueUnchecked(ref dataRef, valuesOffset, 0);
            destination.Slice(0, n).Fill(uVal);
            if (writeLod) lodLevels.Slice(0, n).Fill(levels);
            return;
        }

        // Dense linear XYZ
        int side = (int)uSide;
        ref T dstRef = ref MemoryMarshal.GetReference(destination);
        int dummyLod = 0;
        ref int lodRef = ref (writeLod ? ref MemoryMarshal.GetReference(lodLevels) : ref dummyLod);
        for (nuint i = 0; i < uLen; i++)
        {
            int x = Unsafe.Add(ref xRef, i);
            int y = Unsafe.Add(ref yRef, i);
            int z = Unsafe.Add(ref zRef, i);
            uint idx = (uint)((x * side + y) * side + z);
            Unsafe.Add(ref dstRef, i) = ReadValueUnchecked(ref dataRef, valuesOffset, idx);
            if (writeLod) Unsafe.Add(ref lodRef, i) = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUniform4(ref T dstRef, nuint index, T val)
    {
#if NET10_0_OR_GREATER
        if (ValueSize == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128.Create(Unsafe.As<T, uint>(ref val)).StoreUnsafe(ref Unsafe.As<T, uint>(ref dstRef), index);
            return;
        }
        if (ValueSize == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256.Create(Unsafe.As<T, ulong>(ref val)).StoreUnsafe(ref Unsafe.As<T, ulong>(ref dstRef), index);
            return;
        }
#endif
        if (ValueSize == 1)
        {
            uint packed = Unsafe.As<T, byte>(ref val) * 0x01010101u;
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, index)), packed);
            return;
        }
        if (ValueSize == 2)
        {
            ulong packed = Unsafe.As<T, ushort>(ref val) * 0x0001000100010001UL;
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, index)), packed);
            return;
        }
        Unsafe.Add(ref dstRef, index) = val;
        Unsafe.Add(ref dstRef, index + 1) = val;
        Unsafe.Add(ref dstRef, index + 2) = val;
        Unsafe.Add(ref dstRef, index + 3) = val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyContiguous4(ref T srcRef, nuint srcIdx, ref T dstRef, nuint dstIdx)
    {
#if NET10_0_OR_GREATER
        if (ValueSize == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128.LoadUnsafe(ref Unsafe.As<T, uint>(ref srcRef), srcIdx)
                .StoreUnsafe(ref Unsafe.As<T, uint>(ref dstRef), dstIdx);
            return;
        }
        if (ValueSize == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256.LoadUnsafe(ref Unsafe.As<T, ulong>(ref srcRef), srcIdx)
                .StoreUnsafe(ref Unsafe.As<T, ulong>(ref dstRef), dstIdx);
            return;
        }
#endif
        if (ValueSize == 1)
        {
            uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref srcRef, srcIdx)));
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, dstIdx)), v);
            return;
        }
        if (ValueSize == 2)
        {
            ulong v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref srcRef, srcIdx)));
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, dstIdx)), v);
            return;
        }
        Unsafe.Add(ref dstRef, dstIdx) = Unsafe.Add(ref srcRef, srcIdx);
        Unsafe.Add(ref dstRef, dstIdx + 1) = Unsafe.Add(ref srcRef, srcIdx + 1);
        Unsafe.Add(ref dstRef, dstIdx + 2) = Unsafe.Add(ref srcRef, srcIdx + 2);
        Unsafe.Add(ref dstRef, dstIdx + 3) = Unsafe.Add(ref srcRef, srcIdx + 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WritePartialNibble4(ref T cachedVals, nuint rank, uint nib, ref T dstRef, nuint dstIdx)
    {
        // 100% branchless, bounds-safe partial nibble expansion (nib in 1..14 -> cachedVals[rank] guaranteed in bounds, JIT-13).
        uint m0 = nib & 1u;
        uint m1 = (nib >> 1) & 1u;
        uint m2 = (nib >> 2) & 1u;
        uint m3 = (nib >> 3) & 1u;
        uint s1 = m0;
        uint s2 = s1 + m1;
        uint s3 = s2 + m2;
        uint mask0 = 0u - m0;
        uint mask1 = 0u - m1;
        uint mask2 = 0u - m2;
        uint mask3 = 0u - m3;
        nuint idx1 = rank + (nuint)(s1 & mask1);
        nuint idx2 = rank + (nuint)(s2 & mask2);
        nuint idx3 = rank + (nuint)(s3 & mask3);
        if (ValueSize == 4)
        {
            ref uint srcU = ref Unsafe.As<T, uint>(ref cachedVals);
            ref uint dstU = ref Unsafe.As<T, uint>(ref dstRef);
            Unsafe.Add(ref dstU, dstIdx)     = Unsafe.Add(ref srcU, rank) & mask0;
            Unsafe.Add(ref dstU, dstIdx + 1) = Unsafe.Add(ref srcU, idx1) & mask1;
            Unsafe.Add(ref dstU, dstIdx + 2) = Unsafe.Add(ref srcU, idx2) & mask2;
            Unsafe.Add(ref dstU, dstIdx + 3) = Unsafe.Add(ref srcU, idx3) & mask3;
            return;
        }
        if (ValueSize == 1)
        {
            ref byte srcB = ref Unsafe.As<T, byte>(ref cachedVals);
            ref byte dstB = ref Unsafe.As<T, byte>(ref dstRef);
            Unsafe.Add(ref dstB, dstIdx)     = (byte)(Unsafe.Add(ref srcB, rank) & mask0);
            Unsafe.Add(ref dstB, dstIdx + 1) = (byte)(Unsafe.Add(ref srcB, idx1) & mask1);
            Unsafe.Add(ref dstB, dstIdx + 2) = (byte)(Unsafe.Add(ref srcB, idx2) & mask2);
            Unsafe.Add(ref dstB, dstIdx + 3) = (byte)(Unsafe.Add(ref srcB, idx3) & mask3);
            return;
        }
        if (ValueSize == 2)
        {
            ref ushort srcS = ref Unsafe.As<T, ushort>(ref cachedVals);
            ref ushort dstS = ref Unsafe.As<T, ushort>(ref dstRef);
            Unsafe.Add(ref dstS, dstIdx)     = (ushort)(Unsafe.Add(ref srcS, rank) & mask0);
            Unsafe.Add(ref dstS, dstIdx + 1) = (ushort)(Unsafe.Add(ref srcS, idx1) & mask1);
            Unsafe.Add(ref dstS, dstIdx + 2) = (ushort)(Unsafe.Add(ref srcS, idx2) & mask2);
            Unsafe.Add(ref dstS, dstIdx + 3) = (ushort)(Unsafe.Add(ref srcS, idx3) & mask3);
            return;
        }
        if (ValueSize == 8)
        {
            ref ulong srcL = ref Unsafe.As<T, ulong>(ref cachedVals);
            ref ulong dstL = ref Unsafe.As<T, ulong>(ref dstRef);
            Unsafe.Add(ref dstL, dstIdx)     = Unsafe.Add(ref srcL, rank) & (0UL - m0);
            Unsafe.Add(ref dstL, dstIdx + 1) = Unsafe.Add(ref srcL, idx1) & (0UL - m1);
            Unsafe.Add(ref dstL, dstIdx + 2) = Unsafe.Add(ref srcL, idx2) & (0UL - m2);
            Unsafe.Add(ref dstL, dstIdx + 3) = Unsafe.Add(ref srcL, idx3) & (0UL - m3);
            return;
        }
        Unsafe.Add(ref dstRef, dstIdx)     = m0 != 0u ? Unsafe.Add(ref cachedVals, rank) : default;
        Unsafe.Add(ref dstRef, dstIdx + 1) = m1 != 0u ? Unsafe.Add(ref cachedVals, idx1) : default;
        Unsafe.Add(ref dstRef, dstIdx + 2) = m2 != 0u ? Unsafe.Add(ref cachedVals, idx2) : default;
        Unsafe.Add(ref dstRef, dstIdx + 3) = m3 != 0u ? Unsafe.Add(ref cachedVals, idx3) : default;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void WriteLeaf4NonSeq(
        ref T cachedVals, ulong cachedMask,
        ref uint uxRef, ref uint uyRef, ref uint uzRef,
        ref T dstRef, nuint dstIdx)
    {
        Vector128<uint> vThree = Vector128.Create(3u);
        Vector128<uint> vx = Vector128.LoadUnsafe(ref uxRef, dstIdx);
        Vector128<uint> vy = Vector128.LoadUnsafe(ref uyRef, dstIdx);
        Vector128<uint> vz = Vector128.LoadUnsafe(ref uzRef, dstIdx);
        Vector128<uint> vLb = Sse2.ShiftLeftLogical(vx & vThree, 4) | Sse2.ShiftLeftLogical(vy & vThree, 2) | (vz & vThree);
        uint lb0 = vLb.GetElement(0), lb1 = vLb.GetElement(1), lb2 = vLb.GetElement(2), lb3 = vLb.GetElement(3);
        if (cachedMask == ulong.MaxValue)
        {
            Unsafe.Add(ref dstRef, dstIdx)     = Unsafe.Add(ref cachedVals, (nuint)lb0);
            Unsafe.Add(ref dstRef, dstIdx + 1) = Unsafe.Add(ref cachedVals, (nuint)lb1);
            Unsafe.Add(ref dstRef, dstIdx + 2) = Unsafe.Add(ref cachedVals, (nuint)lb2);
            Unsafe.Add(ref dstRef, dstIdx + 3) = Unsafe.Add(ref cachedVals, (nuint)lb3);
        }
        else
        {
            Unsafe.Add(ref dstRef, dstIdx)     = (cachedMask & (1UL << (int)lb0)) != 0UL ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, (int)lb0)) : default;
            Unsafe.Add(ref dstRef, dstIdx + 1) = (cachedMask & (1UL << (int)lb1)) != 0UL ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, (int)lb1)) : default;
            Unsafe.Add(ref dstRef, dstIdx + 2) = (cachedMask & (1UL << (int)lb2)) != 0UL ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, (int)lb2)) : default;
            Unsafe.Add(ref dstRef, dstIdx + 3) = (cachedMask & (1UL << (int)lb3)) != 0UL ? Unsafe.Add(ref cachedVals, (nuint)(uint)Tree64BitOps.PopCountPrefix(cachedMask, (int)lb3)) : default;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchCoherentSimd4V1(
        ref byte dataRef,
        int rootShift,
        ref T valBase,
        ref int xRef,
        ref int yRef,
        ref int zRef,
        ref T dstRef,
        nuint len)
    {
        // Compact, zero-spill 4-wide SIMD coherent fast path (SIMD-06/SIMD-14/JIT-03b/JIT-13):
        // Dedicated method keeps Tier 1 compact and avoids Vector128 address-exposure (lvAddrExposed)!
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
                ResolveCoherentBrickV1(ref dataRef, ref valBase, rootShift, x0, y0, z0, ref miss);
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
            GetTreeBatchCoherent<NoLodPolicy>(ref dataRef, rootShift, valuesOffset,
                ref Unsafe.Add(ref xRef, i), ref Unsafe.Add(ref yRef, i), ref Unsafe.Add(ref zRef, i),
                ref Unsafe.Add(ref dstRef, i), ref dummyLod, len - i);
        }
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchCoherent<TLod>(
        ref byte dataRef,
        int rootShift,
        uint valuesOffset,
        ref int xRef,
        ref int yRef,
        ref int zRef,
        ref T dstRef,
        ref int lodRef,
        nuint len)
        where TLod : struct, ILodWritePolicy
    {
        // Zero-spill register-resident coherent brick fast path (JIT-03b/JIT-05/JIT-11):
        // All 4x4x4 brick states (full leaf, sparse leaf, empty, uniform, coarse LOD) hit ONE packed brickKey check!
        // Cold misses and coarse-subcube checks are outlined to ResolveCoherentMissV1 with zero lvAddrExposed hot locals.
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

            T v = ResolveCoherentMissV1(ref dataRef, ref valBase, rootShift, ux, uy, uz, ref miss);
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
    private static void ResolveCoherentBrickV1(
        ref byte dataRef,
        ref T valBase,
        int rootShift,
        uint ux,
        uint uy,
        uint uz,
        ref CoherentBrickMissState miss)
    {
        // Fast path 1: sibling 4x4x4 brick inside the cached shift==2 (16^3) parent node (ALG-06/MEM-08).
        uint pKeyPlus1 = (((ux >> 4) << 16) | ((uy >> 4) << 8) | (uz >> 4)) + 1u;
        if (miss.ParentKeyPlus1 == pKeyPlus1)
        {
            int b2 = (int)((((ux >> 2) & 3u) << 4) | (((uy >> 2) & 3u) << 2) | ((uz >> 2) & 3u));
            ulong bit2 = 1UL << b2;
            if ((miss.ParentChildMask & bit2) != 0UL)
            {
                uint childIdx = miss.ParentFirstChild + (uint)Tree64BitOps.PopCountPrefix(miss.ParentChildMask, b2);
                ref byte leafRef = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)childIdx * Tree64Node.ByteSize);
                miss.LeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref leafRef, 8));
                miss.FirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref leafRef, 20));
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

        nuint nodeByteOffset = Tree64Codec.HeaderSize;
        int s = rootShift;
        while (true)
        {
            ref byte nodeRef = ref Unsafe.Add(ref dataRef, nodeByteOffset);
            ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nodeRef);
            int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
            ulong bit = 1UL << b;

            if (s == 2)
            {
                miss.ParentKeyPlus1 = pKeyPlus1;
                miss.ParentChildMask = childMask;
                miss.ParentLeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nodeRef, 8));
                miss.ParentFirstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 16));
                miss.ParentFirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 20));
            }

            if ((childMask & bit) != 0UL)
            {
                uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 16));
                uint childIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                nodeByteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)childIdx * Tree64Node.ByteSize;
                s -= 2;
                if (s == 0)
                {
                    ref byte leafRef = ref Unsafe.Add(ref dataRef, nodeByteOffset);
                    miss.LeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref leafRef, 8));
                    miss.FirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref leafRef, 20));
                    miss.UniformVal = default;
                    miss.Lod = 0;
                    return;
                }
                continue;
            }

            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nodeRef, 8));
            uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 20));
            T result = (leafMask & bit) != 0UL
                ? Unsafe.Add(ref valBase, (nuint)(firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)))
                : default;

            miss.LeafMask = 0UL;
            miss.UniformVal = result;
            miss.Lod = s;
            miss.CoarseShift = s;
            miss.CoarseMask = ~((1u << s) - 1u);
            miss.CoarseX = ux; miss.CoarseY = uy; miss.CoarseZ = uz;
            miss.CoarseVal = result;
            return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T ResolveCoherentMissV1(
        ref byte dataRef,
        ref T valBase,
        int rootShift,
        uint ux,
        uint uy,
        uint uz,
        ref CoherentBrickMissState miss)
    {
        ResolveCoherentBrickV1(ref dataRef, ref valBase, rootShift, ux, uy, uz, ref miss);
        if (miss.LeafMask == 0UL)
            return miss.UniformVal;
        int lb = (int)(((ux & 3u) << 4) | ((uy & 3u) << 2) | (uz & 3u));
        return (miss.LeafMask & (1UL << lb)) != 0UL
            ? Unsafe.Add(ref valBase, (nuint)(miss.FirstVal + (uint)Tree64BitOps.PopCountPrefix(miss.LeafMask, lb)))
            : default;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GetTreeBatchInterleaved4<TLod>(
        ref byte dataRef,
        int rootShift,
        uint valuesOffset,
        ref int xRef,
        ref int yRef,
        ref int zRef,
        ref T dstRef,
        ref int lodRef,
        nuint len)
        where TLod : struct, ILodWritePolicy
    {
        // Keep root node masks & base indices in registers for the entire batch (0 root memory loads!).
        ref byte rootRef = ref Unsafe.Add(ref dataRef, Tree64Codec.HeaderSize);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ulong rootChildMask = Unsafe.ReadUnaligned<ulong>(ref rootRef);
        ulong rootLeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rootRef, 8));
        uint rootFirstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rootRef, 16));
        uint rootFirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rootRef, 20));
        TLod lodWriter = default;

        nuint i = 0;
        nuint limit4 = len & ~(nuint)3;

        // True lockstep 4-way interleaved descent across tree levels: all 4 lanes issue their L2/L3 loads
        // at each tree depth concurrently for 4x Memory-Level Parallelism (JIT-09 / MEM-14)!
        for (; i < limit4; i += 4)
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
            T v0 = default, v1 = default, v2 = default, v3 = default;
            int lod0 = rootShift, lod1 = rootShift, lod2 = rootShift, lod3 = rootShift;

            if ((rootChildMask & (1UL << b0)) != 0UL)
                off0 = (nuint)Tree64Codec.HeaderSize + (nuint)(rootFirstChild + (uint)Tree64BitOps.PopCountPrefix(rootChildMask, b0)) * Tree64Node.ByteSize;
            else
                v0 = ResolveRootLeafFast(ref valBase, rootLeafMask, rootFirstVal, b0);

            if ((rootChildMask & (1UL << b1)) != 0UL)
                off1 = (nuint)Tree64Codec.HeaderSize + (nuint)(rootFirstChild + (uint)Tree64BitOps.PopCountPrefix(rootChildMask, b1)) * Tree64Node.ByteSize;
            else
                v1 = ResolveRootLeafFast(ref valBase, rootLeafMask, rootFirstVal, b1);

            if ((rootChildMask & (1UL << b2)) != 0UL)
                off2 = (nuint)Tree64Codec.HeaderSize + (nuint)(rootFirstChild + (uint)Tree64BitOps.PopCountPrefix(rootChildMask, b2)) * Tree64Node.ByteSize;
            else
                v2 = ResolveRootLeafFast(ref valBase, rootLeafMask, rootFirstVal, b2);

            if ((rootChildMask & (1UL << b3)) != 0UL)
                off3 = (nuint)Tree64Codec.HeaderSize + (nuint)(rootFirstChild + (uint)Tree64BitOps.PopCountPrefix(rootChildMask, b3)) * Tree64Node.ByteSize;
            else
                v3 = ResolveRootLeafFast(ref valBase, rootLeafMask, rootFirstVal, b3);

            int s = rootShift - 2;
            while ((off0 | off1 | off2 | off3) != 0)
            {
                if (off0 != 0) StepOneLevelFast(ref dataRef, ref valBase, ref off0, s, x0, y0, z0, ref v0, ref lod0);
                if (off1 != 0) StepOneLevelFast(ref dataRef, ref valBase, ref off1, s, x1, y1, z1, ref v1, ref lod1);
                if (off2 != 0) StepOneLevelFast(ref dataRef, ref valBase, ref off2, s, x2, y2, z2, ref v2, ref lod2);
                if (off3 != 0) StepOneLevelFast(ref dataRef, ref valBase, ref off3, s, x3, y3, z3, ref v3, ref lod3);
                s -= 2;
            }

            Unsafe.Add(ref dstRef, i) = v0;
            Unsafe.Add(ref dstRef, i + 1) = v1;
            Unsafe.Add(ref dstRef, i + 2) = v2;
            Unsafe.Add(ref dstRef, i + 3) = v3;
            lodWriter.Write(ref lodRef, i, lod0);
            lodWriter.Write(ref lodRef, i + 1, lod1);
            lodWriter.Write(ref lodRef, i + 2, lod2);
            lodWriter.Write(ref lodRef, i + 3, lod3);
        }

        for (; i < len; i++)
        {
            uint ux = (uint)Unsafe.Add(ref xRef, i);
            uint uy = (uint)Unsafe.Add(ref yRef, i);
            uint uz = (uint)Unsafe.Add(ref zRef, i);
            int b = (int)((((ux >> rootShift) & 3u) << 4) | (((uy >> rootShift) & 3u) << 2) | ((uz >> rootShift) & 3u));
            int lod = rootShift;
            T v = (rootChildMask & (1UL << b)) != 0UL
                ? DescendFromNode(ref dataRef,
                    (nuint)Tree64Codec.HeaderSize + (nuint)(rootFirstChild + (uint)Tree64BitOps.PopCountPrefix(rootChildMask, b)) * Tree64Node.ByteSize,
                    rootShift - 2, valuesOffset, ux, uy, uz, out lod)
                : ResolveRootLeafFast(ref valBase, rootLeafMask, rootFirstVal, b);
            Unsafe.Add(ref dstRef, i) = v;
            lodWriter.Write(ref lodRef, i, lod);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepOneLevelFast(
        ref byte dataRef,
        ref T valBase,
        ref nuint nodeByteOffset,
        int s,
        uint ux,
        uint uy,
        uint uz,
        ref T result,
        ref int lodLevel)
    {
        ref byte nodeRef = ref Unsafe.Add(ref dataRef, nodeByteOffset);
        ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nodeRef);
        int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
        ulong bit = 1UL << b;

        if ((childMask & bit) != 0UL)
        {
            uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 16));
            uint childIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
            nodeByteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)childIdx * Tree64Node.ByteSize;
            return;
        }

        nodeByteOffset = 0;
        lodLevel = s;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nodeRef, 8));
        if ((leafMask & bit) != 0UL)
        {
            uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 20));
            result = Unsafe.Add(ref valBase, (nuint)(firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T ResolveRootLeafFast(ref T valBase, ulong leafMask, uint firstVal, int b) =>
        (leafMask & (1UL << b)) != 0UL
            ? Unsafe.Add(ref valBase, (nuint)(firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)))
            : default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T DescendFromNode(
        ref byte dataRef,
        nuint nodeByteOffset,
        int s,
        uint valuesOffset,
        uint ux,
        uint uy,
        uint uz,
        out int lodLevel)
    {
        while (true)
        {
            ref byte nodeRef = ref Unsafe.Add(ref dataRef, nodeByteOffset);
            ulong childMask = Unsafe.ReadUnaligned<ulong>(ref nodeRef);
            int b = (int)((((ux >> s) & 3u) << 4) | (((uy >> s) & 3u) << 2) | ((uz >> s) & 3u));
            ulong bit = 1UL << b;

            if ((childMask & bit) != 0UL)
            {
                uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 16));
                uint childIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                nodeByteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)childIdx * Tree64Node.ByteSize;
                s -= 2;
                continue;
            }

            lodLevel = s;
            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nodeRef, 8));
            if ((leafMask & bit) != 0UL)
            {
                uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, 20));
                return ReadValueUnchecked(ref dataRef, valuesOffset, firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b));
            }
            return default;
        }
    }

    private static void GetTreeBatchScalar(
        ref byte dataRef,
        int rootShift,
        uint valuesOffset,
        ref int xRef,
        ref int yRef,
        ref int zRef,
        ref T dstRef,
        ref int lodRef,
        nuint len,
        bool writeLod)
    {
        for (nuint i = 0; i < len; i++)
        {
            T v = DescendFromNode(ref dataRef, Tree64Codec.HeaderSize, rootShift, valuesOffset,
                (uint)Unsafe.Add(ref xRef, i),
                (uint)Unsafe.Add(ref yRef, i),
                (uint)Unsafe.Add(ref zRef, i),
                out int lod);
            Unsafe.Add(ref dstRef, i) = v;
            if (writeLod) Unsafe.Add(ref lodRef, i) = lod;
        }
    }

    // -------------------------------------------------------------------------
    // Phase 2B: Axis-Aligned Sub-Box Extraction (CopyRegion)
    // -------------------------------------------------------------------------

    internal static unsafe void CopyRegionTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        int minX, int minY, int minZ,
        int sizeX, int sizeY, int sizeZ,
        Span<T> destination)
    {
        int side = 1 << levels;
        if (sizeX < 0 || sizeY < 0 || sizeZ < 0)
            throw new ArgumentOutOfRangeException(nameof(sizeX), "Region sizes must be non-negative.");
        if ((uint)minX > (uint)side || (uint)minY > (uint)side || (uint)minZ > (uint)side ||
            (long)minX + sizeX > side || (long)minY + sizeY > side || (long)minZ + sizeZ > side)
            throw new ArgumentOutOfRangeException(nameof(minX), "Region bounds lie outside the volume.");

        long totalLong = (long)sizeX * sizeY * sizeZ;
        if (totalLong > destination.Length)
            throw new ArgumentException("Destination span is too small for the requested region.", nameof(destination));
        int total = (int)totalLong;
        if (total == 0)
            return;

        // Fast full-volume delegation to vectorized CopyToFast!
        if (minX == 0 && minY == 0 && minZ == 0 && sizeX == side && sizeY == side && sizeZ == side && levels <= 9)
        {
            CopyToFast(data, levels, kind, valuesOffset, destination, DenseVoxelLayout.Linear);
            return;
        }

        if (kind == Tree64StorageKind.Empty)
        {
            destination.Slice(0, total).Clear();
            return;
        }

        ref byte dataRef = ref MemoryMarshal.GetReference(data);
        if (kind == Tree64StorageKind.Uniform)
        {
            destination.Slice(0, total).Fill(ReadValueUnchecked(ref dataRef, valuesOffset, 0));
            return;
        }

        if (kind == Tree64StorageKind.Dense)
        {
            int dstPlane = sizeY * sizeZ;
            int srcPlane = side * side;
            if (BitConverter.IsLittleEndian || ValueSize == 1)
            {
                var srcVals = MemoryMarshal.Cast<byte, T>(data.Slice((int)valuesOffset, side * side * side * ValueSize));
                for (int dx = 0; dx < sizeX; dx++)
                {
                    int srcBaseX = (minX + dx) * srcPlane;
                    int dstBaseX = dx * dstPlane;
                    for (int dy = 0; dy < sizeY; dy++)
                    {
                        srcVals.Slice(srcBaseX + (minY + dy) * side + minZ, sizeZ)
                            .CopyTo(destination.Slice(dstBaseX + dy * sizeZ, sizeZ));
                    }
                }
            }
            else
            {
                for (int dx = 0; dx < sizeX; dx++)
                for (int dy = 0; dy < sizeY; dy++)
                {
                    int srcRow = ((minX + dx) * side + (minY + dy)) * side + minZ;
                    int dstRow = (dx * sizeY + dy) * sizeZ;
                    for (int dz = 0; dz < sizeZ; dz++)
                        destination[dstRow + dz] = ReadValueUnchecked(ref dataRef, valuesOffset, (uint)(srcRow + dz));
                }
            }
            return;
        }

        if (BitConverter.IsLittleEndian || ValueSize == 1)
        {
            nuint totalValElems = (nuint)((data.Length - (int)valuesOffset) / ValueSize);
            nuint safeExpandEnd = totalValElems > 70 ? totalValElems - 70 : 0;
            fixed (byte* dataPtr = data)
            fixed (T* dstPtr = destination)
            {
                var ctx = new CopyRegionCtx(
                    dataPtr,
                    (T*)(dataPtr + valuesOffset),
                    dstPtr,
                    safeExpandEnd,
                    minX, minY, minZ,
                    minX + sizeX, minY + sizeY, minZ + sizeZ,
                    sizeY, sizeZ);

                int rootShift = Tree64Codec.RootShift(levels);
                if (rootShift == 0)
                    CopyRegionLeaf4(in ctx, 0u, 0, 0, 0);
                else
                    CopyRegionInternal(in ctx, 0u, 0, 0, 0, rootShift);
            }
            return;
        }

        // Big-endian fallback
        for (int dx = 0; dx < sizeX; dx++)
        for (int dy = 0; dy < sizeY; dy++)
        for (int dz = 0; dz < sizeZ; dz++)
            destination[(dx * sizeY + dy) * sizeZ + dz] = GetTreeTrustedBigEndian(
                ref dataRef, levels, valuesOffset, minX + dx, minY + dy, minZ + dz, out _);
    }

    private readonly unsafe struct CopyRegionCtx
    {
        public readonly byte* DataPtr;
        public readonly T* ValBase;
        public readonly T* DstPtr;
        public readonly nuint SafeExpandEnd;
        public readonly int MinX, MinY, MinZ;
        public readonly int MaxX, MaxY, MaxZ;
        public readonly int SizeY, SizeZ, DstPlane;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public CopyRegionCtx(
            byte* dataPtr, T* valBase, T* dstPtr, nuint safeExpandEnd,
            int minX, int minY, int minZ,
            int maxX, int maxY, int maxZ,
            int sizeY, int sizeZ)
        {
            DataPtr = dataPtr;
            ValBase = valBase;
            DstPtr = dstPtr;
            SafeExpandEnd = safeExpandEnd;
            MinX = minX; MinY = minY; MinZ = minZ;
            MaxX = maxX; MaxY = maxY; MaxZ = maxZ;
            SizeY = sizeY; SizeZ = sizeZ;
            DstPlane = sizeY * sizeZ;
        }
    }

    private static unsafe void FillRegionBox(
        in CopyRegionCtx ctx,
        int x0, int y0, int z0,
        int x1, int y1, int z1,
        T value)
    {
        int lenX = x1 - x0;
        int lenY = y1 - y0;
        int lenZ = z1 - z0;
        nuint sizeZ = (nuint)(uint)ctx.SizeZ;
        nuint dstPlane = (nuint)(uint)ctx.DstPlane;
        T* baseDst = ctx.DstPtr
            + (nuint)(uint)(x0 - ctx.MinX) * dstPlane
            + (nuint)(uint)(y0 - ctx.MinY) * sizeZ
            + (nuint)(uint)(z0 - ctx.MinZ);

#if NET10_0_OR_GREATER
        if (ValueSize == 4)
        {
            uint u = Unsafe.As<T, uint>(ref value);
            if (lenZ == 4)
            {
                Vector128<uint> v4 = Vector128.Create(u);
                for (int x = 0; x < lenX; x++, baseDst += dstPlane)
                {
                    T* row = baseDst;
                    for (int y = 0; y < lenY; y++, row += sizeZ)
                        Unsafe.WriteUnaligned(row, v4);
                }
                return;
            }
            if (lenZ == 2)
            {
                ulong u2 = u | ((ulong)u << 32);
                for (int x = 0; x < lenX; x++, baseDst += dstPlane)
                {
                    T* row = baseDst;
                    for (int y = 0; y < lenY; y++, row += sizeZ)
                        Unsafe.WriteUnaligned(row, u2);
                }
                return;
            }
        }
#endif
        if (lenZ >= 4)
        {
            for (int x = 0; x < lenX; x++, baseDst += dstPlane)
            {
                T* row = baseDst;
                for (int y = 0; y < lenY; y++, row += sizeZ)
                    new Span<T>(row, lenZ).Fill(value);
            }
            return;
        }

        for (int x = 0; x < lenX; x++, baseDst += dstPlane)
        {
            T* row = baseDst;
            for (int y = 0; y < lenY; y++, row += sizeZ)
            {
                for (int k = 0; k < lenZ; k++)
                    row[k] = value;
            }
        }
    }

    private static unsafe void CopyRegionLeaf4(
        in CopyRegionCtx ctx,
        uint nodeIdx,
        int nodeX, int nodeY, int nodeZ)
    {
        byte* nodePtr = ctx.DataPtr + Tree64Codec.HeaderSize + (nuint)nodeIdx * Tree64Node.ByteSize;
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(nodePtr + 8);
        uint firstVal = Unsafe.ReadUnaligned<uint>(nodePtr + 20);
        CopyRegionLeaf4Core(in ctx, leafMask, firstVal, nodeX, nodeY, nodeZ);
    }

    private static unsafe void CopyRegionLeaf4Core(
        in CopyRegionCtx ctx,
        ulong leafMask,
        uint firstVal,
        int nodeX, int nodeY, int nodeZ)
    {
        int lx0 = nodeX < ctx.MinX ? ctx.MinX - nodeX : 0;
        int lx1 = nodeX + 4 > ctx.MaxX ? ctx.MaxX - nodeX : 4;
        int ly0 = nodeY < ctx.MinY ? ctx.MinY - nodeY : 0;
        int ly1 = nodeY + 4 > ctx.MaxY ? ctx.MaxY - nodeY : 4;
        int lz0 = nodeZ < ctx.MinZ ? ctx.MinZ - nodeZ : 0;
        int lz1 = nodeZ + 4 > ctx.MaxZ ? ctx.MaxZ - nodeZ : 4;

        if (leafMask == 0UL)
        {
            FillRegionBox(in ctx, nodeX + lx0, nodeY + ly0, nodeZ + lz0, nodeX + lx1, nodeY + ly1, nodeZ + lz1, default);
            return;
        }

        nuint dstPlane = (nuint)(uint)ctx.DstPlane;
        nuint sizeZ = (nuint)(uint)ctx.SizeZ;
        T* baseDst = ctx.DstPtr
            + (nuint)(uint)((nodeX + lx0) - ctx.MinX) * dstPlane
            + (nuint)(uint)((nodeY + ly0) - ctx.MinY) * sizeZ
            + (nuint)(uint)((nodeZ + lz0) - ctx.MinZ);
        T* srcBase = ctx.ValBase + firstVal;

        // Full interior 4x4x4 brick: 0 PopCountPrefix, branchless AVX2 Expand8 or 16B SIMD row copies!
        if (((lx0 | ly0 | lz0) | ((lx1 & ly1 & lz1) ^ 4)) == 0)
        {
            if (leafMask == ulong.MaxValue)
            {
                ref T srcRef = ref Unsafe.AsRef<T>(srcBase);
                nuint si = 0;
                T* bx = baseDst;
                for (int lx = 0; lx < 4; lx++, bx += dstPlane, si += 16)
                {
                    CopyRow4(ref srcRef, si,      ref Unsafe.AsRef<T>(bx), 0);
                    CopyRow4(ref srcRef, si + 4,  ref Unsafe.AsRef<T>(bx + sizeZ), 0);
                    CopyRow4(ref srcRef, si + 8,  ref Unsafe.AsRef<T>(bx + sizeZ * 2), 0);
                    CopyRow4(ref srcRef, si + 12, ref Unsafe.AsRef<T>(bx + sizeZ * 3), 0);
                }
                return;
            }

#if NET10_0_OR_GREATER
            if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported && (nuint)firstVal < ctx.SafeExpandEnd)
            {
                ExpandLeaf4LinearUInt32PartialAvx2(
                    leafMask,
                    ref Unsafe.As<T, uint>(ref Unsafe.AsRef<T>(ctx.ValBase)),
                    (nuint)firstVal,
                    ref Unsafe.As<T, uint>(ref Unsafe.AsRef<T>(baseDst)),
                    0, sizeZ, dstPlane);
                return;
            }
#endif

            ref T srcPartRef = ref Unsafe.AsRef<T>(srcBase);
            nuint vc = 0;
            T* px = baseDst;
            for (int lx = 0; lx < 4; lx++, px += dstPlane, leafMask >>= 16)
            {
                uint pm = (uint)leafMask & 0xFFFFu;
                if (pm == 0u)
                {
                    WriteRow4Zero(ref Unsafe.AsRef<T>(px), 0);
                    WriteRow4Zero(ref Unsafe.AsRef<T>(px + sizeZ), 0);
                    WriteRow4Zero(ref Unsafe.AsRef<T>(px + sizeZ * 2), 0);
                    WriteRow4Zero(ref Unsafe.AsRef<T>(px + sizeZ * 3), 0);
                    continue;
                }
                T* py = px;
                for (int ly = 0; ly < 4; ly++, py += sizeZ, pm >>= 4)
                {
                    uint nib = pm & 0xFu;
                    if (nib == 0u)
                        WriteRow4Zero(ref Unsafe.AsRef<T>(py), 0);
                    else if (nib == 0xFu)
                    {
                        CopyRow4(ref srcPartRef, vc, ref Unsafe.AsRef<T>(py), 0);
                        vc += 4;
                    }
                    else
                    {
                        WritePartialNibble4(ref srcPartRef, vc, nib, ref Unsafe.AsRef<T>(py), 0);
                        vc += (nuint)(uint)Tree64BitOps.PopCount(nib);
                    }
                }
            }
            return;
        }

        // Clipped boundary 4x4x4 brick
        int lenZ = lz1 - lz0;
        if (leafMask == ulong.MaxValue)
        {
            ref T srcRef = ref Unsafe.AsRef<T>(srcBase);
            T* bx = baseDst;
            for (int lx = lx0; lx < lx1; lx++, bx += dstPlane)
            {
                T* row = bx;
                int xBase = (lx << 4) | lz0;
                for (int ly = ly0; ly < ly1; ly++, row += sizeZ)
                {
                    nuint srcOff = (nuint)(uint)(xBase | (ly << 2));
                    if (lenZ == 4)
                        CopyRow4(ref srcRef, srcOff, ref Unsafe.AsRef<T>(row), 0);
                    else if (lenZ == 2 && ValueSize == 4)
                        Unsafe.WriteUnaligned(row, Unsafe.ReadUnaligned<ulong>(srcBase + srcOff));
                    else
                    {
                        T* sr = srcBase + srcOff;
                        for (int k = 0; k < lenZ; k++) row[k] = sr[k];
                    }
                }
            }
            return;
        }

        if (lenZ == 4)
        {
            ref T srcRef = ref Unsafe.AsRef<T>(srcBase);
            T* bx = baseDst;
            for (int lx = lx0; lx < lx1; lx++, bx += dstPlane)
            {
                T* row = bx;
                int xBase = lx << 4;
                for (int ly = ly0; ly < ly1; ly++, row += sizeZ)
                {
                    int baseBit = xBase | (ly << 2);
                    uint nib = (uint)(leafMask >> baseBit) & 0xFu;
                    if (nib == 0u)
                        WriteRow4Zero(ref Unsafe.AsRef<T>(row), 0);
                    else
                    {
                        nuint rank = (nuint)(uint)Tree64BitOps.PopCountPrefix(leafMask, baseBit);
                        if (nib == 0xFu)
                            CopyRow4(ref srcRef, rank, ref Unsafe.AsRef<T>(row), 0);
                        else
                            WritePartialNibble4(ref srcRef, rank, nib, ref Unsafe.AsRef<T>(row), 0);
                    }
                }
            }
            return;
        }

        uint subBitMask = (1u << lenZ) - 1u;
        T* bxSub = baseDst;
        for (int lx = lx0; lx < lx1; lx++, bxSub += dstPlane)
        {
            T* row = bxSub;
            int xBase = (lx << 4) | lz0;
            for (int ly = ly0; ly < ly1; ly++, row += sizeZ)
            {
                int baseBit = xBase | (ly << 2);
                uint subNib = (uint)(leafMask >> baseBit) & subBitMask;
                if (subNib == 0u)
                {
                    if (lenZ == 2 && ValueSize == 4)
                        Unsafe.WriteUnaligned(row, 0UL);
                    else
                        for (int k = 0; k < lenZ; k++) row[k] = default;
                }
                else
                {
                    T* sr = srcBase + (nuint)(uint)Tree64BitOps.PopCountPrefix(leafMask, baseBit);
                    if (subNib == subBitMask)
                    {
                        if (lenZ == 2 && ValueSize == 4)
                            Unsafe.WriteUnaligned(row, Unsafe.ReadUnaligned<ulong>(sr));
                        else
                            for (int k = 0; k < lenZ; k++) row[k] = sr[k];
                    }
                    else
                    {
                        nuint si = 0;
                        for (int k = 0; k < lenZ; k++, subNib >>= 1)
                            row[k] = (subNib & 1u) != 0u ? sr[si++] : default;
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void CopyRegionInternal(
        in CopyRegionCtx ctx,
        uint nodeIdx,
        int nodeX, int nodeY, int nodeZ,
        int childShift)
    {
        byte* nodePtr = ctx.DataPtr + Tree64Codec.HeaderSize + (nuint)nodeIdx * Tree64Node.ByteSize;
        ulong childMask = Unsafe.ReadUnaligned<ulong>(nodePtr);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(nodePtr + 8);
        uint firstChild = Unsafe.ReadUnaligned<uint>(nodePtr + 16);
        uint firstVal = Unsafe.ReadUnaligned<uint>(nodePtr + 20);

        int step = 1 << childShift;
        int cx0 = ctx.MinX > nodeX ? (ctx.MinX - nodeX) >> childShift : 0;
        int cx1 = Math.Min(3, (ctx.MaxX - 1 - nodeX) >> childShift);
        int cy0 = ctx.MinY > nodeY ? (ctx.MinY - nodeY) >> childShift : 0;
        int cy1 = Math.Min(3, (ctx.MaxY - 1 - nodeY) >> childShift);
        int cz0 = ctx.MinZ > nodeZ ? (ctx.MinZ - nodeZ) >> childShift : 0;
        int cz1 = Math.Min(3, (ctx.MaxZ - 1 - nodeZ) >> childShift);

        int nextShift = childShift - 2;

        for (int cx = cx0; cx <= cx1; cx++)
        {
            int sx0 = nodeX + (cx << childShift);
            int rx0 = sx0 >= ctx.MinX ? sx0 : ctx.MinX;
            int rx1 = sx0 + step <= ctx.MaxX ? sx0 + step : ctx.MaxX;
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int sy0 = nodeY + (cy << childShift);
                int ry0 = sy0 >= ctx.MinY ? sy0 : ctx.MinY;
                int ry1 = sy0 + step <= ctx.MaxY ? sy0 + step : ctx.MaxY;
                for (int cz = cz0; cz <= cz1; cz++)
                {
                    int sz0 = nodeZ + (cz << childShift);
                    int b = (cx << 4) | (cy << 2) | cz;
                    ulong bit = 1UL << b;

                    if ((childMask & bit) != 0UL)
                    {
                        uint childNode = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                        if (nextShift == 0)
                            CopyRegionLeaf4(in ctx, childNode, sx0, sy0, sz0);
                        else
                            CopyRegionInternal(in ctx, childNode, sx0, sy0, sz0, nextShift);
                    }
                    else
                    {
                        int rz0 = sz0 >= ctx.MinZ ? sz0 : ctx.MinZ;
                        int rz1 = sz0 + step <= ctx.MaxZ ? sz0 + step : ctx.MaxZ;
                        T fillVal = (leafMask & bit) != 0UL
                            ? ctx.ValBase[firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b)]
                            : default;
                        FillRegionBox(in ctx, rx0, ry0, rz0, rx1, ry1, rz1, fillVal);
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Phase 2C: Batched Raycasting (RaycastBatch AoS & SoA + AVX2 AABB Pre-Cull + Parallel)
    // -------------------------------------------------------------------------

    private unsafe struct RaycastBatchAosState
    {
        public byte* DataPtr;
        public Vector3* Origins;
        public Vector3* Directions;
        public Tree64RayHit<T>* Hits;
        public bool* HitMask;
        public Tree64ParallelFlag* ChunkHits;
        public int Count;
        public int ChunkSize;
        public int Levels;
        public Tree64StorageKind Kind;
        public uint ValuesOffset;
        public float MaxDistance;
    }

    private unsafe struct RaycastBatchSoaState
    {
        public byte* DataPtr;
        public float* Ox;
        public float* Oy;
        public float* Oz;
        public float* Dx;
        public float* Dy;
        public float* Dz;
        public Tree64RayHit<T>* Hits;
        public bool* HitMask;
        public Tree64ParallelFlag* ChunkHits;
        public int Count;
        public int ChunkSize;
        public int Levels;
        public Tree64StorageKind Kind;
        public uint ValuesOffset;
        public float MaxDistance;
    }

    internal static unsafe int RaycastBatchAosTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        ReadOnlySpan<Vector3> origins,
        ReadOnlySpan<Vector3> directions,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        int n = origins.Length;
        if (directions.Length != n)
            throw new ArgumentException("Origins and directions spans must have identical lengths.", nameof(directions));
        if (hits.Length < n)
            throw new ArgumentException("Hits span is smaller than ray count.", nameof(hits));
        if (hitMask.Length < n)
            throw new ArgumentException("HitMask span is smaller than ray count.", nameof(hitMask));
        if (n == 0)
            return 0;

        if (kind == Tree64StorageKind.Empty || maxDistance <= 0f)
        {
            hitMask.Slice(0, n).Clear();
            hits.Slice(0, n).Clear();
            return 0;
        }

        if (n >= 64)
        {
            int chunkCount = Math.Min(32, Math.Max(2, n / 32));
            int dop = VoxelWorkScheduler.ComputeTargetConcurrency(chunkCount, VoxelWorkProfile.ComputeHeavy);
            if (dop > 1)
            {
                int chunkSize = (n + chunkCount - 1) / chunkCount;
                Tree64ParallelFlag* chunkHits = stackalloc Tree64ParallelFlag[32];
                for (int c = 0; c < chunkCount; c++) chunkHits[c].AnySolid = 0;

                fixed (byte* dataPtr = data)
                fixed (Vector3* oPtr = origins)
                fixed (Vector3* dPtr = directions)
                fixed (Tree64RayHit<T>* hPtr = hits)
                fixed (bool* mPtr = hitMask)
                {
                    var state = new RaycastBatchAosState
                    {
                        DataPtr = dataPtr,
                        Origins = oPtr,
                        Directions = dPtr,
                        Hits = hPtr,
                        HitMask = mPtr,
                        ChunkHits = chunkHits,
                        Count = n,
                        ChunkSize = chunkSize,
                        Levels = levels,
                        Kind = kind,
                        ValuesOffset = valuesOffset,
                        MaxDistance = maxDistance
                    };
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(chunkCount, VoxelWorkProfile.ComputeHeavy,
                        &RaycastBatchAosWorker, null, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(chunkCount, VoxelWorkProfile.ComputeHeavy,
                        c => RaycastBatchAosWorker(null, addr, c));
#endif
                }

                int totalHits = 0;
                for (int c = 0; c < chunkCount; c++)
                    totalHits += chunkHits[c].AnySolid;
                return totalHits;
            }
        }

        return RaycastBatchAosSlice(
            ref MemoryMarshal.GetReference(data), levels, kind, valuesOffset,
            ref MemoryMarshal.GetReference(origins), ref MemoryMarshal.GetReference(directions),
            maxDistance, ref MemoryMarshal.GetReference(hits), ref MemoryMarshal.GetReference(hitMask),
            0, n);
    }

    private static unsafe void RaycastBatchAosWorker(object? _, nint stateAddr, int chunkIdx)
    {
        ref readonly var s = ref *(RaycastBatchAosState*)stateAddr;
        int start = chunkIdx * s.ChunkSize;
        if (start >= s.Count) return;
        int end = Math.Min(s.Count, start + s.ChunkSize);
        s.ChunkHits[chunkIdx].AnySolid = RaycastBatchAosSlice(
            ref Unsafe.AsRef<byte>(s.DataPtr), s.Levels, s.Kind, s.ValuesOffset,
            ref Unsafe.AsRef<Vector3>(s.Origins), ref Unsafe.AsRef<Vector3>(s.Directions),
            s.MaxDistance, ref Unsafe.AsRef<Tree64RayHit<T>>(s.Hits), ref Unsafe.AsRef<bool>(s.HitMask),
            start, end);
    }

    private static int RaycastBatchAosSlice(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        ref Vector3 oRef,
        ref Vector3 dRef,
        float maxDistance,
        ref Tree64RayHit<T> hRef,
        ref bool mRef,
        int start,
        int end)
    {
        int hitCount = 0;
        if (kind == Tree64StorageKind.Tree)
        {
            for (int i = start; i < end; i++)
            {
                nuint idx = (nuint)(uint)i;
                bool ok = RaycastTree(ref dataRef, levels, valuesOffset,
                    Unsafe.Add(ref oRef, idx), Unsafe.Add(ref dRef, idx), maxDistance, out var hit);
                Unsafe.Add(ref mRef, idx) = ok;
                Unsafe.Add(ref hRef, idx) = hit;
                if (ok) hitCount++;
            }
        }
        else
        {
            for (int i = start; i < end; i++)
            {
                nuint idx = (nuint)(uint)i;
                bool ok = RaycastNonTree(ref dataRef, levels, kind, valuesOffset,
                    Unsafe.Add(ref oRef, idx), Unsafe.Add(ref dRef, idx), maxDistance, out var hit);
                Unsafe.Add(ref mRef, idx) = ok;
                Unsafe.Add(ref hRef, idx) = hit;
                if (ok) hitCount++;
            }
        }
        return hitCount;
    }

    internal static unsafe int RaycastBatchSoaTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        ReadOnlySpan<float> ox,
        ReadOnlySpan<float> oy,
        ReadOnlySpan<float> oz,
        ReadOnlySpan<float> dx,
        ReadOnlySpan<float> dy,
        ReadOnlySpan<float> dz,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        int n = ox.Length;
        if (oy.Length != n || oz.Length != n || dx.Length != n || dy.Length != n || dz.Length != n)
            throw new ArgumentException("All ray SoA spans must have identical lengths.");
        if (hits.Length < n)
            throw new ArgumentException("Hits span is smaller than ray count.", nameof(hits));
        if (hitMask.Length < n)
            throw new ArgumentException("HitMask span is smaller than ray count.", nameof(hitMask));
        if (n == 0)
            return 0;

        if (kind == Tree64StorageKind.Empty || maxDistance <= 0f)
        {
            hitMask.Slice(0, n).Clear();
            hits.Slice(0, n).Clear();
            return 0;
        }

        if (n >= 64)
        {
            int chunkCount = Math.Min(32, Math.Max(2, n / 32));
            int dop = VoxelWorkScheduler.ComputeTargetConcurrency(chunkCount, VoxelWorkProfile.ComputeHeavy);
            if (dop > 1)
            {
                int chunkSize = ((n + chunkCount - 1) / chunkCount + 7) & ~7; // Align chunks to 8-wide AVX2 packets
                chunkCount = (n + chunkSize - 1) / chunkSize;
                Tree64ParallelFlag* chunkHits = stackalloc Tree64ParallelFlag[32];
                for (int c = 0; c < chunkCount; c++) chunkHits[c].AnySolid = 0;

                fixed (byte* dataPtr = data)
                fixed (float* oxPtr = ox)
                fixed (float* oyPtr = oy)
                fixed (float* ozPtr = oz)
                fixed (float* dxPtr = dx)
                fixed (float* dyPtr = dy)
                fixed (float* dzPtr = dz)
                fixed (Tree64RayHit<T>* hPtr = hits)
                fixed (bool* mPtr = hitMask)
                {
                    var state = new RaycastBatchSoaState
                    {
                        DataPtr = dataPtr,
                        Ox = oxPtr, Oy = oyPtr, Oz = ozPtr,
                        Dx = dxPtr, Dy = dyPtr, Dz = dzPtr,
                        Hits = hPtr, HitMask = mPtr,
                        ChunkHits = chunkHits,
                        Count = n, ChunkSize = chunkSize,
                        Levels = levels, Kind = kind,
                        ValuesOffset = valuesOffset, MaxDistance = maxDistance
                    };
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(chunkCount, VoxelWorkProfile.ComputeHeavy,
                        &RaycastBatchSoaWorker, null, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(chunkCount, VoxelWorkProfile.ComputeHeavy,
                        c => RaycastBatchSoaWorker(null, addr, c));
#endif
                }

                int totalHits = 0;
                for (int c = 0; c < chunkCount; c++)
                    totalHits += chunkHits[c].AnySolid;
                return totalHits;
            }
        }

        return RaycastBatchSoaSlice(
            ref MemoryMarshal.GetReference(data), levels, kind, valuesOffset,
            ref MemoryMarshal.GetReference(ox), ref MemoryMarshal.GetReference(oy), ref MemoryMarshal.GetReference(oz),
            ref MemoryMarshal.GetReference(dx), ref MemoryMarshal.GetReference(dy), ref MemoryMarshal.GetReference(dz),
            maxDistance, ref MemoryMarshal.GetReference(hits), ref MemoryMarshal.GetReference(hitMask),
            0, n);
    }

    private static unsafe void RaycastBatchSoaWorker(object? _, nint stateAddr, int chunkIdx)
    {
        ref readonly var s = ref *(RaycastBatchSoaState*)stateAddr;
        int start = chunkIdx * s.ChunkSize;
        if (start >= s.Count) return;
        int end = Math.Min(s.Count, start + s.ChunkSize);
        s.ChunkHits[chunkIdx].AnySolid = RaycastBatchSoaSlice(
            ref Unsafe.AsRef<byte>(s.DataPtr), s.Levels, s.Kind, s.ValuesOffset,
            ref Unsafe.AsRef<float>(s.Ox), ref Unsafe.AsRef<float>(s.Oy), ref Unsafe.AsRef<float>(s.Oz),
            ref Unsafe.AsRef<float>(s.Dx), ref Unsafe.AsRef<float>(s.Dy), ref Unsafe.AsRef<float>(s.Dz),
            s.MaxDistance, ref Unsafe.AsRef<Tree64RayHit<T>>(s.Hits), ref Unsafe.AsRef<bool>(s.HitMask),
            start, end);
    }

    private static int RaycastBatchSoaSlice(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        ref float oxRef, ref float oyRef, ref float ozRef,
        ref float dxRef, ref float dyRef, ref float dzRef,
        float maxDistance,
        ref Tree64RayHit<T> hRef,
        ref bool mRef,
        int start,
        int end)
    {
        int hitCount = 0;
        int i = start;

#if NET10_0_OR_GREATER
        // 8-wide AVX2 AABB slab pre-cull rejects rays missing [0, side]^3 before entering DDA (SIMD-06/11)!
        if (Avx.IsSupported && end - i >= 8)
        {
            Vector256<float> vZero = Vector256<float>.Zero;
            Vector256<float> vSide = Vector256.Create((float)(1 << levels));
            Vector256<float> vOne = Vector256.Create(1f);
            Vector256<float> vMaxD = Vector256.Create(maxDistance);
            Vector256<float> vEps = Vector256.Create(1e-20f);
            Vector256<float> vNegInf = Vector256.Create(-1e30f);
            Vector256<float> vPosInf = Vector256.Create(float.PositiveInfinity);
            Vector256<float> vSignMask = Vector256.Create(-0.0f);

            int vecEnd = end - 7;
            for (; i < vecEnd; i += 8)
            {
                nuint off = (nuint)(uint)i;
                Vector256<float> vx = Vector256.LoadUnsafe(ref oxRef, off);
                Vector256<float> vy = Vector256.LoadUnsafe(ref oyRef, off);
                Vector256<float> vz = Vector256.LoadUnsafe(ref ozRef, off);
                Vector256<float> rx = Vector256.LoadUnsafe(ref dxRef, off);
                Vector256<float> ry = Vector256.LoadUnsafe(ref dyRef, off);
                Vector256<float> rz = Vector256.LoadUnsafe(ref dzRef, off);

                Vector256<float> ax = Avx.AndNot(vSignMask, rx);
                Vector256<float> ay = Avx.AndNot(vSignMask, ry);
                Vector256<float> az = Avx.AndNot(vSignMask, rz);

                Vector256<float> moveX = Avx.Compare(ax, vEps, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling);
                Vector256<float> moveY = Avx.Compare(ay, vEps, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling);
                Vector256<float> moveZ = Avx.Compare(az, vEps, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling);

                // Slab intervals per axis (safe for axis-parallel rays: if |d| < eps, in-bounds -> [-Inf, +Inf], else empty)
                Vector256<float> invX = Avx.Divide(vOne, rx);
                Vector256<float> invY = Avx.Divide(vOne, ry);
                Vector256<float> invZ = Avx.Divide(vOne, rz);

                Vector256<float> tx0 = Avx.Multiply(Avx.Subtract(vZero, vx), invX);
                Vector256<float> tx1 = Avx.Multiply(Avx.Subtract(vSide, vx), invX);
                Vector256<float> inX = Avx.And(
                    Avx.Compare(vx, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling),
                    Avx.Compare(vx, vSide, FloatComparisonMode.OrderedLessThanNonSignaling));
                Vector256<float> nearX = Avx.BlendVariable(Avx.BlendVariable(vPosInf, vNegInf, inX), Avx.Min(tx0, tx1), moveX);
                Vector256<float> farX = Avx.BlendVariable(Avx.BlendVariable(vNegInf, vPosInf, inX), Avx.Max(tx0, tx1), moveX);

                Vector256<float> ty0 = Avx.Multiply(Avx.Subtract(vZero, vy), invY);
                Vector256<float> ty1 = Avx.Multiply(Avx.Subtract(vSide, vy), invY);
                Vector256<float> inY = Avx.And(
                    Avx.Compare(vy, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling),
                    Avx.Compare(vy, vSide, FloatComparisonMode.OrderedLessThanNonSignaling));
                Vector256<float> nearY = Avx.BlendVariable(Avx.BlendVariable(vPosInf, vNegInf, inY), Avx.Min(ty0, ty1), moveY);
                Vector256<float> farY = Avx.BlendVariable(Avx.BlendVariable(vNegInf, vPosInf, inY), Avx.Max(ty0, ty1), moveY);

                Vector256<float> tz0 = Avx.Multiply(Avx.Subtract(vZero, vz), invZ);
                Vector256<float> tz1 = Avx.Multiply(Avx.Subtract(vSide, vz), invZ);
                Vector256<float> inZ = Avx.And(
                    Avx.Compare(vz, vZero, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling),
                    Avx.Compare(vz, vSide, FloatComparisonMode.OrderedLessThanNonSignaling));
                Vector256<float> nearZ = Avx.BlendVariable(Avx.BlendVariable(vPosInf, vNegInf, inZ), Avx.Min(tz0, tz1), moveZ);
                Vector256<float> farZ = Avx.BlendVariable(Avx.BlendVariable(vNegInf, vPosInf, inZ), Avx.Max(tz0, tz1), moveZ);

                Vector256<float> tEnter = Avx.Max(vZero, Avx.Max(nearX, Avx.Max(nearY, nearZ)));
                Vector256<float> tExit = Avx.Min(vMaxD, Avx.Min(farX, Avx.Min(farY, farZ)));
                Vector256<float> validDir = Avx.Or(moveX, Avx.Or(moveY, moveZ));
                Vector256<float> active = Avx.And(validDir,
                    Avx.Compare(tExit, tEnter, FloatComparisonMode.OrderedGreaterThanNonSignaling));

                uint mask = (uint)Avx.MoveMask(active);
                if (mask == 0u)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.As<bool, byte>(ref Unsafe.Add(ref mRef, off)), 0UL);
                    for (nuint k = 0; k < 8; k++)
                        Unsafe.Add(ref hRef, off + k) = default;
                    continue;
                }

                // Clear misses and traverse only active rays that actually intersect the volume AABB!
                if (mask != 0xFFu)
                {
                    uint misses = (~mask) & 0xFFu;
                    while (misses != 0u)
                    {
                        uint lane = (uint)BitOperations.TrailingZeroCount(misses);
                        misses &= misses - 1u;
                        Unsafe.Add(ref mRef, off + lane) = false;
                        Unsafe.Add(ref hRef, off + lane) = default;
                    }
                }

                while (mask != 0u)
                {
                    uint lane = (uint)BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1u;
                    nuint idx = off + lane;
                    var o = new Vector3(Unsafe.Add(ref oxRef, idx), Unsafe.Add(ref oyRef, idx), Unsafe.Add(ref ozRef, idx));
                    var d = new Vector3(Unsafe.Add(ref dxRef, idx), Unsafe.Add(ref dyRef, idx), Unsafe.Add(ref dzRef, idx));
                    bool ok = kind == Tree64StorageKind.Tree
                        ? RaycastTree(ref dataRef, levels, valuesOffset, o, d, maxDistance, out var hit)
                        : RaycastNonTree(ref dataRef, levels, kind, valuesOffset, o, d, maxDistance, out hit);
                    Unsafe.Add(ref mRef, idx) = ok;
                    Unsafe.Add(ref hRef, idx) = hit;
                    if (ok) hitCount++;
                }
            }
        }
#endif

        for (; i < end; i++)
        {
            nuint idx = (nuint)(uint)i;
            var o = new Vector3(Unsafe.Add(ref oxRef, idx), Unsafe.Add(ref oyRef, idx), Unsafe.Add(ref ozRef, idx));
            var d = new Vector3(Unsafe.Add(ref dxRef, idx), Unsafe.Add(ref dyRef, idx), Unsafe.Add(ref dzRef, idx));
            bool ok = kind == Tree64StorageKind.Tree
                ? RaycastTree(ref dataRef, levels, valuesOffset, o, d, maxDistance, out var hit)
                : RaycastNonTree(ref dataRef, levels, kind, valuesOffset, o, d, maxDistance, out hit);
            Unsafe.Add(ref mRef, idx) = ok;
            Unsafe.Add(ref hRef, idx) = hit;
            if (ok) hitCount++;
        }

        return hitCount;
    }
}
