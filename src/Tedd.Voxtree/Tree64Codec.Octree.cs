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

internal static class Tree64OctreeTables
{
    // Base Tree64 slot (0..63) for each of the 8 octree children o = (ox<<2)|(oy<<1)|oz inside a 4x4x4 node (ALG-08).
    internal static ReadOnlySpan<byte> OctantBaseSlot => [0, 2, 8, 10, 32, 34, 40, 42];

    // Relative Tree64 slot offset for each of the 8 grandchildren g = (gx<<2)|(gy<<1)|gz inside a 2x2x2 octant (ALG-08).
    internal static ReadOnlySpan<byte> GrandchildSlotOffset => [0, 1, 4, 5, 16, 17, 20, 21];

    // 512B L1D-resident LUT spreading 4x2-bit pairs [b7b6|b5b4|b3b2|b1b0] into 4x4-bit nibbles [00b7b6|00b5b4|00b3b2|00b1b0] (ALG-08).
    internal static readonly ushort[] Spread2To4Lut = CreateSpread2To4Lut();

    private static ushort[] CreateSpread2To4Lut()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            t[i] = (ushort)((i & 0x03) | ((i & 0x0C) << 2) | ((i & 0x30) << 4) | ((i & 0xC0) << 6));
        }
        return t;
    }

    // 64-bit Tree64 slot masks for each of the 8 2x2x2 octants o = 0..7 inside a 4x4x4 node (ALG-08).
    internal static readonly ulong[] OctantMask64 =
    [
        0x0000_0000_0033_0033UL, // o=0: (0..1, 0..1, 0..1)
        0x0000_0000_00CC_00CCUL, // o=1: (0..1, 0..1, 2..3)
        0x0000_0000_3300_3300UL, // o=2: (0..1, 2..3, 0..1)
        0x0000_0000_CC00_CC00UL, // o=3: (0..1, 2..3, 2..3)
        0x0033_0033_0000_0000UL, // o=4: (2..3, 0..1, 0..1)
        0x00CC_00CC_0000_0000UL, // o=5: (2..3, 0..1, 2..3)
        0x3300_3300_0000_0000UL, // o=6: (2..3, 2..3, 0..1)
        0xCC00_CC00_0000_0000UL  // o=7: (2..3, 2..3, 2..3)
    ];
}

#if NET10_0_OR_GREATER
[InlineArray(8)]
internal struct Tree64OctreeDist8
{
    private uint _e0;
}
#endif

internal static partial class Tree64Codec<T> where T : unmanaged
{
    // -------------------------------------------------------------------------
    // Shared Octree v1 & v2 node/value decoding helpers (identical body format!)
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T FromSingleByteOctree(byte b)
    {
        if (Unsafe.SizeOf<T>() == 1) return Unsafe.As<byte, T>(ref b);
        if (Unsafe.SizeOf<T>() == 2) { ushort v = b; return Unsafe.As<ushort, T>(ref v); }
        if (Unsafe.SizeOf<T>() == 4) { uint v = b; return Unsafe.As<uint, T>(ref v); }
        if (Unsafe.SizeOf<T>() == 8) { ulong v = b; return Unsafe.As<ulong, T>(ref v); }
        var w = new VoxelUInt128 { Low = b, High = 0 };
        return Unsafe.As<VoxelUInt128, T>(ref w);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadOctreeValue(ReadOnlySpan<byte> data, ref int cursor, out T value)
    {
        if (Unsafe.SizeOf<T>() == 1)
        {
            bool ok = GenericOctreeCodec<byte>.TryReadValue(data, ref cursor, out byte v);
            value = Unsafe.As<byte, T>(ref v);
            return ok;
        }
        if (Unsafe.SizeOf<T>() == 2)
        {
            bool ok = GenericOctreeCodec<ushort>.TryReadValue(data, ref cursor, out ushort v);
            value = Unsafe.As<ushort, T>(ref v);
            return ok;
        }
        if (Unsafe.SizeOf<T>() == 4)
        {
            bool ok = OctreeCodec.TryReadVarUInt(data, ref cursor, out uint v);
            value = Unsafe.As<uint, T>(ref v);
            return ok;
        }
        if (Unsafe.SizeOf<T>() == 8)
        {
            bool ok = GenericOctreeCodec<ulong>.TryReadValue(data, ref cursor, out ulong v);
            value = Unsafe.As<ulong, T>(ref v);
            return ok;
        }
        {
            bool ok = GenericOctreeCodec<VoxelUInt128>.TryReadValue(data, ref cursor, out VoxelUInt128 v);
            value = Unsafe.As<VoxelUInt128, T>(ref v);
            return ok;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte DecodeOctreeNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        Span<T> values,
        Span<uint> distances)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
        int cursor = nodeOffset + 1;

        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0UL)
            {
                for (int c = 0; c < 8; c++, packed >>= 8)
                {
                    byte b = (byte)packed;
                    if ((uniformMask & (1 << c)) != 0) values[c] = FromSingleByteOctree(b);
                    else distances[c] = b;
                }
                return uniformMask;
            }
        }

        DecodeOctreeNodeSlow(body, cursor, uniformMask, values, distances);
        return uniformMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadVarUIntTrusted(ref byte bodyRef, ref nuint cursor)
    {
        uint b0 = Unsafe.Add(ref bodyRef, cursor);
        if (b0 < 0x80u) { cursor++; return b0; }
        uint b1 = Unsafe.Add(ref bodyRef, cursor + 1);
        if (b1 < 0x80u) { cursor += 2; return (b0 & 0x7Fu) | (b1 << 7); }
        return ReadVarUIntTrustedWide(ref bodyRef, ref cursor, b0, b1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadVarUIntTrustedWide(ref byte bodyRef, ref nuint cursor, uint b0, uint b1)
    {
        uint v = (b0 & 0x7Fu) | ((b1 & 0x7Fu) << 7);
        cursor += 2;
        uint b2 = Unsafe.Add(ref bodyRef, cursor++);
        v |= (b2 & 0x7Fu) << 14;
        if (b2 < 0x80u) return v;
        uint b3 = Unsafe.Add(ref bodyRef, cursor++);
        v |= (b3 & 0x7Fu) << 21;
        if (b3 < 0x80u) return v;
        uint b4 = Unsafe.Add(ref bodyRef, cursor++);
        return v | (b4 << 28);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T ReadValueTrusted(ReadOnlySpan<byte> body, ref byte bodyRef, ref nuint cursor)
    {
        if (Unsafe.SizeOf<T>() == 1)
        {
            byte b0 = Unsafe.Add(ref bodyRef, cursor);
            cursor += (nuint)(1 + (b0 >> 7));
            return Unsafe.As<byte, T>(ref b0);
        }
        if (Unsafe.SizeOf<T>() == 2)
        {
            ushort v = (ushort)ReadVarUIntTrusted(ref bodyRef, ref cursor);
            return Unsafe.As<ushort, T>(ref v);
        }
        if (Unsafe.SizeOf<T>() == 4)
        {
            uint v = ReadVarUIntTrusted(ref bodyRef, ref cursor);
            return Unsafe.As<uint, T>(ref v);
        }
        if (Unsafe.SizeOf<T>() == 8)
        {
            uint b0 = Unsafe.Add(ref bodyRef, cursor);
            if (b0 < 0x80u) { cursor++; ulong v1 = b0; return Unsafe.As<ulong, T>(ref v1); }
            uint b1 = Unsafe.Add(ref bodyRef, cursor + 1);
            if (b1 < 0x80u) { cursor += 2; ulong v2 = (b0 & 0x7Fu) | (b1 << 7); return Unsafe.As<ulong, T>(ref v2); }
        }
        int intCursor = (int)cursor;
        if (!TryReadOctreeValue(body, ref intCursor, out T val))
            Tree64ThrowHelper.ThrowMalformed();
        cursor = (nuint)(uint)intCursor;
        return val;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T FromUInt14Octree(uint v)
    {
        if (Unsafe.SizeOf<T>() == 1) { byte b = (byte)v; return Unsafe.As<byte, T>(ref b); }
        if (Unsafe.SizeOf<T>() == 2) { ushort s = (ushort)v; return Unsafe.As<ushort, T>(ref s); }
        if (Unsafe.SizeOf<T>() == 4) return Unsafe.As<uint, T>(ref v);
        if (Unsafe.SizeOf<T>() == 8) { ulong u = v; return Unsafe.As<ulong, T>(ref u); }
        var w = new VoxelUInt128 { Low = v, High = 0 };
        return Unsafe.As<VoxelUInt128, T>(ref w);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadVarUInt1Or2Branchless(ref byte bodyRef, ref nuint cur)
    {
        uint w = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bodyRef, cur));
        uint is2 = (w >> 7) & 1u;
        cur += 1u + is2;
        return (w & 0x7Fu) | (((w >> 1) & 0x3F80u) & (0u - is2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteDecoded16Leaf8ToSlots(ref T slotRef, int bBase, Vector128<ushort> dec16)
    {
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported)
        {
            Vector256<ulong> v64 = Avx2.ConvertToVector256Int32(dec16).AsUInt64();
            Vector128<ulong> lo = v64.GetLower();
            Vector128<ulong> hi = v64.GetUpper();
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, lo.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 16), lo.GetElement(1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 64), hi.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 80), hi.GetElement(1));
            return;
        }
        if (Unsafe.SizeOf<T>() == 2)
        {
            Vector128<uint> v32 = dec16.AsUInt32();
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, v32.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 8), v32.GetElement(1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 32), v32.GetElement(2));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 40), v32.GetElement(3));
            return;
        }
        if (Unsafe.SizeOf<T>() == 1 && Sse2.IsSupported)
        {
            Vector128<byte> b8 = Sse2.PackUnsignedSaturate(dec16.AsInt16(), dec16.AsInt16());
            ulong gPacked = b8.AsUInt64().GetElement(0);
            WritePackedLeaf8ToSlots(ref slotRef, bBase, gPacked);
            return;
        }
        ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
        dstSlot = FromUInt14Octree(dec16.GetElement(0));
        Unsafe.Add(ref dstSlot, 1) = FromUInt14Octree(dec16.GetElement(1));
        Unsafe.Add(ref dstSlot, 4) = FromUInt14Octree(dec16.GetElement(2));
        Unsafe.Add(ref dstSlot, 5) = FromUInt14Octree(dec16.GetElement(3));
        Unsafe.Add(ref dstSlot, 16) = FromUInt14Octree(dec16.GetElement(4));
        Unsafe.Add(ref dstSlot, 17) = FromUInt14Octree(dec16.GetElement(5));
        Unsafe.Add(ref dstSlot, 20) = FromUInt14Octree(dec16.GetElement(6));
        Unsafe.Add(ref dstSlot, 21) = FromUInt14Octree(dec16.GetElement(7));
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DecodeOctreeNodeSlow(
        ReadOnlySpan<byte> body,
        int cursor,
        byte uniformMask,
        Span<T> values,
        Span<uint> distances)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        nuint cur = (nuint)(uint)cursor;
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(body.Length - cursor) >= 16u)
        {
            uint cont16 = Vector128.LoadUnsafe(ref bodyRef, cur).ExtractMostSignificantBits();
            if ((cont16 & (cont16 << 1)) == 0u)
            {
                for (int c = 0; c < 8; c++)
                {
                    uint v = ReadVarUInt1Or2Branchless(ref bodyRef, ref cur);
                    if ((uniformMask & (1 << c)) != 0) values[c] = FromUInt14Octree(v);
                    else distances[c] = v;
                }
                return;
            }
        }
#endif
        for (int c = 0; c < 8; c++)
        {
            if ((uniformMask & (1 << c)) != 0)
                values[c] = ReadValueTrusted(body, ref bodyRef, ref cur);
            else
                distances[c] = ReadVarUIntTrusted(ref bodyRef, ref cur);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DecodeOctreeLeaf8(ReadOnlySpan<byte> body, int nodeOffset, Span<T> values)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int cursor = nodeOffset + 1;
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0UL)
            {
                for (int g = 0; g < 8; g++, packed >>= 8)
                    values[g] = FromSingleByteOctree((byte)packed);
                return;
            }
        }
        DecodeOctreeLeaf8Slow(body, cursor, values);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DecodeOctreeLeaf8Slow(ReadOnlySpan<byte> body, int cursor, Span<T> values)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        nuint cur = (nuint)(uint)cursor;
        for (int g = 0; g < 8; g++)
            values[g] = ReadValueTrusted(body, ref bodyRef, ref cur);
    }

    // -------------------------------------------------------------------------
    // Pass 3: Direct 2-Level-Per-Step Octree(v1/v2) -> Tree64 Full Fusion
    // -------------------------------------------------------------------------

    internal static byte[] FromOctreeBytesOwned(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind kind,
        int headerSize)
    {
        if (kind == StorageKind.Uniform)
        {
            int cursor = headerSize;
            if (!TryReadOctreeValue(data, ref cursor, out T val))
                throw new FormatException("The source octree encoding is malformed.");
            return BuildUniformOwned(val, levels);
        }

        if (kind == StorageKind.Dense)
        {
            if (BitConverter.IsLittleEndian)
            {
                var dense = MemoryMarshal.Cast<byte, T>(data.Slice(headerSize));
                return BuildFromDenseOwnedFast(dense, levels, DenseVoxelLayout.Linear, 0);
            }
            return FromOctreeDenseBigEndianOwned(data, levels, headerSize);
        }

        var body = data.Slice(0, data.Length - 1);
        int rootOffset = body.Length - data[data.Length - 1];
        if (ShouldUseParallel(levels))
        {
            ExecuteOctreeFullParallel(body, rootOffset, levels, Span<byte>.Empty, out _, out var owned, allocateOwned: true);
            return owned!;
        }
        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildOctreeFullRoot(body, rootOffset, levels, ref scratch);
            return FinalizeOwned(ref scratch, levels, in root);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    internal static bool TryFromOctreeBytes(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind kind,
        int headerSize,
        Span<byte> destination,
        out int bytesWritten)
    {
        if (kind == StorageKind.Uniform)
        {
            int cursor = headerSize;
            if (!TryReadOctreeValue(data, ref cursor, out T val))
                throw new FormatException("The source octree encoding is malformed.");
            return TryBuildUniform(val, levels, destination, out bytesWritten);
        }

        if (kind == StorageKind.Dense)
        {
            if (BitConverter.IsLittleEndian)
            {
                var dense = MemoryMarshal.Cast<byte, T>(data.Slice(headerSize));
                return TryBuildFromDense(dense, levels, destination, out bytesWritten, DenseVoxelLayout.Linear, 0);
            }
            return TryFromOctreeDenseBigEndian(data, levels, headerSize, destination, out bytesWritten);
        }

        var body = data.Slice(0, data.Length - 1);
        int rootOffset = body.Length - data[data.Length - 1];
        if (ShouldUseParallel(levels))
            return ExecuteOctreeFullParallel(body, rootOffset, levels, destination, out bytesWritten, out _, allocateOwned: false);
        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildOctreeFullRoot(body, rootOffset, levels, ref scratch);
            return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] FromOctreeDenseBigEndianOwned(ReadOnlySpan<byte> data, int levels, int headerSize)
    {
        int count = 1 << (levels * 3);
        var dense = ArrayPool<T>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
                dense[i] = ReadValueUnchecked(data, (uint)headerSize, (uint)i);
            return BuildFromDenseOwnedFast(dense.AsSpan(0, count), levels, DenseVoxelLayout.Linear, 0);
        }
        finally
        {
            ArrayPool<T>.Shared.Return(dense);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryFromOctreeDenseBigEndian(
        ReadOnlySpan<byte> data, int levels, int headerSize, Span<byte> destination, out int bytesWritten)
    {
        int count = 1 << (levels * 3);
        var dense = ArrayPool<T>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
                dense[i] = ReadValueUnchecked(data, (uint)headerSize, (uint)i);
            return TryBuildFromDense(dense.AsSpan(0, count), levels, destination, out bytesWritten, DenseVoxelLayout.Linear, 0);
        }
        finally
        {
            ArrayPool<T>.Shared.Return(dense);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeFullRoot(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        ref TopDownScratch scratch)
    {
        if (levels == 1)
        {
            Span<T> vals = stackalloc T[8];
            DecodeOctreeLeaf8(body, rootOffset, vals);
            var oddSlots = Tree64LookupTables.OddRootSlots;
            ulong leafMask = 0UL;
            T first = vals[0];
            bool allSame = true;
            int nonZero = 0;
            for (int i = 0; i < 8; i++)
            {
                T v = vals[i];
                if (!AreEqual(in v, in first)) allSame = false;
                if (!IsZero(in v))
                {
                    leafMask |= 1UL << oddSlots[i];
                    nonZero++;
                }
            }
            if (leafMask == 0UL) return SubtreeOutcome.Empty;
            if (allSame) return SubtreeOutcome.Uniform(first);
            ref T dst = ref scratch.ReserveValues(nonZero, out uint fvIdx);
            nuint o = 0;
            for (int i = 0; i < 8; i++)
            {
                if (!IsZero(in vals[i]))
                    Unsafe.Add(ref dst, o++) = vals[i];
            }
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
        }

        if ((levels & 1) == 0)
            return BuildOctreeFullPairNode(body, rootOffset, levels, ref scratch);

        // Odd levels (3, 5, 7, 9): single root octree node maps 1-to-1 to OddRootSlots (already strictly ascending!).
        Span<T> rootVals = stackalloc T[8];
        Span<uint> rootDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[8];
        Span<T> leafValues = stackalloc T[64];
        byte rootUniform = DecodeOctreeNode(body, rootOffset, rootVals, rootDists);

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong oddLeafMask = 0UL;
        var slots = Tree64LookupTables.OddRootSlots;

        for (int o = 0; o < 8; o++)
        {
            int b = slots[o];
            if ((rootUniform & (1 << o)) != 0)
            {
                if (!IsZero(in rootVals[o]))
                {
                    oddLeafMask |= 1UL << b;
                    leafValues[b] = rootVals[o];
                }
            }
            else
            {
                int childOffset = rootOffset - (int)rootDists[o];
                var outcome = BuildOctreeFullPairNode(body, childOffset, levels - 1, ref scratch);
                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    oddLeafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, oddLeafMask, Tree64Codec.OddRootActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeFullPairNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int octLevel,
        ref TopDownScratch scratch)
    {
        if (octLevel == 2)
            return BuildOctreeFullLeaf4(body, nodeOffset, ref scratch);

        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        Span<int> childOffsets = stackalloc int[64];
        Span<T> leafValues = stackalloc T[64];
        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        byte pUniform = DecodeOctreeNode(body, nodeOffset, pVals, pDists);

        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++)
        {
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                if (!IsZero(in v))
                {
                    leafMask |= octMasks[o];
                    leafValues[bBase] = v;
                    leafValues[bBase + 1] = v;
                    leafValues[bBase + 4] = v;
                    leafValues[bBase + 5] = v;
                    leafValues[bBase + 16] = v;
                    leafValues[bBase + 17] = v;
                    leafValues[bBase + 20] = v;
                    leafValues[bBase + 21] = v;
                }
            }
            else
            {
                int cOff = nodeOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (!IsZero(in gVals[g]))
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = gVals[g];
                        }
                    }
                    else
                    {
                        subMask |= 1UL << b;
                        childOffsets[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }

        int readyChildCount = 0;
        int nextOctLevel = octLevel - 2;

        // Walk subMask in strictly ascending slot order 0..63 so readyChildren matches PopCountPrefix!
        ulong remSub = subMask;
        while (remSub != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(remSub);
            remSub &= remSub - 1UL;
            var outcome = nextOctLevel == 2
                ? BuildOctreeFullLeaf4(body, childOffsets[b], ref scratch)
                : BuildOctreeFullPairNode(body, childOffsets[b], nextOctLevel, ref scratch);
            if (outcome.Kind == SubtreeKind.Node)
            {
                readyChildren[readyChildCount++] = outcome.Node;
            }
            else if (outcome.Kind == SubtreeKind.Uniform)
            {
                ulong bit = 1UL << b;
                subMask &= ~bit;
                leafMask |= bit;
                leafValues[b] = outcome.UniformValue;
            }
            else
            {
                subMask &= ~(1UL << b);
            }
        }

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUniformOctantToSlots(ref T slotRef, int bBase, byte tok)
    {
        if (Unsafe.SizeOf<T>() == 1)
        {
            ushort pair = (ushort)(tok | (tok << 8));
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 4), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 16), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 20), pair);
            return;
        }
        if (Unsafe.SizeOf<T>() == 2)
        {
            uint pair = (uint)tok | ((uint)tok << 16);
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 8), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 32), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 40), pair);
            return;
        }
        if (Unsafe.SizeOf<T>() == 4)
        {
            ulong pair = (uint)tok | ((ulong)(uint)tok << 32);
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 16), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 64), pair);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 80), pair);
            return;
        }
        T v = FromSingleByteOctree(tok);
        ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
        dstSlot = v;
        Unsafe.Add(ref dstSlot, 1) = v;
        Unsafe.Add(ref dstSlot, 4) = v;
        Unsafe.Add(ref dstSlot, 5) = v;
        Unsafe.Add(ref dstSlot, 16) = v;
        Unsafe.Add(ref dstSlot, 17) = v;
        Unsafe.Add(ref dstSlot, 20) = v;
        Unsafe.Add(ref dstSlot, 21) = v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePackedLeaf8ToSlots(ref T slotRef, int bBase, ulong gPacked)
    {
        if (Unsafe.SizeOf<T>() == 1)
        {
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, (ushort)gPacked);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 4), (ushort)(gPacked >> 16));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 16), (ushort)(gPacked >> 32));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 20), (ushort)(gPacked >> 48));
            return;
        }
#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported)
        {
            Vector256<ulong> v64 = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(gPacked).AsByte()).AsUInt64();
            Vector128<ulong> lo = v64.GetLower();
            Vector128<ulong> hi = v64.GetUpper();
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, lo.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 16), lo.GetElement(1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 64), hi.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 80), hi.GetElement(1));
            return;
        }
        if (Unsafe.SizeOf<T>() == 2 && Sse41.IsSupported)
        {
            Vector128<uint> v32 = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(gPacked).AsByte()).AsUInt32();
            ref byte bRef = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase));
            Unsafe.WriteUnaligned(ref bRef, v32.GetElement(0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 8), v32.GetElement(1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 32), v32.GetElement(2));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bRef, 40), v32.GetElement(3));
            return;
        }
#endif
        ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
        dstSlot = FromSingleByteOctree((byte)gPacked);
        Unsafe.Add(ref dstSlot, 1) = FromSingleByteOctree((byte)(gPacked >> 8));
        Unsafe.Add(ref dstSlot, 4) = FromSingleByteOctree((byte)(gPacked >> 16));
        Unsafe.Add(ref dstSlot, 5) = FromSingleByteOctree((byte)(gPacked >> 24));
        Unsafe.Add(ref dstSlot, 16) = FromSingleByteOctree((byte)(gPacked >> 32));
        Unsafe.Add(ref dstSlot, 17) = FromSingleByteOctree((byte)(gPacked >> 40));
        Unsafe.Add(ref dstSlot, 20) = FromSingleByteOctree((byte)(gPacked >> 48));
        Unsafe.Add(ref dstSlot, 21) = FromSingleByteOctree((byte)(gPacked >> 56));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeFullLeaf4(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        ref TopDownScratch scratch)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        byte pUniform = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
        int cursor = nodeOffset + 1;

        if (!BitConverter.IsLittleEndian || (uint)(body.Length - cursor) < 8u)
            return BuildOctreeFullLeaf4Slow(body, nodeOffset, pUniform, ref scratch);

        ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
        if ((packed & 0x8080808080808080UL) != 0UL)
            return BuildOctreeFullLeaf4Slow(body, nodeOffset, pUniform, ref scratch);

        if (pUniform == 0xFF && packed == 0UL)
            return SubtreeOutcome.Empty;

        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
        ulong leafMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++, packed >>= 8)
        {
            byte tok = (byte)packed;
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                if (tok == 0) continue;
                leafMask |= octMasks[o];
                WriteUniformOctantToSlots(ref slotRef, bBase, tok);
            }
            else
            {
                int cOff = nodeOffset - tok;
                int gCursor = cOff + 1;
                if ((uint)(body.Length - gCursor) >= 8u)
                {
                    ulong gPacked = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)gCursor));
                    if ((gPacked & 0x8080808080808080UL) == 0UL)
                    {
                        if (gPacked == 0UL) continue;
                        uint nz;
#if NET10_0_OR_GREATER
                        if (Vector128.IsHardwareAccelerated)
                        {
                            uint zm = Vector128.Equals(Vector128.CreateScalarUnsafe(gPacked).AsByte(), Vector128<byte>.Zero).ExtractMostSignificantBits();
                            nz = (~zm) & 0xFFu;
                        }
                        else
#endif
                        {
                            nz =
                                ((gPacked & 0xFFUL) != 0 ? 1u : 0u) |
                                (((gPacked >> 8) & 0xFFUL) != 0 ? 2u : 0u) |
                                (((gPacked >> 16) & 0xFFUL) != 0 ? 4u : 0u) |
                                (((gPacked >> 24) & 0xFFUL) != 0 ? 8u : 0u) |
                                (((gPacked >> 32) & 0xFFUL) != 0 ? 16u : 0u) |
                                (((gPacked >> 40) & 0xFFUL) != 0 ? 32u : 0u) |
                                (((gPacked >> 48) & 0xFFUL) != 0 ? 64u : 0u) |
                                ((gPacked >> 56) != 0 ? 128u : 0u);
                        }
                        ulong lo = (nz & 3u) | ((nz & 0xCu) << 2);
                        ulong hi = ((nz >> 4) & 3u) | (((nz >> 4) & 0xCu) << 2);
                        leafMask |= (lo | (hi << 16)) << bBase;
                        WritePackedLeaf8ToSlots(ref slotRef, bBase, gPacked);
                        continue;
                    }
                }
                leafMask |= DecodeLeaf8IntoSlotsSlow(body, ref bodyRef, (nuint)(uint)gCursor, bBase, ref slotRef);
            }
        }

        return FinalizeOctreeLeaf4(leafMask, slotValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong DecodeLeaf8IntoSlotsSlow(ReadOnlySpan<byte> body, ref byte bodyRef, nuint gCur, int bBase, ref T slotRef)
    {
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(body.Length - (int)gCur) >= 16u)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref bodyRef, gCur);
            uint cont16 = v.ExtractMostSignificantBits();
            if (cont16 == 0x5555u)
            {
                // All 8 voxels are canonical 2-byte LEB128 (>= 128 -> all 8 non-zero!): decode in 3 SIMD instructions!
                Vector128<ushort> raw16 = v.AsUInt16();
                Vector128<ushort> dec16 = (raw16 & Vector128.Create((ushort)0x007Fu))
                                        | (Vector128.ShiftRightLogical(raw16, 1) & Vector128.Create((ushort)0x3F80u));
                WriteDecoded16Leaf8ToSlots(ref slotRef, bBase, dec16);
                return 0x0000_0000_0033_0033UL << bBase;
            }
            if ((cont16 & (cont16 << 1)) == 0u)
            {
                // Mixed 1-byte and 2-byte varints: branchless 2-byte decode with zero while-loops!
                uint v0 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v1 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v2 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v3 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v4 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v5 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v6 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                uint v7 = ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur);
                ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
                dstSlot = FromUInt14Octree(v0);
                Unsafe.Add(ref dstSlot, 1) = FromUInt14Octree(v1);
                Unsafe.Add(ref dstSlot, 4) = FromUInt14Octree(v2);
                Unsafe.Add(ref dstSlot, 5) = FromUInt14Octree(v3);
                Unsafe.Add(ref dstSlot, 16) = FromUInt14Octree(v4);
                Unsafe.Add(ref dstSlot, 17) = FromUInt14Octree(v5);
                Unsafe.Add(ref dstSlot, 20) = FromUInt14Octree(v6);
                Unsafe.Add(ref dstSlot, 21) = FromUInt14Octree(v7);
                ulong bits2 =
                    (v0 != 0u ? 1UL : 0UL) |
                    (v1 != 0u ? 2UL : 0UL) |
                    (v2 != 0u ? 16UL : 0UL) |
                    (v3 != 0u ? 32UL : 0UL) |
                    (v4 != 0u ? (1UL << 16) : 0UL) |
                    (v5 != 0u ? (1UL << 17) : 0UL) |
                    (v6 != 0u ? (1UL << 20) : 0UL) |
                    (v7 != 0u ? (1UL << 21) : 0UL);
                return bits2 << bBase;
            }
        }
#endif
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        ulong bits = 0UL;
        for (int g = 0; g < 8; g++)
        {
            T v = ReadValueTrusted(body, ref bodyRef, ref gCur);
            if (!IsZero(in v))
            {
                int b = bBase + gOffsets[g];
                bits |= 1UL << b;
                Unsafe.Add(ref slotRef, (nuint)(uint)b) = v;
            }
        }
        return bits;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SubtreeOutcome BuildOctreeFullLeaf4Slow(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        byte pUniform,
        ref TopDownScratch scratch)
    {
        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        nuint cur = (nuint)(uint)(nodeOffset + 1);

        ulong leafMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var octMasks = Tree64OctreeTables.OctantMask64;
#if NET10_0_OR_GREATER
        bool parent1Or2 = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated &&
                          (uint)(body.Length - (nodeOffset + 1)) >= 16u;
        if (parent1Or2)
        {
            uint pCont16 = Vector128.LoadUnsafe(ref bodyRef, cur).ExtractMostSignificantBits();
            parent1Or2 = (pCont16 & (pCont16 << 1)) == 0u;
        }
#endif

        for (int o = 0; o < 8; o++)
        {
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
#if NET10_0_OR_GREATER
                T v = parent1Or2 ? FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref cur)) : ReadValueTrusted(body, ref bodyRef, ref cur);
#else
                T v = ReadValueTrusted(body, ref bodyRef, ref cur);
#endif
                if (!IsZero(in v))
                {
                    leafMask |= octMasks[o];
                    ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
                    dstSlot = v;
                    Unsafe.Add(ref dstSlot, 1) = v;
                    Unsafe.Add(ref dstSlot, 4) = v;
                    Unsafe.Add(ref dstSlot, 5) = v;
                    Unsafe.Add(ref dstSlot, 16) = v;
                    Unsafe.Add(ref dstSlot, 17) = v;
                    Unsafe.Add(ref dstSlot, 20) = v;
                    Unsafe.Add(ref dstSlot, 21) = v;
                }
            }
            else
            {
#if NET10_0_OR_GREATER
                int dist = parent1Or2 ? (int)ReadVarUInt1Or2Branchless(ref bodyRef, ref cur) : (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
#else
                int dist = (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
#endif
                int cOff = nodeOffset - dist;
                int gCursor = cOff + 1;
                if (BitConverter.IsLittleEndian && (uint)(body.Length - gCursor) >= 8u)
                {
                    ulong gPacked = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)gCursor));
                    if ((gPacked & 0x8080808080808080UL) == 0UL)
                    {
                        if (gPacked == 0UL) continue;
                        uint nz;
#if NET10_0_OR_GREATER
                        if (Vector128.IsHardwareAccelerated)
                        {
                            uint zm = Vector128.Equals(Vector128.CreateScalarUnsafe(gPacked).AsByte(), Vector128<byte>.Zero).ExtractMostSignificantBits();
                            nz = (~zm) & 0xFFu;
                        }
                        else
#endif
                        {
                            nz =
                                ((gPacked & 0xFFUL) != 0 ? 1u : 0u) |
                                (((gPacked >> 8) & 0xFFUL) != 0 ? 2u : 0u) |
                                (((gPacked >> 16) & 0xFFUL) != 0 ? 4u : 0u) |
                                (((gPacked >> 24) & 0xFFUL) != 0 ? 8u : 0u) |
                                (((gPacked >> 32) & 0xFFUL) != 0 ? 16u : 0u) |
                                (((gPacked >> 40) & 0xFFUL) != 0 ? 32u : 0u) |
                                (((gPacked >> 48) & 0xFFUL) != 0 ? 64u : 0u) |
                                ((gPacked >> 56) != 0 ? 128u : 0u);
                        }
                        ulong lo = (nz & 3u) | ((nz & 0xCu) << 2);
                        ulong hi = ((nz >> 4) & 3u) | (((nz >> 4) & 0xCu) << 2);
                        leafMask |= (lo | (hi << 16)) << bBase;
                        WritePackedLeaf8ToSlots(ref slotRef, bBase, gPacked);
                        continue;
                    }
                }
                leafMask |= DecodeLeaf8IntoSlotsSlow(body, ref bodyRef, (nuint)(uint)gCursor, bBase, ref slotRef);
            }
        }

        return FinalizeOctreeLeaf4(leafMask, slotValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUniformLeaf64(ref T slotRef, in T first)
    {
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated)
        {
            if (Unsafe.SizeOf<T>() == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref slotRef);
                Vector256<uint> vF = Vector256.Create(Unsafe.As<T, uint>(ref Unsafe.AsRef(in first)));
                Vector256<uint> diff =
                    (Vector256.LoadUnsafe(ref uRef, 0) ^ vF) | (Vector256.LoadUnsafe(ref uRef, 8) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 16) ^ vF) | (Vector256.LoadUnsafe(ref uRef, 24) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 32) ^ vF) | (Vector256.LoadUnsafe(ref uRef, 40) ^ vF) |
                    (Vector256.LoadUnsafe(ref uRef, 48) ^ vF) | (Vector256.LoadUnsafe(ref uRef, 56) ^ vF);
                return diff == Vector256<uint>.Zero;
            }
            if (Unsafe.SizeOf<T>() == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref slotRef);
                Vector256<byte> vF = Vector256.Create(Unsafe.As<T, byte>(ref Unsafe.AsRef(in first)));
                return ((Vector256.LoadUnsafe(ref bRef, 0) ^ vF) | (Vector256.LoadUnsafe(ref bRef, 32) ^ vF)) == Vector256<byte>.Zero;
            }
            if (Unsafe.SizeOf<T>() == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref slotRef);
                Vector256<ushort> vF = Vector256.Create(Unsafe.As<T, ushort>(ref Unsafe.AsRef(in first)));
                Vector256<ushort> diff =
                    (Vector256.LoadUnsafe(ref sRef, 0) ^ vF) | (Vector256.LoadUnsafe(ref sRef, 16) ^ vF) |
                    (Vector256.LoadUnsafe(ref sRef, 32) ^ vF) | (Vector256.LoadUnsafe(ref sRef, 48) ^ vF);
                return diff == Vector256<ushort>.Zero;
            }
        }
#endif
        for (nuint k = 1; k < 64; k++)
            if (!AreEqual(in Unsafe.Add(ref slotRef, k), in first))
                return false;
        return true;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompactLeaf64UInt32(ulong leafMask, ref uint srcU, ref uint dstU)
    {
        ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
        nuint outIdx = 0;
        ulong m = leafMask;
        for (nuint off = 0; m != 0UL; off += 8, m >>= 8)
        {
            uint m8 = (uint)m & 0xFFu;
            if (m8 == 0u) continue;
            Vector256<uint> v = Vector256.LoadUnsafe(ref srcU, off);
            Vector256<int> perm = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)m8)).AsByte());
            Avx2.PermuteVar8x32(v, perm.AsUInt32()).StoreUnsafe(ref dstU, outIdx);
            outIdx += (nuint)BitOperations.PopCount(m8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompactLeaf64Byte(ulong leafMask, ref byte srcB, ref byte dstB)
    {
        ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
        nuint outIdx = 0;
        ulong m = leafMask;
        for (nuint off = 0; m != 0UL; off += 8, m >>= 8)
        {
            uint m8 = (uint)m & 0xFFu;
            if (m8 == 0u) continue;
            ulong v8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcB, off));
            Vector128<byte> perm = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)m8)).AsByte();
            Vector128<byte> compacted = Ssse3.Shuffle(Vector128.CreateScalarUnsafe(v8).AsByte(), perm);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstB, outIdx), compacted.AsUInt64().GetElement(0));
            outIdx += (nuint)BitOperations.PopCount(m8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompactLeaf64UInt16(ulong leafMask, ref ushort srcS, ref ushort dstS)
    {
        ref ulong permRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.CompressPerm8);
        Vector128<byte> ones = Vector128.Create((byte)1);
        nuint outIdx = 0;
        ulong m = leafMask;
        for (nuint off = 0; m != 0UL; off += 8, m >>= 8)
        {
            uint m8 = (uint)m & 0xFFu;
            if (m8 == 0u) continue;
            Vector128<ushort> v = Vector128.LoadUnsafe(ref srcS, off);
            Vector128<byte> p8 = Vector128.CreateScalarUnsafe(Unsafe.Add(ref permRef, (nuint)m8)).AsByte();
            Vector128<byte> p2 = p8 + p8;
            Vector128<byte> p16 = Sse2.UnpackLow(p2, p2 + ones);
            Ssse3.Shuffle(v.AsByte(), p16).AsUInt16().StoreUnsafe(ref dstS, outIdx);
            outIdx += (nuint)BitOperations.PopCount(m8);
        }
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome FinalizeOctreeLeaf4(ulong leafMask, Span<T> slotValues, ref TopDownScratch scratch)
    {
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);

        if (leafMask == ulong.MaxValue)
        {
            T first = slotRef;
            if (IsUniformLeaf64(ref slotRef, in first))
                return SubtreeOutcome.Uniform(first);

            ref T fullDst = ref scratch.ReserveValues(64, out uint fvFull);
            slotValues.CopyTo(MemoryMarshal.CreateSpan(ref fullDst, 64));
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvFull));
        }

        int count = Tree64BitOps.PopCount(leafMask);
#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<T>() == 4 && Avx2.IsSupported)
        {
            ref uint dstU = ref Unsafe.As<T, uint>(ref scratch.ReserveValuesWithSlack(count, 8, out uint fvIdxU));
            CompactLeaf64UInt32(leafMask, ref Unsafe.As<T, uint>(ref slotRef), ref dstU);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxU));
        }
        if (Unsafe.SizeOf<T>() == 1 && Ssse3.IsSupported)
        {
            ref byte dstB = ref Unsafe.As<T, byte>(ref scratch.ReserveValuesWithSlack(count, 8, out uint fvIdxB));
            CompactLeaf64Byte(leafMask, ref Unsafe.As<T, byte>(ref slotRef), ref dstB);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxB));
        }
        if (Unsafe.SizeOf<T>() == 2 && Ssse3.IsSupported)
        {
            ref ushort dstS = ref Unsafe.As<T, ushort>(ref scratch.ReserveValuesWithSlack(count, 8, out uint fvIdxS));
            CompactLeaf64UInt16(leafMask, ref Unsafe.As<T, ushort>(ref slotRef), ref dstS);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdxS));
        }
#endif
        ref T dst = ref scratch.ReserveValues(count, out uint fvIdx);
        nuint outScalar = 0;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            Unsafe.Add(ref dst, outScalar++) = Unsafe.Add(ref slotRef, (nuint)(uint)b);
            rem &= rem - 1UL;
        }
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

    // -------------------------------------------------------------------------
    // Pass 4: Direct Octree -> L1 Occupancy Bitmap -> Bitwise Shell Erosion
    //         -> Pruned 2-Level Octree -> Tree64 Shell
    // -------------------------------------------------------------------------

    internal static byte[] FromOctreeShellBytesOwned(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind kind,
        int headerSize,
        Tree64ShellConnectivity connectivity)
    {
        if (levels <= 1)
            return FromOctreeBytesOwned(data, levels, kind, headerSize);

        if (kind == StorageKind.Uniform)
        {
            int cursor = headerSize;
            if (!TryReadOctreeValue(data, ref cursor, out T val))
                throw new FormatException("The source octree encoding is malformed.");
            if (IsZero(in val))
                return BuildUniformOwned(default, levels);

            var uScratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels) >> 2);
            try
            {
                var root = BuildHollowUniformBoxRoot(in val, levels, ref uScratch);
                return FinalizeOwned(ref uScratch, levels, in root);
            }
            finally
            {
                uScratch.Dispose();
            }
        }

        if (kind == StorageKind.Dense)
        {
            if (BitConverter.IsLittleEndian)
            {
                var dense = MemoryMarshal.Cast<byte, T>(data.Slice(headerSize));
                return BuildFromDenseShellOwnedFast(dense, levels, DenseVoxelLayout.Linear, connectivity);
            }
            int count = 1 << (levels * 3);
            var temp = ArrayPool<T>.Shared.Rent(count);
            try
            {
                for (int i = 0; i < count; i++) temp[i] = ReadValueUnchecked(data, (uint)headerSize, (uint)i);
                return BuildFromDenseShellOwnedFast(temp.AsSpan(0, count), levels, DenseVoxelLayout.Linear, connectivity);
            }
            finally
            {
                ArrayPool<T>.Shared.Return(temp);
            }
        }

        if (ShouldUseParallel(levels))
        {
            var pBody = data.Slice(0, data.Length - 1);
            int pRootOffset = pBody.Length - data[data.Length - 1];
            ExecuteOctreeShellParallel(pBody, pRootOffset, levels, connectivity, Span<byte>.Empty, out _, out var owned, allocateOwned: true);
            return owned!;
        }

        int side = 1 << levels;
        int wordsPerRow = side <= 64 ? 1 : (side >> 6);
        int totalWords = side * side * wordsPerRow;

        ulong[]? rentedOcc = null;
        ulong[]? rentedShell = null;
        ulong[]? callerOcc = null;
        ulong[]? callerShell = null;
        if (totalWords > 256 && t_callerScratch is { } cs)
            cs.EnsureOccupancyBitmaps(totalWords, out callerOcc, out callerShell);
        try
        {
            Span<ulong> occ = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (callerOcc ?? (rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords))).AsSpan(0, totalWords);
            occ.Clear();

            var body = data.Slice(0, data.Length - 1);
            int rootOffset = body.Length - data[data.Length - 1];

            if (!FillOccupancyFromOctree(body, rootOffset, levels, 0, 0, 0, side, wordsPerRow, ref MemoryMarshal.GetReference(occ)))
                return BuildUniformOwned(default, levels);

            Span<ulong> shell = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (callerShell ?? (rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords))).AsSpan(0, totalWords);

            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            var scratch = new TopDownScratch(InitialNodeCapacity(levels), Math.Max(64, InitialValueCapacity(levels) >> 2));
            try
            {
                var root = BuildOctreeShellRootSequential(body, rootOffset, levels, side, wordsPerRow, ref MemoryMarshal.GetReference(shell), ref scratch);
                return FinalizeOwned(ref scratch, levels, in root);
            }
            finally
            {
                scratch.Dispose();
            }
        }
        finally
        {
            if (rentedOcc is not null) ArrayPool<ulong>.Shared.Return(rentedOcc);
            if (rentedShell is not null) ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }

    internal static bool TryFromOctreeShellBytes(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind kind,
        int headerSize,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity)
    {
        if (levels <= 1)
            return TryFromOctreeBytes(data, levels, kind, headerSize, destination, out bytesWritten);

        if (kind == StorageKind.Uniform)
        {
            int cursor = headerSize;
            if (!TryReadOctreeValue(data, ref cursor, out T val))
                throw new FormatException("The source octree encoding is malformed.");
            if (IsZero(in val))
                return TryBuildUniform(default, levels, destination, out bytesWritten);

            var uScratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels) >> 2);
            try
            {
                var root = BuildHollowUniformBoxRoot(in val, levels, ref uScratch);
                return FinalizeTry(ref uScratch, levels, in root, destination, out bytesWritten);
            }
            finally
            {
                uScratch.Dispose();
            }
        }

        if (kind == StorageKind.Dense)
        {
            if (BitConverter.IsLittleEndian)
            {
                var dense = MemoryMarshal.Cast<byte, T>(data.Slice(headerSize));
                return TryBuildFromDenseShellFast(dense, levels, destination, out bytesWritten, DenseVoxelLayout.Linear, connectivity);
            }
            int count = 1 << (levels * 3);
            var temp = ArrayPool<T>.Shared.Rent(count);
            try
            {
                for (int i = 0; i < count; i++) temp[i] = ReadValueUnchecked(data, (uint)headerSize, (uint)i);
                return TryBuildFromDenseShellFast(temp.AsSpan(0, count), levels, destination, out bytesWritten, DenseVoxelLayout.Linear, connectivity);
            }
            finally
            {
                ArrayPool<T>.Shared.Return(temp);
            }
        }

        if (ShouldUseParallel(levels))
        {
            var pBody = data.Slice(0, data.Length - 1);
            int pRootOffset = pBody.Length - data[data.Length - 1];
            return ExecuteOctreeShellParallel(pBody, pRootOffset, levels, connectivity, destination, out bytesWritten, out _, allocateOwned: false);
        }

        int side = 1 << levels;
        int wordsPerRow = side <= 64 ? 1 : (side >> 6);
        int totalWords = side * side * wordsPerRow;

        ulong[]? rentedOcc = null;
        ulong[]? rentedShell = null;
        ulong[]? callerOcc = null;
        ulong[]? callerShell = null;
        if (totalWords > 256 && t_callerScratch is { } cs)
            cs.EnsureOccupancyBitmaps(totalWords, out callerOcc, out callerShell);
        try
        {
            Span<ulong> occ = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (callerOcc ?? (rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords))).AsSpan(0, totalWords);
            occ.Clear();

            var body = data.Slice(0, data.Length - 1);
            int rootOffset = body.Length - data[data.Length - 1];

            if (!FillOccupancyFromOctree(body, rootOffset, levels, 0, 0, 0, side, wordsPerRow, ref MemoryMarshal.GetReference(occ)))
                return TryBuildUniform(default, levels, destination, out bytesWritten);

            Span<ulong> shell = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (callerShell ?? (rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords))).AsSpan(0, totalWords);

            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            var scratch = new TopDownScratch(InitialNodeCapacity(levels), Math.Max(64, InitialValueCapacity(levels) >> 2));
            try
            {
                var root = BuildOctreeShellRootSequential(body, rootOffset, levels, side, wordsPerRow, ref MemoryMarshal.GetReference(shell), ref scratch);
                return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
            }
            finally
            {
                scratch.Dispose();
            }
        }
        finally
        {
            if (rentedOcc is not null) ArrayPool<ulong>.Shared.Return(rentedOcc);
            if (rentedShell is not null) ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }

    // Analytical hollow-cube builder for Uniform(v != 0) Octrees at levels >= 2 (zero dense buffer, skips entire interior in O(1)!).
    private static SubtreeOutcome BuildHollowUniformBoxRoot(in T val, int levels, ref TopDownScratch scratch)
    {
        int side = 1 << levels;
        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);
        return BuildHollowUniformBoxNode(in val, 0, 0, 0, side, rootShift, rootMask, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildHollowUniformBoxNode(
        in T val, int bx, int by, int bz, int volumeSide,
        int childShift, ulong activeMask, ref TopDownScratch scratch)
    {
        int nodeSide = 4 << childShift;
        // Strictly inside [1 .. volumeSide - 2]^3 -> completely hollow (Empty)!
        if (bx > 0 && by > 0 && bz > 0 &&
            bx + nodeSide < volumeSide && by + nodeSide < volumeSide && bz + nodeSide < volumeSide)
            return SubtreeOutcome.Empty;

        if (childShift == 0)
        {
            ulong leafMask = 0UL;
            int b = 0;
            int last = volumeSide - 1;
            for (int dx = 0; dx < 4; dx++)
            {
                bool onX = (bx + dx) == 0 || (bx + dx) == last;
                for (int dy = 0; dy < 4; dy++)
                {
                    bool onXY = onX || (by + dy) == 0 || (by + dy) == last;
                    for (int dz = 0; dz < 4; dz++, b++)
                    {
                        if (onXY || (bz + dz) == 0 || (bz + dz) == last)
                            leafMask |= 1UL << b;
                    }
                }
            }
            if (leafMask == 0UL) return SubtreeOutcome.Empty;
            if (leafMask == ulong.MaxValue) return SubtreeOutcome.Uniform(val);

            int count = Tree64BitOps.PopCount(leafMask);
            ref T dst = ref scratch.ReserveValues(count, out uint fvIdx);
            MemoryMarshal.CreateSpan(ref dst, count).Fill(val);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask2 = 0UL;
        int step = 1 << childShift;
        int nextShift = childShift - 2;

        ulong rem = activeMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            rem &= rem - 1UL;
            int nx = bx + ((b >> 4) & 3) * step;
            int ny = by + ((b >> 2) & 3) * step;
            int nz = bz + (b & 3) * step;

            // Entire child strictly inside [1..volumeSide-2]^3 -> skip!
            if (nx > 0 && ny > 0 && nz > 0 &&
                nx + step < volumeSide && ny + step < volumeSide && nz + step < volumeSide)
                continue;

            var outcome = BuildHollowUniformBoxNode(in val, nx, ny, nz, volumeSide, nextShift, Tree64Codec.FullActiveMask, ref scratch);
            if (outcome.Kind == SubtreeKind.Node)
            {
                subMask |= 1UL << b;
                readyChildren[readyChildCount++] = outcome.Node;
            }
            else if (outcome.Kind == SubtreeKind.Uniform)
            {
                leafMask2 |= 1UL << b;
                leafValues[b] = outcome.UniformValue;
            }
        }

        return FinalizeInternalNode(subMask, leafMask2, activeMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    // Stage 1: Direct Octree -> 3D Occupancy Bitmap (Pass 4B: Tier-1 zero-stackalloc occupancy decode + pure-GPR SWAR + Z-paired RMWs).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool FillOccupancyFromOctree(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int octLevel,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ref ulong occRef)
    {
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int bodyLen = body.Length;
        nuint uWpr = (nuint)(uint)wordsPerRow;
        nuint uPlane = (nuint)(uint)(side * wordsPerRow);
        return FillOccupancyFromOctreeCore(ref bodyRef, bodyLen, nodeOffset, octLevel, bx, by, bz, side, uPlane, uWpr, ref occRef);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FillOccupancyFromOctreeCore(
        ref byte bodyRef,
        int bodyLen,
        int nodeOffset,
        int octLevel,
        int bx, int by, int bz,
        int side,
        nuint uPlane,
        nuint uWpr,
        ref ulong occRef)
    {
        if (octLevel == 2)
        {
            nuint baseRow = (nuint)(uint)bx * uPlane + (nuint)(uint)by * uWpr + (nuint)(uint)(bz >> 6);
            return FillOccupancyOctLevel2(ref bodyRef, bodyLen, nodeOffset, baseRow, bz & 63, uPlane, uWpr, ref occRef);
        }
        if (octLevel == 1)
        {
            nuint row = (nuint)(uint)bx * uPlane + (nuint)(uint)by * uWpr + (nuint)(uint)(bz >> 6);
            return FillOccupancyLeaf2x2x2At(ref bodyRef, bodyLen, nodeOffset, row, bz & 63, uPlane, uWpr, ref occRef);
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Tree64OctreeDist8 dists);
        ref uint distsRef = ref Unsafe.As<Tree64OctreeDist8, uint>(ref dists);
#else
        Span<uint> dists = stackalloc uint[8];
        ref uint distsRef = ref MemoryMarshal.GetReference(dists);
#endif
        byte uniformMask = DecodeOctreeOccupancyNode(ref bodyRef, bodyLen, nodeOffset, out byte solidUniformMask, ref distsRef);
        if (uniformMask == 0xFF && solidUniformMask == 0)
            return false;

        int nextLevel = octLevel - 1;
        int half = 1 << nextLevel;
        bool any = false;

        if (nextLevel == 2)
        {
            // octLevel == 3 (8x8x8): bz is a multiple of 8, so all 8 children share (bz >> 6) -> zero multiplies!
            nuint base0 = (nuint)(uint)bx * uPlane + (nuint)(uint)by * uWpr + (nuint)(uint)(bz >> 6);
            int bitShift0 = bz & 63;
            nuint plane4 = uPlane * 4;
            nuint wpr4 = uWpr * 4;
            int wprInt = (int)uWpr;

            for (int c = 0; c < 8; c++)
            {
                if ((uniformMask & (1 << c)) != 0)
                {
                    if ((solidUniformMask & (1 << c)) != 0)
                    {
                        FillOccupancySolidCube(ref occRef,
                            bx + (c & 4), by + ((c & 2) << 1), bz + ((c & 1) << 2),
                            4, side, wprInt);
                        any = true;
                    }
                }
                else
                {
                    int childOffset = nodeOffset - (int)Unsafe.Add(ref distsRef, (nuint)(uint)c);
                    nuint baseRow = base0 + ((c & 4) != 0 ? plane4 : 0) + ((c & 2) != 0 ? wpr4 : 0);
                    int bitShift = bitShift0 + ((c & 1) << 2);
                    if (FillOccupancyOctLevel2(ref bodyRef, bodyLen, childOffset, baseRow, bitShift, uPlane, uWpr, ref occRef))
                        any = true;
                }
            }
            return any;
        }

        int shiftX = octLevel - 3;
        int shiftY = octLevel - 2;
        int wprI = (int)uWpr;

        for (int c = 0; c < 8; c++)
        {
            int cx = bx + ((c & 4) << shiftX);
            int cy = by + ((c & 2) << shiftY);
            int cz = bz + ((c & 1) << nextLevel);

            if ((uniformMask & (1 << c)) != 0)
            {
                if ((solidUniformMask & (1 << c)) != 0)
                {
                    FillOccupancySolidCube(ref occRef, cx, cy, cz, half, side, wprI);
                    any = true;
                }
            }
            else
            {
                int childOffset = nodeOffset - (int)Unsafe.Add(ref distsRef, (nuint)(uint)c);
                if (FillOccupancyFromOctreeCore(ref bodyRef, bodyLen, childOffset, nextLevel, cx, cy, cz, side, uPlane, uWpr, ref occRef))
                    any = true;
            }
        }
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte DecodeOctreeOccupancyNode(
        ref byte bodyRef,
        int bodyLen,
        int nodeOffset,
        out byte solidUniformMask,
        ref uint distsRef)
    {
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
        int cursor = nodeOffset + 1;

        if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0UL)
            {
                ulong nzBytes = (packed + 0x7F7F7F7F7F7F7F7FUL) & 0x8080808080808080UL;
                solidUniformMask = (byte)(((nzBytes * 0x0002040810204081UL) >> 56) & uniformMask);
                if (uniformMask != 0xFF)
                {
                    uint nonUnif = (uint)(~uniformMask) & 0xFFu;
                    while (nonUnif != 0u)
                    {
                        int c = Tree64BitOps.TrailingZeroCount(nonUnif);
                        nonUnif &= nonUnif - 1u;
                        Unsafe.Add(ref distsRef, (nuint)(uint)c) = (uint)((packed >> (c << 3)) & 0xFFUL);
                    }
                }
                return uniformMask;
            }
        }

        solidUniformMask = DecodeOctreeOccupancyNodeSlow(ref bodyRef, bodyLen, cursor, uniformMask, ref distsRef);
        return uniformMask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte DecodeOctreeOccupancyNodeSlow(
        ref byte bodyRef,
        int bodyLen,
        int cursor,
        byte uniformMask,
        ref uint distsRef)
    {
        nuint cur = (nuint)(uint)cursor;
        uint solid = 0u;
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(bodyLen - cursor) >= 16u)
        {
            uint cont16 = Vector128.LoadUnsafe(ref bodyRef, cur).ExtractMostSignificantBits();
            if ((cont16 & (cont16 << 1)) == 0u)
            {
                for (int c = 0; c < 8; c++)
                {
                    if ((uniformMask & (1 << c)) != 0)
                    {
                        uint b0 = Unsafe.Add(ref bodyRef, cur);
                        cur += 1u + (b0 >> 7);
                        if (b0 != 0u) solid |= 1u << c;
                    }
                    else
                    {
                        Unsafe.Add(ref distsRef, (nuint)(uint)c) = ReadVarUInt1Or2Branchless(ref bodyRef, ref cur);
                    }
                }
                return (byte)solid;
            }
        }
#endif
        for (int c = 0; c < 8; c++)
        {
            if ((uniformMask & (1 << c)) != 0)
            {
                uint b0 = Unsafe.Add(ref bodyRef, cur++);
                if (b0 != 0u)
                {
                    solid |= 1u << c;
                    if (b0 >= 0x80u)
                        while (Unsafe.Add(ref bodyRef, cur++) >= 0x80u) { }
                }
            }
            else
            {
                Unsafe.Add(ref distsRef, (nuint)(uint)c) = ReadVarUIntTrusted(ref bodyRef, ref cur);
            }
        }
        return (byte)solid;
    }

    // Register-paired 4x4x4 octree occupancy filler (MEM-15/SIMD-16/JIT-03b):
    // Pure-GPR SWAR non-zero mask + Z-pair (0,1)/(2,3)/(4,5)/(6,7) nibble merge cuts occ[] RMWs 32 -> 16 with zero store-forwarding stalls!
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FillOccupancyOctLevel2(
        ref byte bodyRef,
        int bodyLen,
        int nodeOffset,
        nuint baseRow,
        int bitShift,
        nuint uPlane,
        nuint uWpr,
        ref ulong occRef)
    {
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
        int cursor = nodeOffset + 1;

        if (!BitConverter.IsLittleEndian || (uint)(bodyLen - cursor) < 8u)
            return FillOccupancyOctLevel2Slow(ref bodyRef, bodyLen, nodeOffset, uniformMask, baseRow, bitShift, uPlane, uWpr, ref occRef);

        ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
        if ((packed & 0x8080808080808080UL) != 0UL)
            return FillOccupancyOctLevel2Slow(ref bodyRef, bodyLen, nodeOffset, uniformMask, baseRow, bitShift, uPlane, uWpr, ref occRef);

        if (uniformMask == 0xFF && packed == 0UL)
            return false;

        bool any = false;
        uint uMask = uniformMask;
        nuint r = baseRow;
        nuint stepY = uWpr * 2;
        nuint stepX = (uPlane - uWpr) * 2;
#if NET10_0_OR_GREATER
        ref ushort lutRef = ref MemoryMarshal.GetArrayDataReference(Tree64OctreeTables.Spread2To4Lut);
#else
        ref ushort lutRef = ref Tree64OctreeTables.Spread2To4Lut[0];
#endif

        for (int p = 0; p < 4; p++, packed >>= 16, uMask >>= 2)
        {
            byte tok0 = (byte)packed;
            uint nz0 = (uMask & 1u) != 0u
                ? (tok0 != 0 ? 0xFFu : 0u)
                : ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, nodeOffset - tok0);

            byte tok1 = (byte)(packed >> 8);
            uint nz1 = (uMask & 2u) != 0u
                ? (tok1 != 0 ? 0xFFu : 0u)
                : ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, nodeOffset - tok1);

            if ((nz0 | nz1) != 0u)
            {
                uint merged = Unsafe.Add(ref lutRef, (nuint)nz0) | ((uint)Unsafe.Add(ref lutRef, (nuint)nz1) << 2);
                Unsafe.Add(ref occRef, r) |= (ulong)(merged & 0xFu) << bitShift;
                Unsafe.Add(ref occRef, r + uWpr) |= (ulong)((merged >> 4) & 0xFu) << bitShift;
                Unsafe.Add(ref occRef, r + uPlane) |= (ulong)((merged >> 8) & 0xFu) << bitShift;
                Unsafe.Add(ref occRef, r + uPlane + uWpr) |= (ulong)(merged >> 12) << bitShift;
                any = true;
            }

            r += (p & 1) == 0 ? stepY : stepX;
        }
        return any;
    }

    // Zero-decode canonical LEB128 occupancy filler with Z-pair merge (ALG-05/MEM-15): a canonical varint is 0 iff its first byte == 0!
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FillOccupancyOctLevel2Slow(
        ref byte bodyRef,
        int bodyLen,
        int nodeOffset,
        byte uniformMask,
        nuint baseRow,
        int bitShift,
        nuint uPlane,
        nuint uWpr,
        ref ulong occRef)
    {
        nuint cur = (nuint)(uint)(nodeOffset + 1);
        bool any = false;
        nuint rBase = baseRow;
        uint uMask = uniformMask;
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(bodyLen - (nodeOffset + 1)) >= 16u)
        {
            uint cont16 = Vector128.LoadUnsafe(ref bodyRef, cur).ExtractMostSignificantBits();
            if ((cont16 & (cont16 << 1)) == 0u)
            {
                for (int dx2 = 0; dx2 < 2; dx2++, rBase += uPlane * 2)
                {
                    for (int dy2 = 0; dy2 < 2; dy2++, uMask >>= 2)
                    {
                        uint nz0;
                        if ((uMask & 1u) != 0u)
                        {
                            uint b0 = Unsafe.Add(ref bodyRef, cur);
                            cur += 1u + (b0 >> 7);
                            nz0 = b0 != 0u ? 0xFFu : 0u;
                        }
                        else
                        {
                            int childOffset = nodeOffset - (int)ReadVarUInt1Or2Branchless(ref bodyRef, ref cur);
                            nz0 = ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, childOffset);
                        }

                        uint nz1;
                        if ((uMask & 2u) != 0u)
                        {
                            uint b0 = Unsafe.Add(ref bodyRef, cur);
                            cur += 1u + (b0 >> 7);
                            nz1 = b0 != 0u ? 0xFFu : 0u;
                        }
                        else
                        {
                            int childOffset = nodeOffset - (int)ReadVarUInt1Or2Branchless(ref bodyRef, ref cur);
                            nz1 = ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, childOffset);
                        }

                        if ((nz0 | nz1) == 0u)
                            continue;

                        nuint r = dy2 == 0 ? rBase : rBase + uWpr * 2;
                        uint m00 = (nz0 & 3u) | ((nz1 & 3u) << 2);
                        uint m01 = ((nz0 >> 2) & 3u) | (((nz1 >> 2) & 3u) << 2);
                        uint m10 = ((nz0 >> 4) & 3u) | (((nz1 >> 4) & 3u) << 2);
                        uint m11 = (nz0 >> 6) | ((nz1 >> 6) << 2);

                        Unsafe.Add(ref occRef, r) |= (ulong)m00 << bitShift;
                        Unsafe.Add(ref occRef, r + uWpr) |= (ulong)m01 << bitShift;
                        Unsafe.Add(ref occRef, r + uPlane) |= (ulong)m10 << bitShift;
                        Unsafe.Add(ref occRef, r + uPlane + uWpr) |= (ulong)m11 << bitShift;
                        any = true;
                    }
                }
                return any;
            }
        }
#endif

        for (int dx2 = 0; dx2 < 2; dx2++, rBase += uPlane * 2)
        {
            for (int dy2 = 0; dy2 < 2; dy2++, uMask >>= 2)
            {
                uint nz0;
                if ((uMask & 1u) != 0u)
                {
                    uint b0 = Unsafe.Add(ref bodyRef, cur++);
                    if (b0 != 0u)
                    {
                        if (b0 >= 0x80u)
                            while (Unsafe.Add(ref bodyRef, cur++) >= 0x80u) { }
                        nz0 = 0xFFu;
                    }
                    else nz0 = 0u;
                }
                else
                {
                    int childOffset = nodeOffset - (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
                    nz0 = ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, childOffset);
                }

                uint nz1;
                if ((uMask & 2u) != 0u)
                {
                    uint b0 = Unsafe.Add(ref bodyRef, cur++);
                    if (b0 != 0u)
                    {
                        if (b0 >= 0x80u)
                            while (Unsafe.Add(ref bodyRef, cur++) >= 0x80u) { }
                        nz1 = 0xFFu;
                    }
                    else nz1 = 0u;
                }
                else
                {
                    int childOffset = nodeOffset - (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
                    nz1 = ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, childOffset);
                }

                if ((nz0 | nz1) == 0u)
                    continue;

                nuint r = dy2 == 0 ? rBase : rBase + uWpr * 2;
                uint m00 = (nz0 & 3u) | ((nz1 & 3u) << 2);
                uint m01 = ((nz0 >> 2) & 3u) | (((nz1 >> 2) & 3u) << 2);
                uint m10 = ((nz0 >> 4) & 3u) | (((nz1 >> 4) & 3u) << 2);
                uint m11 = (nz0 >> 6) | ((nz1 >> 6) << 2);

                Unsafe.Add(ref occRef, r) |= (ulong)m00 << bitShift;
                Unsafe.Add(ref occRef, r + uWpr) |= (ulong)m01 << bitShift;
                Unsafe.Add(ref occRef, r + uPlane) |= (ulong)m10 << bitShift;
                Unsafe.Add(ref occRef, r + uPlane + uWpr) |= (ulong)m11 << bitShift;
                any = true;
            }
        }
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadLeaf2x2x2NonZeroMaskFast(ref byte bodyRef, int bodyLen, int nodeOffset)
    {
        int cursor = nodeOffset + 1;
        if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0UL)
            {
                // Pure-GPR 4-op SWAR non-zero mask: zero XMM transfers, zero branches, zero bit collisions mod 7 (SIMD-16)!
                ulong nzBytes = (packed + 0x7F7F7F7F7F7F7F7FUL) & 0x8080808080808080UL;
                return (uint)((nzBytes * 0x0002040810204081UL) >> 56);
            }
        }
        return ReadLeaf2x2x2NonZeroMaskSlow(ref bodyRef, bodyLen, cursor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FillOccupancyLeaf2x2x2At(
        ref byte bodyRef, int bodyLen, int nodeOffset, nuint row, int shift,
        nuint uPlane, nuint uWpr, ref ulong occRef)
    {
        uint nz = ReadLeaf2x2x2NonZeroMaskFast(ref bodyRef, bodyLen, nodeOffset);
        if (nz == 0u) return false;

        // Branchless L1D ORs eliminate 4 unpredictable 50/50 surface branches per 2x2x2 leaf (JIT-13).
        Unsafe.Add(ref occRef, row) |= (ulong)(nz & 3u) << shift;
        Unsafe.Add(ref occRef, row + uWpr) |= (ulong)((nz >> 2) & 3u) << shift;
        Unsafe.Add(ref occRef, row + uPlane) |= (ulong)((nz >> 4) & 3u) << shift;
        Unsafe.Add(ref occRef, row + uPlane + uWpr) |= (ulong)(nz >> 6) << shift;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadLeaf2x2x2NonZeroMaskSlow(ref byte bodyRef, int bodyLen, int cursor)
    {
        nuint cur = (nuint)(uint)cursor;
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(bodyLen - cursor) >= 16u)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref bodyRef, cur);
            uint cont16 = v.ExtractMostSignificantBits();
            uint starts = (~(cont16 << 1)) & 0xFFFFu;
            // All 8 start bytes have bit 7 == 1 (>= 0x80 != 0) -> all 8 voxels are solid!
            if (starts == 0x5555u)
                return 0xFFu;
            if (BitOperations.PopCount(starts) >= 8)
            {
                uint nonZero = (~Vector128.Equals(v, Vector128<byte>.Zero).ExtractMostSignificantBits()) & 0xFFFFu;
                if ((starts & nonZero) == 0u)
                    return 0u;
                uint s = starts;
                uint nzFast = 0u;
                uint b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 1u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 2u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 4u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 8u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 16u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 32u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 64u : 0u; s ^= b;
                b = s & (0u - s); nzFast |= (nonZero & b) != 0u ? 128u : 0u;
                return nzFast;
            }
        }
#endif
        uint nz = 0u;
        for (int g = 0; g < 8; g++)
        {
            uint b0 = Unsafe.Add(ref bodyRef, cur++);
            if (b0 != 0u)
            {
                nz |= 1u << g;
                if (b0 >= 0x80u)
                {
                    while (Unsafe.Add(ref bodyRef, cur++) >= 0x80u) { }
                }
            }
        }
        return nz;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillOccupancySolidCube(
        ref ulong occRef, int bx, int by, int bz, int size, int side, int wordsPerRow)
    {
        int planeWords = side * wordsPerRow;
        if (size <= 64)
        {
            ulong zMask = size == 64 ? ulong.MaxValue : (((1UL << size) - 1UL) << (bz & 63));
            int wz = bz >> 6;
            nuint uWpr = (nuint)(uint)wordsPerRow;
            nuint uPlane = (nuint)(uint)planeWords;
            nuint xBase = (nuint)(uint)(bx * planeWords + by * wordsPerRow + wz);
            for (int dx = 0; dx < size; dx++, xBase += uPlane)
            {
                nuint r = xBase;
                for (int dy = 0; dy < size; dy++, r += uWpr)
                    Unsafe.Add(ref occRef, r) |= zMask;
            }
            return;
        }

        // size >= 128: whole ulong words along Z!
        int wStart = bz >> 6;
        int wCount = size >> 6;
        for (int dx = 0; dx < size; dx++)
        {
            int xBase = (bx + dx) * planeWords;
            for (int dy = 0; dy < size; dy++)
            {
                nuint rowBase = (nuint)(uint)(xBase + (by + dy) * wordsPerRow + wStart);
                for (int w = 0; w < wCount; w++)
                    Unsafe.Add(ref occRef, rowBase + (nuint)(uint)w) = ulong.MaxValue;
            }
        }
    }

    // Stage 3: Pruned 2-Level-Per-Step Octree -> Tree64 Shell Emission masked by shell[]!
    // For sequential levels 5..7 (32^3, 64^3 ConvertBatch, 128^3), builds brickSummary via AVX2 to skip empty 16^3/4^3 subtrees (ALG-04).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe SubtreeOutcome BuildOctreeShellRootSequential(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        int side,
        int wordsPerRow,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if (levels >= 5 && levels <= 7)
        {
            int bSide = side >> 4;
            int summaryCount = bSide * bSide * bSide;
            ulong* summaryBuf = stackalloc ulong[summaryCount];
            BuildBrickSummaryRange(ref shRef, ref Unsafe.AsRef<ulong>(summaryBuf), side, wordsPerRow, 0, side);

            if ((levels & 1) == 0)
                return BuildOctreeShellPairNodePruned(body, rootOffset, levels, 0, 0, 0, side, wordsPerRow, summaryBuf, bSide, ref shRef, ref scratch);

            return BuildOctreeShellOddRootPruned(body, rootOffset, levels, side, wordsPerRow, summaryBuf, bSide, ref shRef, ref scratch);
        }

        return BuildOctreeShellRoot(body, rootOffset, levels, side, wordsPerRow, ref shRef, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe SubtreeOutcome BuildOctreeShellOddRootPruned(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        int side,
        int wordsPerRow,
        ulong* brickSummary,
        int bSide,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        Span<T> rootVals = stackalloc T[8];
        Span<uint> rootDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[8];
        Span<T> leafValues = stackalloc T[64];
        byte rootUniform = DecodeOctreeNode(body, rootOffset, rootVals, rootDists);

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        var slots = Tree64LookupTables.OddRootSlots;
        int half = side >> 1;
        int childOctLevel = levels - 1;

        for (int o = 0; o < 8; o++)
        {
            int b = slots[o];
            int nx = (o >> 2) != 0 ? half : 0;
            int ny = ((o >> 1) & 1) != 0 ? half : 0;
            int nz = (o & 1) != 0 ? half : 0;

            SubtreeOutcome outcome;
            if (childOctLevel == 4)
            {
                ulong bm = brickSummary[o];
                if (bm == 0UL) continue;
                if ((rootUniform & (1 << o)) != 0)
                {
                    if (IsZero(in rootVals[o])) continue;
                    outcome = BuildUniformMaskedBlock16(in rootVals[o], nx, ny, nz, side, wordsPerRow, bm, ref shRef, ref scratch);
                }
                else
                {
                    int childOffset = rootOffset - (int)rootDists[o];
                    outcome = BuildOctreeShellBlock16(body, childOffset, nx, ny, nz, side, wordsPerRow, bm, ref shRef, ref scratch);
                }
            }
            else if ((rootUniform & (1 << o)) != 0)
            {
                if (IsZero(in rootVals[o])) continue;
                outcome = BuildUniformMaskedSubtreePruned(in rootVals[o], nx, ny, nz, childOctLevel - 2, side, wordsPerRow, brickSummary, bSide, ref shRef, ref scratch);
            }
            else
            {
                int childOffset = rootOffset - (int)rootDists[o];
                outcome = BuildOctreeShellPairNodePruned(body, childOffset, childOctLevel, nx, ny, nz, side, wordsPerRow, brickSummary, bSide, ref shRef, ref scratch);
            }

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

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.OddRootActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeShellRoot(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        int side,
        int wordsPerRow,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if ((levels & 1) == 0)
            return BuildOctreeShellPairNode(body, rootOffset, levels, 0, 0, 0, side, wordsPerRow, ref shRef, ref scratch);

        Span<T> rootVals = stackalloc T[8];
        Span<uint> rootDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[8];
        Span<T> leafValues = stackalloc T[64];
        byte rootUniform = DecodeOctreeNode(body, rootOffset, rootVals, rootDists);

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        var slots = Tree64LookupTables.OddRootSlots;
        int half = side >> 1;
        int childOctLevel = levels - 1;

        for (int o = 0; o < 8; o++)
        {
            int b = slots[o];
            int nx = (o >> 2) != 0 ? half : 0;
            int ny = ((o >> 1) & 1) != 0 ? half : 0;
            int nz = (o & 1) != 0 ? half : 0;

            SubtreeOutcome outcome;
            if ((rootUniform & (1 << o)) != 0)
            {
                if (IsZero(in rootVals[o])) continue;
                outcome = BuildUniformMaskedSubtree(in rootVals[o], nx, ny, nz, childOctLevel - 2, side, wordsPerRow, ref shRef, ref scratch);
            }
            else
            {
                int childOffset = rootOffset - (int)rootDists[o];
                outcome = BuildOctreeShellPairNode(body, childOffset, childOctLevel, nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch);
            }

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

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.OddRootActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeShellPairNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int octLevel,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if (octLevel == 2)
            return BuildOctreeShellLeaf4(body, nodeOffset, bx, by, bz, side, wordsPerRow, ref shRef, ref scratch);

        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        Span<int> childOffsets = stackalloc int[64];
        Span<T> uniformChildVals = stackalloc T[64];
        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        byte pUniform = DecodeOctreeNode(body, nodeOffset, pVals, pDists);

        ulong branchMask = 0UL;
        ulong uniformSolidMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++)
        {
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                if (!IsZero(in v))
                {
                    uniformSolidMask |= octMasks[o];
                    uniformChildVals[bBase] = v;
                    uniformChildVals[bBase + 1] = v;
                    uniformChildVals[bBase + 4] = v;
                    uniformChildVals[bBase + 5] = v;
                    uniformChildVals[bBase + 16] = v;
                    uniformChildVals[bBase + 17] = v;
                    uniformChildVals[bBase + 20] = v;
                    uniformChildVals[bBase + 21] = v;
                }
            }
            else
            {
                int cOff = nodeOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (!IsZero(in gVals[g]))
                        {
                            uniformSolidMask |= 1UL << b;
                            uniformChildVals[b] = gVals[g];
                        }
                    }
                    else
                    {
                        branchMask |= 1UL << b;
                        childOffsets[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }

        ulong active = branchMask | uniformSolidMask;
        if (active == 0UL)
            return SubtreeOutcome.Empty;

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int nextOctLevel = octLevel - 2;
        int childSide = 1 << nextOctLevel;

        // Walk active slots in strictly ascending 0..63 order!
        ulong rem = active;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int nx = bx + ((b >> 4) & 3) * childSide;
            int ny = by + ((b >> 2) & 3) * childSide;
            int nz = bz + (b & 3) * childSide;

            SubtreeOutcome outcome;
            if ((branchMask & bit) != 0UL)
            {
                outcome = nextOctLevel == 2
                    ? BuildOctreeShellLeaf4(body, childOffsets[b], nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch)
                    : BuildOctreeShellPairNode(body, childOffsets[b], nextOctLevel, nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch);
            }
            else
            {
                outcome = BuildUniformMaskedSubtree(in uniformChildVals[b], nx, ny, nz, nextOctLevel - 2, side, wordsPerRow, ref shRef, ref scratch);
            }

            if (outcome.Kind == SubtreeKind.Node)
            {
                subMask |= bit;
                readyChildren[readyChildCount++] = outcome.Node;
            }
            else if (outcome.Kind == SubtreeKind.Uniform)
            {
                leafMask |= bit;
                leafValues[b] = outcome.UniformValue;
            }
        }

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    // Pruned 16x16x16 (octLevel == 4) Octree Shell builder using coarse 4x4x4 brickSummary mask (ALG-04):
    // skips decoding hollow interior level-3 octree nodes and visits only non-empty 4x4x4 bricks via TZCNT!
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeShellBlock16(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ulong brickMask,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if (brickMask == 0UL)
            return SubtreeOutcome.Empty;

        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        Span<int> childOffsets = stackalloc int[64];
        Span<T> uniformChildVals = stackalloc T[64];
        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        byte pUniform = DecodeOctreeNode(body, nodeOffset, pVals, pDists);

        ulong branchMask = 0UL;
        ulong uniformSolidMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++)
        {
            ulong octBricks = brickMask & octMasks[o];
            if (octBricks == 0UL)
                continue;

            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                if (!IsZero(in v))
                {
                    uniformSolidMask |= octBricks;
                    ulong fillRem = octBricks;
                    while (fillRem != 0UL)
                    {
                        int fb = Tree64BitOps.TrailingZeroCount(fillRem);
                        uniformChildVals[fb] = v;
                        fillRem &= fillRem - 1UL;
                    }
                }
            }
            else
            {
                int cOff = nodeOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    ulong bit = 1UL << b;
                    if ((octBricks & bit) == 0UL)
                        continue;

                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (!IsZero(in gVals[g]))
                        {
                            uniformSolidMask |= bit;
                            uniformChildVals[b] = gVals[g];
                        }
                    }
                    else
                    {
                        branchMask |= bit;
                        childOffsets[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }

        ulong active = branchMask | uniformSolidMask;
        if (active == 0UL)
            return SubtreeOutcome.Empty;

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        ulong rem = active;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int nx = bx + ((b >> 4) & 3) * 4;
            int ny = by + ((b >> 2) & 3) * 4;
            int nz = bz + (b & 3) * 4;

            SubtreeOutcome outcome;
            if ((branchMask & bit) != 0UL)
            {
                outcome = BuildOctreeShellLeaf4(body, childOffsets[b], nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch);
            }
            else
            {
                outcome = BuildUniformMaskedLeaf4(in uniformChildVals[b], nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch);
            }

            if (outcome.Kind == SubtreeKind.Node)
            {
                subMask |= bit;
                readyChildren[readyChildCount++] = outcome.Node;
            }
            else if (outcome.Kind == SubtreeKind.Uniform)
            {
                leafMask |= bit;
                leafValues[b] = outcome.UniformValue;
            }
        }

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe SubtreeOutcome BuildOctreeShellPairNodePruned(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int octLevel,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ulong* brickSummary,
        int bSide,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if (octLevel == 4)
        {
            int bIdx = ((bx >> 4) * bSide + (by >> 4)) * bSide + (bz >> 4);
            return BuildOctreeShellBlock16(body, nodeOffset, bx, by, bz, side, wordsPerRow, brickSummary[bIdx], ref shRef, ref scratch);
        }
        if (octLevel == 2)
            return BuildOctreeShellLeaf4(body, nodeOffset, bx, by, bz, side, wordsPerRow, ref shRef, ref scratch);

        // For octLevel == 6 (64x64x64 subtree), compute 64-bit mask of non-empty 16^3 child blocks upfront (64 L1D loads)!
        ulong childBlockMask = ulong.MaxValue;
        if (octLevel == 6)
        {
            int bx16Base = bx >> 4;
            int by16Base = by >> 4;
            int bz16Base = bz >> 4;
            int bPlane = bSide * bSide;
            ulong m = 0UL;
            int slot = 0;
            for (int dx = 0; dx < 4; dx++)
            {
                int xOff = (bx16Base + dx) * bPlane;
                for (int dy = 0; dy < 4; dy++)
                {
                    int xyOff = xOff + (by16Base + dy) * bSide + bz16Base;
                    if (brickSummary[xyOff] != 0UL) m |= 1UL << slot;
                    if (brickSummary[xyOff + 1] != 0UL) m |= 1UL << (slot + 1);
                    if (brickSummary[xyOff + 2] != 0UL) m |= 1UL << (slot + 2);
                    if (brickSummary[xyOff + 3] != 0UL) m |= 1UL << (slot + 3);
                    slot += 4;
                }
            }
            if (m == 0UL)
                return SubtreeOutcome.Empty;
            childBlockMask = m;
        }

        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        Span<int> childOffsets = stackalloc int[64];
        Span<T> uniformChildVals = stackalloc T[64];
        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        byte pUniform = DecodeOctreeNode(body, nodeOffset, pVals, pDists);

        ulong branchMask = 0UL;
        ulong uniformSolidMask = 0UL;
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++)
        {
            ulong octBlocks = childBlockMask & octMasks[o];
            if (octBlocks == 0UL)
                continue;

            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                if (!IsZero(in v))
                {
                    uniformSolidMask |= octBlocks;
                    ulong fillRem = octBlocks;
                    while (fillRem != 0UL)
                    {
                        int fb = Tree64BitOps.TrailingZeroCount(fillRem);
                        uniformChildVals[fb] = v;
                        fillRem &= fillRem - 1UL;
                    }
                }
            }
            else
            {
                int cOff = nodeOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    ulong bit = 1UL << b;
                    if ((octBlocks & bit) == 0UL)
                        continue;

                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (!IsZero(in gVals[g]))
                        {
                            uniformSolidMask |= bit;
                            uniformChildVals[b] = gVals[g];
                        }
                    }
                    else
                    {
                        branchMask |= bit;
                        childOffsets[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }

        ulong active = branchMask | uniformSolidMask;
        if (active == 0UL)
            return SubtreeOutcome.Empty;

        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int nextOctLevel = octLevel - 2;
        int childSide = 1 << nextOctLevel;

        ulong rem = active;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int nx = bx + ((b >> 4) & 3) * childSide;
            int ny = by + ((b >> 2) & 3) * childSide;
            int nz = bz + (b & 3) * childSide;

            SubtreeOutcome outcome;
            if ((branchMask & bit) != 0UL)
            {
                outcome = nextOctLevel == 4
                    ? BuildOctreeShellBlock16(body, childOffsets[b], nx, ny, nz, side, wordsPerRow,
                        brickSummary[((nx >> 4) * bSide + (ny >> 4)) * bSide + (nz >> 4)], ref shRef, ref scratch)
                    : BuildOctreeShellPairNodePruned(body, childOffsets[b], nextOctLevel, nx, ny, nz, side, wordsPerRow, brickSummary, bSide, ref shRef, ref scratch);
            }
            else
            {
                outcome = nextOctLevel == 4
                    ? BuildUniformMaskedBlock16(in uniformChildVals[b], nx, ny, nz, side, wordsPerRow,
                        brickSummary[((nx >> 4) * bSide + (ny >> 4)) * bSide + (nz >> 4)], ref shRef, ref scratch)
                    : BuildUniformMaskedSubtreePruned(in uniformChildVals[b], nx, ny, nz, nextOctLevel - 2, side, wordsPerRow, brickSummary, bSide, ref shRef, ref scratch);
            }

            if (outcome.Kind == SubtreeKind.Node)
            {
                subMask |= bit;
                readyChildren[readyChildCount++] = outcome.Node;
            }
            else if (outcome.Kind == SubtreeKind.Uniform)
            {
                leafMask |= bit;
                leafValues[b] = outcome.UniformValue;
            }
        }

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome BuildUniformMaskedLeaf4(
        in T val, int bx, int by, int bz, int side, int wordsPerRow, ref ulong shRef, ref TopDownScratch scratch)
    {
        ulong shellMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
        if (shellMask == 0UL) return SubtreeOutcome.Empty;
        if (shellMask == ulong.MaxValue) return SubtreeOutcome.Uniform(val);

        int count = Tree64BitOps.PopCount(shellMask);
        ref T dst = ref scratch.ReserveValues(count, out uint fvIdx);
        MemoryMarshal.CreateSpan(ref dst, count).Fill(val);
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, shellMask, 0u, fvIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildUniformMaskedBlock16(
        in T val, int bx, int by, int bz, int side, int wordsPerRow, ulong brickMask, ref ulong shRef, ref TopDownScratch scratch)
    {
        if (brickMask == 0UL)
            return SubtreeOutcome.Empty;

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        ulong rem = brickMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            rem &= rem - 1UL;
            int nx = bx + ((b >> 4) & 3) * 4;
            int ny = by + ((b >> 2) & 3) * 4;
            int nz = bz + (b & 3) * 4;
            var outcome = BuildUniformMaskedLeaf4(in val, nx, ny, nz, side, wordsPerRow, ref shRef, ref scratch);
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

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe SubtreeOutcome BuildUniformMaskedSubtreePruned(
        in T val, int bx, int by, int bz, int childShift, int side, int wordsPerRow,
        ulong* brickSummary, int bSide, ref ulong shRef, ref TopDownScratch scratch)
    {
        if (childShift == 2)
        {
            int bIdx = ((bx >> 4) * bSide + (by >> 4)) * bSide + (bz >> 4);
            return BuildUniformMaskedBlock16(in val, bx, by, bz, side, wordsPerRow, brickSummary[bIdx], ref shRef, ref scratch);
        }
        if (childShift == 0)
            return BuildUniformMaskedLeaf4(in val, bx, by, bz, side, wordsPerRow, ref shRef, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int step = 1 << childShift;
        int nextShift = childShift - 2;
        int b = 0;

        for (int cx = 0; cx < 4; cx++)
        {
            int nx = bx + cx * step;
            for (int cy = 0; cy < 4; cy++)
            {
                int ny = by + cy * step;
                for (int cz = 0; cz < 4; cz++, b++)
                {
                    int nz = bz + cz * step;
                    var outcome = nextShift == 2
                        ? BuildUniformMaskedBlock16(in val, nx, ny, nz, side, wordsPerRow,
                            brickSummary[((nx >> 4) * bSide + (ny >> 4)) * bSide + (nz >> 4)], ref shRef, ref scratch)
                        : BuildUniformMaskedSubtreePruned(in val, nx, ny, nz, nextShift, side, wordsPerRow, brickSummary, bSide, ref shRef, ref scratch);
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

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    // Bottom 4x4x4 Octree Shell leaf: checks shellMask FIRST — skips ~90% of octree leaves without decoding a single byte!
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildOctreeShellLeaf4(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        ulong shellMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
        if (shellMask == 0UL)
            return SubtreeOutcome.Empty;

        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        byte pUniform = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);
        int cursor = nodeOffset + 1;

        if (!BitConverter.IsLittleEndian || (uint)(body.Length - cursor) < 8u)
            return BuildOctreeShellLeaf4Slow(body, nodeOffset, pUniform, shellMask, ref scratch);

        ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
        if ((packed & 0x8080808080808080UL) != 0UL)
            return BuildOctreeShellLeaf4Slow(body, nodeOffset, pUniform, shellMask, ref scratch);

        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var octMasks = Tree64OctreeTables.OctantMask64;

        for (int o = 0; o < 8; o++, packed >>= 8)
        {
            ulong octShell = shellMask & octMasks[o];
            if (octShell == 0UL)
                continue;

            byte tok = (byte)packed;
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                WriteUniformOctantToSlots(ref slotRef, bBase, tok);
            }
            else
            {
                int cOff = nodeOffset - tok;
                int gCursor = cOff + 1;
                if ((uint)(body.Length - gCursor) >= 8u)
                {
                    ulong gPacked = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)gCursor));
                    if ((gPacked & 0x8080808080808080UL) == 0UL)
                    {
                        WritePackedLeaf8ToSlots(ref slotRef, bBase, gPacked);
                        continue;
                    }
                }
                DecodeLeaf8IntoSlotsMaskedSlow(body, ref bodyRef, (nuint)(uint)gCursor, bBase, octShell, ref slotRef);
            }
        }

        return FinalizeOctreeLeaf4(shellMask, slotValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DecodeLeaf8IntoSlotsMaskedSlow(ReadOnlySpan<byte> body, ref byte bodyRef, nuint gCur, int bBase, ulong octShell, ref T slotRef)
    {
#if NET10_0_OR_GREATER
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && (uint)(body.Length - (int)gCur) >= 16u)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref bodyRef, gCur);
            uint cont16 = v.ExtractMostSignificantBits();
            if (cont16 == 0x5555u)
            {
                Vector128<ushort> raw16 = v.AsUInt16();
                Vector128<ushort> dec16 = (raw16 & Vector128.Create((ushort)0x007Fu))
                                        | (Vector128.ShiftRightLogical(raw16, 1) & Vector128.Create((ushort)0x3F80u));
                WriteDecoded16Leaf8ToSlots(ref slotRef, bBase, dec16);
                return;
            }
            if ((cont16 & (cont16 << 1)) == 0u)
            {
                ref T dstSlot = ref Unsafe.Add(ref slotRef, (nuint)(uint)bBase);
                dstSlot = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 1) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 4) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 5) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 16) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 17) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 20) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                Unsafe.Add(ref dstSlot, 21) = FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref gCur));
                return;
            }
        }
#endif
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        for (int g = 0; g < 8; g++)
        {
            int b = bBase + gOffsets[g];
            if ((octShell & (1UL << b)) != 0UL)
            {
                Unsafe.Add(ref slotRef, (nuint)(uint)b) = ReadValueTrusted(body, ref bodyRef, ref gCur);
            }
            else
            {
                if (Unsafe.Add(ref bodyRef, gCur++) >= 0x80u)
                    while (Unsafe.Add(ref bodyRef, gCur++) >= 0x80u) { }
            }
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SubtreeOutcome BuildOctreeShellLeaf4Slow(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        byte pUniform,
        ulong shellMask,
        ref TopDownScratch scratch)
    {
        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        nuint cur = (nuint)(uint)(nodeOffset + 1);

        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var octMasks = Tree64OctreeTables.OctantMask64;
#if NET10_0_OR_GREATER
        bool parent1Or2 = BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated &&
                          (uint)(body.Length - (nodeOffset + 1)) >= 16u;
        if (parent1Or2)
        {
            uint pCont16 = Vector128.LoadUnsafe(ref bodyRef, cur).ExtractMostSignificantBits();
            parent1Or2 = (pCont16 & (pCont16 << 1)) == 0u;
        }
#endif

        for (int o = 0; o < 8; o++)
        {
            ulong octShell = shellMask & octMasks[o];
            if (octShell == 0UL)
            {
#if NET10_0_OR_GREATER
                if (parent1Or2)
                {
                    cur += 1u + ((uint)Unsafe.Add(ref bodyRef, cur) >> 7);
                    continue;
                }
#endif
                if (Unsafe.Add(ref bodyRef, cur++) >= 0x80u)
                    while (Unsafe.Add(ref bodyRef, cur++) >= 0x80u) { }
                continue;
            }

            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
#if NET10_0_OR_GREATER
                T v = parent1Or2 ? FromUInt14Octree(ReadVarUInt1Or2Branchless(ref bodyRef, ref cur)) : ReadValueTrusted(body, ref bodyRef, ref cur);
#else
                T v = ReadValueTrusted(body, ref bodyRef, ref cur);
#endif
                ulong remOct = octShell;
                while (remOct != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(remOct);
                    Unsafe.Add(ref slotRef, (nuint)(uint)b) = v;
                    remOct &= remOct - 1UL;
                }
            }
            else
            {
#if NET10_0_OR_GREATER
                int dist = parent1Or2 ? (int)ReadVarUInt1Or2Branchless(ref bodyRef, ref cur) : (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
#else
                int dist = (int)ReadVarUIntTrusted(ref bodyRef, ref cur);
#endif
                int cOff = nodeOffset - dist;
                int gCursor = cOff + 1;
                if (BitConverter.IsLittleEndian && (uint)(body.Length - gCursor) >= 8u)
                {
                    ulong gPacked = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)gCursor));
                    if ((gPacked & 0x8080808080808080UL) == 0UL)
                    {
                        WritePackedLeaf8ToSlots(ref slotRef, bBase, gPacked);
                        continue;
                    }
                }
                DecodeLeaf8IntoSlotsMaskedSlow(body, ref bodyRef, (nuint)(uint)gCursor, bBase, octShell, ref slotRef);
            }
        }

        return FinalizeOctreeLeaf4(shellMask, slotValues, ref scratch);
    }

    // Emits a Tree64 subtree for a uniform solid region masked by shell[] (never touches octree bytes!).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildUniformMaskedSubtree(
        in T val,
        int bx, int by, int bz,
        int childShift,
        int side, int wordsPerRow,
        ref ulong shRef,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
        {
            ulong shellMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
            if (shellMask == 0UL)
                return SubtreeOutcome.Empty;
            if (shellMask == ulong.MaxValue)
                return SubtreeOutcome.Uniform(val);

            int count = Tree64BitOps.PopCount(shellMask);
            ref T dst = ref scratch.ReserveValues(count, out uint fvIdx);
            MemoryMarshal.CreateSpan(ref dst, count).Fill(val);
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, shellMask, 0u, fvIdx));
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int step = 1 << childShift;
        int nextShift = childShift - 2;
        int b = 0;

        for (int cx = 0; cx < 4; cx++)
        {
            int nx = bx + cx * step;
            for (int cy = 0; cy < 4; cy++)
            {
                int ny = by + cy * step;
                for (int cz = 0; cz < 4; cz++, b++)
                {
                    int nz = bz + cz * step;
                    var outcome = BuildUniformMaskedSubtree(in val, nx, ny, nz, nextShift, side, wordsPerRow, ref shRef, ref scratch);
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

        return FinalizeInternalNode(subMask, leafMask, Tree64Codec.FullActiveMask,
            readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }
}
