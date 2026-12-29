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

internal static class Tree64BitOps
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PopCount(ulong value)
    {
#if NET10_0_OR_GREATER
        return BitOperations.PopCount(value);
#else
        value -= (value >> 1) & 0x5555555555555555UL;
        value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
        return (int)(unchecked(((value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PopCountPrefix(ulong mask, int bit)
    {
#if NET10_0_OR_GREATER
        if (Bmi2.X64.IsSupported)
            return BitOperations.PopCount(Bmi2.X64.ZeroHighBits(mask, (ulong)(uint)bit));
        return BitOperations.PopCount(mask & ((1UL << bit) - 1UL));
#else
        return PopCount(mask & ((1UL << bit) - 1UL));
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int TrailingZeroCount(ulong value)
    {
#if NET10_0_OR_GREATER
        return BitOperations.TrailingZeroCount(value);
#else
        if (value == 0) return 64;
        ulong isolated = value & (0UL - value);
        return PopCount(isolated - 1UL);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int LeadingZeroCount(uint value)
    {
#if NET10_0_OR_GREATER
        return BitOperations.LeadingZeroCount(value);
#else
        if (value == 0u) return 32;
        int n = 0;
        if ((value & 0xFFFF0000u) == 0u) { n += 16; value <<= 16; }
        if ((value & 0xFF000000u) == 0u) { n += 8; value <<= 8; }
        if ((value & 0xF0000000u) == 0u) { n += 4; value <<= 4; }
        if ((value & 0xC0000000u) == 0u) { n += 2; value <<= 2; }
        if ((value & 0x80000000u) == 0u) { n += 1; }
        return n;
#endif
    }
}

internal static class Tree64ThrowHelper
{
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowNotBuilt() =>
        throw new InvalidOperationException("The Tree64 instance has not been built.");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowSpanUninitialized() =>
        throw new InvalidOperationException("The Tree64Span view is uninitialized.");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowCoordsOutOfRange() =>
        throw new ArgumentOutOfRangeException("x", "Coordinates are outside the volume.");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowMalformed() =>
        throw new FormatException("The Tree64 encoding is malformed.");
}

internal static class Tree64Codec
{
    internal const byte Magic = 0x56; // 'V'
    internal const byte FormatVersion = 1;
    internal const int HeaderSize = 16;
    internal const int MaxLevels = 10; // up to 1024^3 sparse 64-tree

    // 8 valid child slots (cx, cy, cz in 0..1) inside a 4x4x4 node at an odd-depth root:
    // slots { 0, 1, 4, 5, 16, 17, 20, 21 } = 0x0000_0000_0033_0033UL.
    internal const ulong OddRootActiveMask = 0x0000_0000_0033_0033UL;
    internal const ulong FullActiveMask = ulong.MaxValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateLevels(int levels)
    {
        if ((uint)levels > MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), levels,
                $"Levels must be in the inclusive range 0 through {MaxLevels}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int AlignUp(int value, int alignment) =>
        checked((value + (alignment - 1)) & ~(alignment - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int RootShift(int levels) =>
        levels <= 1 ? 0 : ((levels - 1) & ~1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong RootActiveMask(int levels) =>
        levels == 0 ? 1UL : ((levels & 1) != 0 ? OddRootActiveMask : FullActiveMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteHeader(
        Span<byte> destination,
        byte sizeCode,
        int levels,
        Tree64StorageKind kind,
        uint nodeCount,
        uint valueCount,
        uint valuesByteOffset)
    {
        uint word0 = Magic
            | ((uint)(FormatVersion | (sizeCode << 4)) << 8)
            | ((uint)(byte)levels << 16)
            | ((uint)kind << 24);
        BinaryPrimitives.WriteUInt32LittleEndian(destination, word0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), nodeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), valueCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), valuesByteOffset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadHeader(
        ReadOnlySpan<byte> data,
        byte expectedSizeCode,
        out int levels,
        out Tree64StorageKind kind,
        out uint nodeCount,
        out uint valueCount,
        out uint valuesByteOffset)
    {
        levels = 0;
        kind = default;
        nodeCount = 0;
        valueCount = 0;
        valuesByteOffset = 0;

        if (data.Length < HeaderSize || (data.Length & 3) != 0)
            return false;

        uint word0 = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if ((byte)word0 != Magic)
            return false;

        byte verAndSize = (byte)(word0 >> 8);
        if ((verAndSize & 0x0F) != FormatVersion || (verAndSize >> 4) != expectedSizeCode)
            return false;

        levels = (int)((word0 >> 16) & 0xFF);
        if ((uint)levels > MaxLevels)
            return false;

        byte rawKind = (byte)(word0 >> 24);
        if (rawKind > (byte)Tree64StorageKind.Dense)
            return false;

        kind = (Tree64StorageKind)rawKind;
        nodeCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        valueCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        valuesByteOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Tree64Node ReadNodeUnchecked(ReadOnlySpan<byte> data, uint nodeIndex)
    {
        int byteOffset = HeaderSize + (int)nodeIndex * Tree64Node.ByteSize;
        if (BitConverter.IsLittleEndian)
        {
            return Unsafe.ReadUnaligned<Tree64Node>(
                ref Unsafe.Add(ref MemoryMarshal.GetReference(data), byteOffset));
        }

        var slice = data.Slice(byteOffset, Tree64Node.ByteSize);
        ulong childMask = BinaryPrimitives.ReadUInt32LittleEndian(slice)
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
        ulong leafMask = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4))
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4)) << 32);
        uint firstChild = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(16, 4));
        uint firstVal = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(20, 4));
        return new Tree64Node(childMask, leafMask, firstChild, firstVal);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteNodeUnchecked(Span<byte> destination, int nodeIndex, in Tree64Node node)
    {
        int byteOffset = HeaderSize + nodeIndex * Tree64Node.ByteSize;
        if (BitConverter.IsLittleEndian)
        {
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), byteOffset),
                node);
            return;
        }

        var slice = destination.Slice(byteOffset, Tree64Node.ByteSize);
        BinaryPrimitives.WriteUInt32LittleEndian(slice, node.ChildMaskLo);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(4, 4), node.ChildMaskHi);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(8, 4), node.LeafMaskLo);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(12, 4), node.LeafMaskHi);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(16, 4), node.FirstChildIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(20, 4), node.FirstValueIndex);
    }
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    private static readonly int ValueSize = Unsafe.SizeOf<T>();
    private static readonly int ValueAlignment = Math.Max(4, ValueSize);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsZero(in T value)
    {
        if (ValueSize == 1) return Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)) == 0;
        if (ValueSize == 2) return Unsafe.As<T, ushort>(ref Unsafe.AsRef(in value)) == 0;
        if (ValueSize == 4) return Unsafe.As<T, uint>(ref Unsafe.AsRef(in value)) == 0;
        if (ValueSize == 8) return Unsafe.As<T, ulong>(ref Unsafe.AsRef(in value)) == 0;
        var wide = Unsafe.As<T, VoxelUInt128>(ref Unsafe.AsRef(in value));
        return (wide.Low | wide.High) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool AreEqual(in T a, in T b)
    {
        if (ValueSize == 1) return Unsafe.As<T, byte>(ref Unsafe.AsRef(in a)) == Unsafe.As<T, byte>(ref Unsafe.AsRef(in b));
        if (ValueSize == 2) return Unsafe.As<T, ushort>(ref Unsafe.AsRef(in a)) == Unsafe.As<T, ushort>(ref Unsafe.AsRef(in b));
        if (ValueSize == 4) return Unsafe.As<T, uint>(ref Unsafe.AsRef(in a)) == Unsafe.As<T, uint>(ref Unsafe.AsRef(in b));
        if (ValueSize == 8) return Unsafe.As<T, ulong>(ref Unsafe.AsRef(in a)) == Unsafe.As<T, ulong>(ref Unsafe.AsRef(in b));
        return Unsafe.As<T, VoxelUInt128>(ref Unsafe.AsRef(in a)).Equals(
            Unsafe.As<T, VoxelUInt128>(ref Unsafe.AsRef(in b)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T ReadValueUnchecked(ref byte dataRef, uint valuesByteOffset, uint index)
    {
        nuint offset = (nuint)valuesByteOffset + (nuint)index * (nuint)ValueSize;
        if (BitConverter.IsLittleEndian || ValueSize == 1)
            return Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref dataRef, offset));

        return ReadValueBigEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, offset), ValueSize));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T ReadValueUnchecked(ReadOnlySpan<byte> data, uint valuesByteOffset, uint index) =>
        ReadValueUnchecked(ref MemoryMarshal.GetReference(data), valuesByteOffset, index);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T ReadValueBigEndian(ReadOnlySpan<byte> slice)
    {
        if (ValueSize == 2)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(slice);
            return Unsafe.As<ushort, T>(ref v);
        }
        if (ValueSize == 4)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(slice);
            return Unsafe.As<uint, T>(ref v);
        }
        if (ValueSize == 8)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(slice);
            return Unsafe.As<ulong, T>(ref v);
        }
        var wide = new VoxelUInt128
        {
            Low = BinaryPrimitives.ReadUInt64LittleEndian(slice.Slice(0, 8)),
            High = BinaryPrimitives.ReadUInt64LittleEndian(slice.Slice(8, 8))
        };
        return Unsafe.As<VoxelUInt128, T>(ref wide);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteValueUnchecked(Span<byte> destination, int valuesByteOffset, int index, T value)
    {
        int offset = valuesByteOffset + index * ValueSize;
        if (BitConverter.IsLittleEndian || ValueSize == 1)
        {
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), offset),
                value);
            return;
        }

        WriteValueBigEndian(destination.Slice(offset, ValueSize), value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteValueBigEndian(Span<byte> slice, T value)
    {
        if (ValueSize == 2)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(slice, Unsafe.As<T, ushort>(ref value));
            return;
        }
        if (ValueSize == 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(slice, Unsafe.As<T, uint>(ref value));
            return;
        }
        if (ValueSize == 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(slice, Unsafe.As<T, ulong>(ref value));
            return;
        }
        var wide = Unsafe.As<T, VoxelUInt128>(ref value);
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(0, 8), wide.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(8, 8), wide.High);
    }

    internal static int GetUniformSize(in T value, int levels)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        return IsZero(in value)
            ? Tree64Codec.HeaderSize
            : Tree64Codec.HeaderSize + Tree64Codec.AlignUp(ValueSize, 4);
    }

    internal static bool TryBuildUniform(T value, int levels, Span<byte> destination, out int bytesWritten)
    {
        int required = GetUniformSize(in value, levels);
        bytesWritten = 0;
        if (destination.Length < required)
            return false;

        destination.Slice(0, required).Clear();
        if (IsZero(in value))
        {
            Tree64Codec.WriteHeader(destination, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Empty, 0, 0, Tree64Codec.HeaderSize);
        }
        else
        {
            Tree64Codec.WriteHeader(destination, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Uniform, 0, 1, Tree64Codec.HeaderSize);
            WriteValueUnchecked(destination, Tree64Codec.HeaderSize, 0, value);
        }
        bytesWritten = required;
        return true;
    }

    internal static byte[] BuildUniformOwned(T value, int levels)
    {
        var encoded = new byte[GetUniformSize(in value, levels)];
        TryBuildUniform(value, levels, encoded, out _);
        return encoded;
    }

    internal static int GetMaximumSize(int levels)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        if (levels == 0)
            return Tree64Codec.HeaderSize + Tree64Codec.AlignUp(ValueSize, 4);

        long totalNodes = 0;
        int s = Tree64Codec.RootShift(levels);
        long levelNodes = 1;
        for (; s >= 0; s -= 2)
        {
            totalNodes += levelNodes;
            bool oddRoot = s == Tree64Codec.RootShift(levels) && (levels & 1) != 0;
            levelNodes *= oddRoot ? 8 : 64;
        }
        long maxValues = 1L << (levels * 3);
        long nodeEnd = Tree64Codec.HeaderSize + totalNodes * Tree64Node.ByteSize;
        long valStart = (nodeEnd + (ValueAlignment - 1)) & ~(long)(ValueAlignment - 1);
        long total = (valStart + maxValues * ValueSize + 3) & ~3L;
        return checked((int)total);
    }

    internal static bool IsWellFormed(ReadOnlySpan<byte> data, out int levels, out Tree64StorageKind kind)
    {
        if (!Tree64Codec.TryReadHeader(data, VoxelType<T>.SizeCode, out levels, out kind,
                out uint nodeCount, out uint valueCount, out uint valuesOffset))
            return false;

        switch (kind)
        {
            case Tree64StorageKind.Empty:
                return nodeCount == 0 && valueCount == 0 && valuesOffset == Tree64Codec.HeaderSize
                    && data.Length == Tree64Codec.HeaderSize;

            case Tree64StorageKind.Uniform:
            {
                int expected = Tree64Codec.HeaderSize + Tree64Codec.AlignUp(ValueSize, 4);
                if (nodeCount != 0 || valueCount != 1 || valuesOffset != Tree64Codec.HeaderSize || data.Length != expected)
                    return false;
                var val = ReadValueUnchecked(data, valuesOffset, 0);
                return !IsZero(in val);
            }

            case Tree64StorageKind.Dense:
            {
                if (levels > Octree.MaxLevels) return false;
                long voxels = 1L << (levels * 3);
                long expected = Tree64Codec.HeaderSize + ((voxels * ValueSize + 3L) & ~3L);
                return nodeCount == 0 && valueCount == (uint)voxels
                    && valuesOffset == Tree64Codec.HeaderSize && data.Length == expected;
            }

            case Tree64StorageKind.Tree:
            {
                if (levels == 0 || nodeCount == 0)
                    return false;

                long rawNodeEnd = Tree64Codec.HeaderSize + (long)nodeCount * Tree64Node.ByteSize;
                long expectedValOffset = (rawNodeEnd + (ValueAlignment - 1)) & ~(long)(ValueAlignment - 1);
                long expectedTotal = (expectedValOffset + (long)valueCount * ValueSize + 3L) & ~3L;
                if (valuesOffset != expectedValOffset || data.Length != expectedTotal)
                    return false;

                // Verify DAG-free, cycle-free, strictly disjoint tree topology and value ranges
                // across both CPU post-order and GPU breadth-first atomic node layouts.
                int nodeMaskWords = (int)(((ulong)nodeCount + 31UL) >> 5);
                int valMaskWords = (int)(((ulong)valueCount + 31UL) >> 5);
                uint[]? rentedNodeMask = null;
                uint[]? rentedValMask = null;
                Span<uint> visitedNodes = nodeMaskWords <= 128
                    ? stackalloc uint[128].Slice(0, nodeMaskWords)
                    : (rentedNodeMask = ArrayPool<uint>.Shared.Rent(nodeMaskWords)).AsSpan(0, nodeMaskWords);
                Span<uint> visitedVals = valMaskWords == 0
                    ? Span<uint>.Empty
                    : (valMaskWords <= 128
                        ? stackalloc uint[128].Slice(0, valMaskWords)
                        : (rentedValMask = ArrayPool<uint>.Shared.Rent(valMaskWords)).AsSpan(0, valMaskWords));
                visitedNodes.Clear();
                visitedVals.Clear();
                try
                {
                    uint visitedNodeCount = 0;
                    uint totalLeafValues = 0;
                    return ValidateNodeRecursive(
                        data, 0, Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels),
                        nodeCount, valueCount, visitedNodes, visitedVals,
                        ref visitedNodeCount, ref totalLeafValues)
                        && visitedNodeCount == nodeCount
                        && totalLeafValues == valueCount;
                }
                finally
                {
                    if (rentedNodeMask is not null) ArrayPool<uint>.Shared.Return(rentedNodeMask);
                    if (rentedValMask is not null) ArrayPool<uint>.Shared.Return(rentedValMask);
                }
            }

            default:
                return false;
        }
    }

    private static bool ValidateNodeRecursive(
        ReadOnlySpan<byte> data,
        uint nodeIndex,
        int shift,
        ulong validMask,
        uint nodeCount,
        uint valueCount,
        Span<uint> visitedNodes,
        Span<uint> visitedVals,
        ref uint visitedNodeCount,
        ref uint totalLeafValues)
    {
        if (nodeIndex >= nodeCount)
            return false;

        int nw = (int)(nodeIndex >> 5);
        uint nb = 1u << (int)(nodeIndex & 31);
        if ((visitedNodes[nw] & nb) != 0)
            return false;
        visitedNodes[nw] |= nb;
        visitedNodeCount++;

        Tree64Node node = Tree64Codec.ReadNodeUnchecked(data, nodeIndex);
        ulong childMask = node.ChildMask;
        ulong leafMask = node.LeafMask;

        if ((childMask & leafMask) != 0)
            return false;
        if (((childMask | leafMask) & ~validMask) != 0)
            return false;
        if (shift == 0 && childMask != 0)
            return false;

        int childCount = Tree64BitOps.PopCount(childMask);
        int leafCount = Tree64BitOps.PopCount(leafMask);

        if (leafCount > 0)
        {
            if ((ulong)node.FirstValueIndex + (ulong)leafCount > valueCount)
                return false;
            for (int i = 0; i < leafCount; i++)
            {
                uint vi = node.FirstValueIndex + (uint)i;
                int vw = (int)(vi >> 5);
                uint vb = 1u << (int)(vi & 31);
                if ((visitedVals[vw] & vb) != 0)
                    return false;
                visitedVals[vw] |= vb;
            }
            totalLeafValues = checked(totalLeafValues + (uint)leafCount);
        }

        if (childCount > 0)
        {
            if (node.FirstChildIndex == 0 || (ulong)node.FirstChildIndex + (ulong)childCount > nodeCount)
                return false;

            for (int i = 0; i < childCount; i++)
            {
                uint childIdx = node.FirstChildIndex + (uint)i;
                if (!ValidateNodeRecursive(data, childIdx, shift - 2, Tree64Codec.FullActiveMask,
                        nodeCount, valueCount, visitedNodes, visitedVals,
                        ref visitedNodeCount, ref totalLeafValues))
                    return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T GetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        int x,
        int y,
        int z,
        out int lodLevel) =>
        GetTrusted(ref MemoryMarshal.GetReference(data), levels, kind, valuesOffset, x, y, z, out lodLevel);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T GetTrusted(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        int x,
        int y,
        int z,
        out int lodLevel)
    {
        if (kind == Tree64StorageKind.Tree)
            return GetTreeTrusted(ref dataRef, levels, valuesOffset, (uint)x, (uint)y, (uint)z, out lodLevel);
        return GetNonTreeTrusted(ref dataRef, levels, kind, valuesOffset, x, y, z, out lodLevel);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T GetTreeTrusted(
        ref byte dataRef,
        int levels,
        uint valuesOffset,
        uint ux,
        uint uy,
        uint uz,
        out int lodLevel)
    {
        nuint nodeByteOffset = Tree64Codec.HeaderSize;
        int s = Tree64Codec.RootShift(levels);
        if (BitConverter.IsLittleEndian)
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
                    uint valIdx = firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b);
                    return ReadValueUnchecked(ref dataRef, valuesOffset, valIdx);
                }

                return default;
            }
        }

        return GetTreeTrustedBigEndian(ref dataRef, levels, valuesOffset, (int)ux, (int)uy, (int)uz, out lodLevel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T GetTreeTrustedBigEndian(
        ref byte dataRef, int levels, uint valuesOffset, int x, int y, int z, out int lodLevel)
    {
        uint nodeIndex = 0;
        int s = Tree64Codec.RootShift(levels);
        while (true)
        {
            int byteOffset = Tree64Codec.HeaderSize + (int)nodeIndex * Tree64Node.ByteSize;
            var slice = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, byteOffset), Tree64Node.ByteSize);
            ulong childMask = BinaryPrimitives.ReadUInt32LittleEndian(slice)
                | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
            int b = (((x >> s) & 3) << 4) | (((y >> s) & 3) << 2) | ((z >> s) & 3);
            ulong bit = 1UL << b;
            if ((childMask & bit) != 0UL)
            {
                uint firstChild = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(16, 4));
                nodeIndex = firstChild + (uint)Tree64BitOps.PopCountPrefix(childMask, b);
                s -= 2;
                continue;
            }
            lodLevel = s;
            ulong leafMask = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4))
                | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4)) << 32);
            if ((leafMask & bit) != 0UL)
            {
                uint firstVal = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(20, 4));
                uint valIdx = firstVal + (uint)Tree64BitOps.PopCountPrefix(leafMask, b);
                return ReadValueUnchecked(ref dataRef, valuesOffset, valIdx);
            }
            return default;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T GetNonTreeTrusted(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        int x,
        int y,
        int z,
        out int lodLevel)
    {
        if (kind == Tree64StorageKind.Empty)
        {
            lodLevel = levels;
            return default;
        }
        if (kind == Tree64StorageKind.Uniform)
        {
            lodLevel = levels;
            return ReadValueUnchecked(ref dataRef, valuesOffset, 0);
        }
        lodLevel = 0;
        int side = 1 << levels;
        uint idx = (uint)((x * side + y) * side + z);
        return ReadValueUnchecked(ref dataRef, valuesOffset, idx);
    }

    private struct TopDownScratch
    {
        public Tree64Node[] Nodes;
        public int NodeStart;
        public int NodeCount;
        public int NodeCapacity;
        public bool OwnsNodes;

        public T[] Values;
        public int ValueStart;
        public int ValueCount;
        public int ValueCapacity;
        public bool OwnsValues;

        public TopDownScratch(int initialNodes, int initialValues)
        {
            Nodes = ArrayPool<Tree64Node>.Shared.Rent(Math.Max(16, initialNodes));
            NodeStart = 0;
            NodeCount = 1; // Slot 0 is reserved for the root node!
            NodeCapacity = Nodes.Length;
            OwnsNodes = true;

            Values = ArrayPool<T>.Shared.Rent(Math.Max(64, initialValues));
            ValueStart = 0;
            ValueCount = 0;
            ValueCapacity = Values.Length;
            OwnsValues = true;
        }

        public TopDownScratch(Tree64Node[] nodeSlab, int nodeStart, int nodeCap, T[] valueSlab, int valueStart, int valueCap)
        {
            Nodes = nodeSlab;
            NodeStart = nodeStart;
            NodeCount = 0; // Parallel subtrees emit relative offsets starting at 0.
            NodeCapacity = nodeCap;
            OwnsNodes = false;

            Values = valueSlab;
            ValueStart = valueStart;
            ValueCount = 0;
            ValueCapacity = valueCap;
            OwnsValues = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint AppendChildren(ReadOnlySpan<Tree64Node> children)
        {
            int count = children.Length;
            int next = NodeCount + count;
            if (next > NodeCapacity)
                GrowNodes(next);
            uint start = (uint)NodeCount;
            children.CopyTo(Nodes.AsSpan(NodeStart + NodeCount, count));
            NodeCount = next;
            return start;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint AppendValues(ReadOnlySpan<T> values)
        {
            int count = values.Length;
            int next = ValueCount + count;
            if (next > ValueCapacity)
                GrowValues(next);
            uint start = (uint)ValueCount;
            values.CopyTo(Values.AsSpan(ValueStart + ValueCount, count));
            ValueCount = next;
            return start;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T ReserveValues(int count, out uint start)
        {
            int next = ValueCount + count;
            if (next > ValueCapacity)
                GrowValues(next);
            start = (uint)ValueCount;
            int absStart = ValueStart + ValueCount;
            ValueCount = next;
#if NET10_0_OR_GREATER
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Values), (nuint)(uint)absStart);
#else
            return ref Values[absStart];
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowNodes(int needed)
        {
            int nextCap = Math.Max(needed, Math.Max(16, NodeCapacity * 2));
            var next = ArrayPool<Tree64Node>.Shared.Rent(nextCap);
            if (NodeCount > 0)
                Nodes.AsSpan(NodeStart, NodeCount).CopyTo(next);
            if (OwnsNodes)
                ArrayPool<Tree64Node>.Shared.Return(Nodes);
            Nodes = next;
            NodeStart = 0;
            NodeCapacity = next.Length;
            OwnsNodes = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowValues(int needed)
        {
            int nextCap = Math.Max(needed, Math.Max(64, ValueCapacity * 2));
            var next = ArrayPool<T>.Shared.Rent(nextCap);
            if (ValueCount > 0)
                Values.AsSpan(ValueStart, ValueCount).CopyTo(next);
            if (OwnsValues)
                ArrayPool<T>.Shared.Return(Values);
            Values = next;
            ValueStart = 0;
            ValueCapacity = next.Length;
            OwnsValues = true;
        }

        public void Dispose()
        {
            if (OwnsNodes && Nodes is not null)
            {
                ArrayPool<Tree64Node>.Shared.Return(Nodes);
                Nodes = null!;
                OwnsNodes = false;
            }
            if (OwnsValues && Values is not null)
            {
                ArrayPool<T>.Shared.Return(Values);
                Values = null!;
                OwnsValues = false;
            }
        }
    }

    private enum SubtreeKind : byte
    {
        Empty = 0,
        Uniform = 1,
        Node = 2
    }

    private readonly struct SubtreeOutcome
    {
        public readonly SubtreeKind Kind;
        public readonly T UniformValue;
        public readonly Tree64Node Node;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SubtreeOutcome(SubtreeKind kind, T uniformValue, in Tree64Node node)
        {
            Kind = kind;
            UniformValue = uniformValue;
            Node = node;
        }

        public static SubtreeOutcome Empty
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(SubtreeKind.Empty, default, default);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SubtreeOutcome Uniform(T value) => new(SubtreeKind.Uniform, value, default);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SubtreeOutcome FromNode(in Tree64Node node) => new(SubtreeKind.Node, default, in node);
    }

    internal static byte[] BuildTopDownOwned<TSampler>(int levels, ref TSampler sampler)
        where TSampler : struct, ITree64Sampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);

        if (levels == 0)
        {
            Span<T> singleSlot = stackalloc T[64];
            sampler.ClassifyNode(0, 0, 0, 0, 1UL, out _, out ulong leafMask0, singleSlot);
            T val0 = (leafMask0 & 1UL) != 0 ? singleSlot[0] : default;
            return BuildUniformOwned(val0, 0);
        }

        var scratch = new TopDownScratch(initialNodes: 64, initialValues: 512);
        try
        {
            var root = BuildSubtreeTopDown(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels));

            if (root.Kind == SubtreeKind.Empty)
                return BuildUniformOwned(default, levels);
            if (root.Kind == SubtreeKind.Uniform)
                return BuildUniformOwned(root.UniformValue, levels);

            scratch.Nodes[0] = root.Node;
            int totalBytes = ComputeTreeByteLength(scratch.NodeCount, scratch.ValueCount, out int valuesOffset);
#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            var encoded = new byte[totalBytes];
#endif
            SerializeScratch(ref scratch, levels, valuesOffset, encoded);
            return encoded;
        }
        finally
        {
            scratch.Dispose();
        }
    }

    internal static bool TryBuildTopDown<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64Sampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        bytesWritten = 0;

        if (levels == 0)
        {
            Span<T> singleSlot = stackalloc T[64];
            sampler.ClassifyNode(0, 0, 0, 0, 1UL, out _, out ulong leafMask0, singleSlot);
            T val0 = (leafMask0 & 1UL) != 0 ? singleSlot[0] : default;
            return TryBuildUniform(val0, 0, destination, out bytesWritten);
        }

        var scratch = new TopDownScratch(initialNodes: 64, initialValues: 512);
        try
        {
            var root = BuildSubtreeTopDown(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels));

            if (root.Kind == SubtreeKind.Empty)
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            if (root.Kind == SubtreeKind.Uniform)
                return TryBuildUniform(root.UniformValue, levels, destination, out bytesWritten);

            scratch.Nodes[0] = root.Node;
            int totalBytes = ComputeTreeByteLength(scratch.NodeCount, scratch.ValueCount, out int valuesOffset);
            if (destination.Length < totalBytes)
                return false;

            SerializeScratch(ref scratch, levels, valuesOffset, destination.Slice(0, totalBytes));
            bytesWritten = totalBytes;
            return true;
        }
        finally
        {
            scratch.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeTreeByteLength(int nodeCount, int valueCount, out int valuesOffset)
    {
        int rawNodeEnd = checked(Tree64Codec.HeaderSize + nodeCount * Tree64Node.ByteSize);
        valuesOffset = Tree64Codec.AlignUp(rawNodeEnd, ValueAlignment);
        return Tree64Codec.AlignUp(checked(valuesOffset + valueCount * ValueSize), 4);
    }

    private static void SerializeScratch(
        ref TopDownScratch scratch,
        int levels,
        int valuesOffset,
        Span<byte> encoded)
    {
        Tree64Codec.WriteHeader(
            encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)scratch.NodeCount, (uint)scratch.ValueCount, (uint)valuesOffset);

        int rawNodeEnd = Tree64Codec.HeaderSize + scratch.NodeCount * Tree64Node.ByteSize;
        if (valuesOffset > rawNodeEnd)
            encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

        int rawValuesEnd = valuesOffset + scratch.ValueCount * ValueSize;
        if (encoded.Length > rawValuesEnd)
            encoded.Slice(rawValuesEnd, encoded.Length - rawValuesEnd).Clear();

        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(scratch.Nodes.AsSpan(0, scratch.NodeCount))
                .CopyTo(encoded.Slice(Tree64Codec.HeaderSize, scratch.NodeCount * Tree64Node.ByteSize));
            MemoryMarshal.AsBytes(scratch.Values.AsSpan(0, scratch.ValueCount))
                .CopyTo(encoded.Slice(valuesOffset, scratch.ValueCount * ValueSize));
        }
        else
        {
            for (int i = 0; i < scratch.NodeCount; i++)
                Tree64Codec.WriteNodeUnchecked(encoded, i, in scratch.Nodes[i]);
            for (int i = 0; i < scratch.ValueCount; i++)
                WriteValueUnchecked(encoded, valuesOffset, i, scratch.Values[i]);
        }
    }

    private static SubtreeOutcome BuildSubtreeTopDown<TSampler>(
        ref TSampler sampler,
        ref TopDownScratch scratch,
        int baseX,
        int baseY,
        int baseZ,
        int childShift,
        ulong activeMask)
        where TSampler : struct, ITree64Sampler<T>
    {
        Span<T> slotValues = stackalloc T[64];
        sampler.ClassifyNode(baseX, baseY, baseZ, childShift, activeMask, out ulong subMask, out ulong leafMask, slotValues);

        subMask &= activeMask;
        leafMask &= activeMask & ~subMask;
        if (childShift == 0)
            subMask = 0;

        // Clear any leaf bit whose written value is actually zero / default(T).
        ulong checkLeaves = leafMask;
        while (checkLeaves != 0)
        {
            int b = Tree64BitOps.TrailingZeroCount(checkLeaves);
            if (IsZero(in slotValues[b]))
                leafMask &= ~(1UL << b);
            checkLeaves &= checkLeaves - 1UL;
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        int readyChildCount = 0;

        if (subMask != 0)
        {
            ulong remainingSub = subMask;
            int step = 1 << childShift;
            while (remainingSub != 0)
            {
                int b = Tree64BitOps.TrailingZeroCount(remainingSub);
                ulong bit = 1UL << b;
                remainingSub &= remainingSub - 1UL;

                int cx = baseX + ((b >> 4) & 3) * step;
                int cy = baseY + ((b >> 2) & 3) * step;
                int cz = baseZ + (b & 3) * step;

                var subOutcome = BuildSubtreeTopDown(
                    ref sampler, ref scratch, cx, cy, cz, childShift - 2, Tree64Codec.FullActiveMask);

                switch (subOutcome.Kind)
                {
                    case SubtreeKind.Empty:
                        subMask &= ~bit;
                        break;
                    case SubtreeKind.Uniform:
                        subMask &= ~bit;
                        leafMask |= bit;
                        slotValues[b] = subOutcome.UniformValue;
                        break;
                    case SubtreeKind.Node:
                        readyChildren[readyChildCount++] = subOutcome.Node;
                        break;
                }
            }
        }

        // Automatic bottom-up collapse when all active children resolved to Empty or the identical Uniform value.
        if (subMask == 0)
        {
            if (leafMask == 0)
                return SubtreeOutcome.Empty;

            if (leafMask == activeMask)
            {
                int firstBit = Tree64BitOps.TrailingZeroCount(leafMask);
                T firstVal = slotValues[firstBit];
                ulong rest = leafMask & (leafMask - 1UL);
                bool allSame = true;
                while (rest != 0)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rest);
                    if (!AreEqual(in slotValues[b], in firstVal))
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

        uint firstChildIdx = readyChildCount > 0
            ? scratch.AppendChildren(readyChildren.Slice(0, readyChildCount))
            : 0u;

        uint firstValueIdx = 0u;
        if (leafMask != 0)
        {
            Span<T> packedLeaves = stackalloc T[64];
            int packedCount = 0;
            ulong rem = leafMask;
            while (rem != 0)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                packedLeaves[packedCount++] = slotValues[b];
                rem &= rem - 1UL;
            }
            firstValueIdx = scratch.AppendValues(packedLeaves.Slice(0, packedCount));
        }

        return SubtreeOutcome.FromNode(new Tree64Node(subMask, leafMask, firstChildIdx, firstValueIdx));
    }

    private readonly unsafe struct DenseSampler : ITree64Sampler<T>
    {
        private readonly T* _source;
        private readonly int _side;
        private readonly int _levels;
        private readonly DenseVoxelLayout _layout;
        private readonly int _minLeafShift;

        public DenseSampler(T* source, int levels, DenseVoxelLayout layout, int minLeafShift)
        {
            _source = source;
            _levels = levels;
            _side = 1 << levels;
            _layout = layout;
            _minLeafShift = minLeafShift;
        }

        public void ClassifyNode(
            int parentX,
            int parentY,
            int parentZ,
            int childShift,
            ulong activeSlotsMask,
            out ulong subdivideMask,
            out ulong leafMask,
            Span<T> slotValues)
        {
            subdivideMask = 0;
            leafMask = 0;

            if (childShift == 0 || childShift <= _minLeafShift)
            {
                int step = 1 << childShift;
                ulong rem = activeSlotsMask;
                while (rem != 0)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rem);
                    int x = parentX + ((b >> 4) & 3) * step;
                    int y = parentY + ((b >> 2) & 3) * step;
                    int z = parentZ + (b & 3) * step;
                    int idx = DenseVoxel.Index(x, y, z, _side, _layout);
                    T val = _source[idx];
                    if (!IsZero(in val))
                    {
                        leafMask |= 1UL << b;
                        slotValues[b] = val;
                    }
                    rem &= rem - 1UL;
                }
                return;
            }

            subdivideMask = activeSlotsMask;
        }
    }

    internal static byte[] BuildFromDenseOwned(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0) =>
        BuildFromDenseOwnedFast(source, levels, layout, minLeafLevel);

    internal static void CopyTo(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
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
        if (kind == Tree64StorageKind.Empty)
        {
            dst.Clear();
            return;
        }
        if (kind == Tree64StorageKind.Uniform)
        {
            dst.Fill(ReadValueUnchecked(data, valuesOffset, 0));
            return;
        }
        if (kind == Tree64StorageKind.Dense)
        {
            int side = 1 << levels;
            for (int x = 0; x < side; x++)
                for (int y = 0; y < side; y++)
                    for (int z = 0; z < side; z++)
                        dst[DenseVoxel.Index(x, y, z, side, layout)] =
                            ReadValueUnchecked(data, valuesOffset, (uint)((x * side + y) * side + z));
            return;
        }

        dst.Clear();
        int sideLen = 1 << levels;
        ExpandNodeToDense(data, 0, 0, 0, 0, Tree64Codec.RootShift(levels),
            Tree64Codec.RootActiveMask(levels), valuesOffset, sideLen, layout, dst);
    }

    private static void ExpandNodeToDense(
        ReadOnlySpan<byte> data,
        uint nodeIndex,
        int baseX,
        int baseY,
        int baseZ,
        int shift,
        ulong activeMask,
        uint valuesOffset,
        int side,
        DenseVoxelLayout layout,
        Span<T> destination)
    {
        Tree64Node node = Tree64Codec.ReadNodeUnchecked(data, nodeIndex);
        int step = 1 << shift;

        ulong leaves = node.LeafMask & activeMask;
        uint valCursor = node.FirstValueIndex;
        while (leaves != 0)
        {
            int b = Tree64BitOps.TrailingZeroCount(leaves);
            T val = ReadValueUnchecked(data, valuesOffset, valCursor++);
            int sx = baseX + ((b >> 4) & 3) * step;
            int sy = baseY + ((b >> 2) & 3) * step;
            int sz = baseZ + (b & 3) * step;
            FillSubCube(destination, side, layout, sx, sy, sz, step, val);
            leaves &= leaves - 1UL;
        }

        ulong children = node.ChildMask & activeMask;
        uint childCursor = node.FirstChildIndex;
        while (children != 0)
        {
            int b = Tree64BitOps.TrailingZeroCount(children);
            int sx = baseX + ((b >> 4) & 3) * step;
            int sy = baseY + ((b >> 2) & 3) * step;
            int sz = baseZ + (b & 3) * step;
            ExpandNodeToDense(data, childCursor++, sx, sy, sz, shift - 2,
                Tree64Codec.FullActiveMask, valuesOffset, side, layout, destination);
            children &= children - 1UL;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillSubCube(
        Span<T> destination,
        int side,
        DenseVoxelLayout layout,
        int sx,
        int sy,
        int sz,
        int step,
        T val)
    {
        if (step == 1)
        {
            destination[DenseVoxel.Index(sx, sy, sz, side, layout)] = val;
            return;
        }
        for (int x = sx; x < sx + step; x++)
            for (int y = sy; y < sy + step; y++)
                for (int z = sz; z < sz + step; z++)
                    destination[DenseVoxel.Index(x, y, z, side, layout)] = val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastMin(float a, float b)
    {
#if NET10_0_OR_GREATER
        if (Sse.IsSupported)
            return Sse.MinScalar(Vector128.CreateScalarUnsafe(a), Vector128.CreateScalarUnsafe(b)).ToScalar();
#endif
        return a < b ? a : b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FastMax(float a, float b)
    {
#if NET10_0_OR_GREATER
        if (Sse.IsSupported)
            return Sse.MaxScalar(Vector128.CreateScalarUnsafe(a), Vector128.CreateScalarUnsafe(b)).ToScalar();
#endif
        return a > b ? a : b;
    }

    // Branchless floor+clamp for non-negative bounds (0 <= lower <= hi <= 1024):
    // Sse.MaxScalar(val, lower) maps NaN/negative -> lower; Sse.MinScalar(..., hi) -> [lower, hi];
    // since result >= 0, truncation (vcvttss2si) is exact floor in 3 instructions with 0 branches (SIMD-11).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampFloorNonNeg(float val, int lower, int hi)
    {
#if NET10_0_OR_GREATER
        if (Sse2.IsSupported)
        {
            Vector128<float> v = Vector128.CreateScalarUnsafe(val);
            v = Sse.MaxScalar(v, Vector128.CreateScalarUnsafe((float)lower));
            v = Sse.MinScalar(v, Vector128.CreateScalarUnsafe((float)hi));
            return Sse2.ConvertToInt32WithTruncation(v);
        }
#endif
        return ClampInt((int)MathF.Floor(val), lower, hi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadNodeMasksUnchecked(
        ref byte dataRef, uint nodeIndex, out ulong childMask, out ulong leafMask)
    {
        nuint byteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize;
        ref byte nodeRef = ref Unsafe.Add(ref dataRef, byteOffset);
        if (BitConverter.IsLittleEndian)
        {
            childMask = Unsafe.ReadUnaligned<ulong>(ref nodeRef);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nodeRef, 8));
            return;
        }
        var slice = MemoryMarshal.CreateReadOnlySpan(ref nodeRef, Tree64Node.ByteSize);
        childMask = BinaryPrimitives.ReadUInt32LittleEndian(slice)
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
        leafMask = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4))
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4)) << 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadNodeFirstChildUnchecked(ref byte dataRef, uint nodeIndex)
    {
        nuint byteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize + 16;
        if (BitConverter.IsLittleEndian)
            return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dataRef, byteOffset));
        return BinaryPrimitives.ReadUInt32LittleEndian(
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, byteOffset), 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadNodeFirstValueUnchecked(ref byte dataRef, uint nodeIndex)
    {
        nuint byteOffset = (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize + 20;
        if (BitConverter.IsLittleEndian)
            return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dataRef, byteOffset));
        return BinaryPrimitives.ReadUInt32LittleEndian(
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref dataRef, byteOffset), 4));
    }

    /// <summary>
    /// Exact hierarchical 64-tree DDA ray traversal matching GPU shader semantics.
    /// Skips empty <c>(1 &lt;&lt; shift)^3</c> blocks in O(1) and hits both fine <c>1^3</c> voxels and coarse LOD leaves.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Raycast(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit) =>
        Raycast(ref MemoryMarshal.GetReference(data), levels, kind, valuesOffset, origin, direction, maxDistance, out hit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Raycast(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit)
    {
        if (kind == Tree64StorageKind.Tree)
            return RaycastTree(ref dataRef, levels, valuesOffset, origin, direction, maxDistance, out hit);
        return RaycastNonTree(ref dataRef, levels, kind, valuesOffset, origin, direction, maxDistance, out hit);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Tree64RayHit<T> MakeMirroredHit(
        float t, int x, int y, int z, int lodLevel,
        int hitAxis, int flipX, int flipY, int flipZ, T value, int steps)
    {
        sbyte nx = hitAxis == 1 ? (flipX != 0 ? (sbyte)1 : (sbyte)-1) : (sbyte)0;
        sbyte ny = hitAxis == 2 ? (flipY != 0 ? (sbyte)1 : (sbyte)-1) : (sbyte)0;
        sbyte nz = hitAxis == 3 ? (flipZ != 0 ? (sbyte)1 : (sbyte)-1) : (sbyte)0;
        return new Tree64RayHit<T>(t, x, y, z, lodLevel, nx, ny, nz, value, steps);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool RaycastTree(
        ref byte dataRef,
        int levels,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit)
    {
        hit = default;
        float dx = direction.X, dy = direction.Y, dz = direction.Z;
        if (maxDistance <= 0f || !(dx * dx + dy * dy + dz * dz > 0f))
            return false;

        int side = 1 << levels;
        int sideM1 = side - 1;
        float sideF = side;
        float ox = origin.X, oy = origin.Y, oz = origin.Z;

        // Positive-octant ray mirroring (GPU 64-tree shader technique): all moving directions become > 0!
        int flipX = 0, flipY = 0, flipZ = 0;
        if (dx < -1e-20f) { dx = -dx; ox = sideF - ox; flipX = sideM1; }
        else if (dx < 1e-20f) { dx = 0f; if (!(ox >= 0f && ox < sideF)) return false; }

        if (dy < -1e-20f) { dy = -dy; oy = sideF - oy; flipY = sideM1; }
        else if (dy < 1e-20f) { dy = 0f; if (!(oy >= 0f && oy < sideF)) return false; }

        if (dz < -1e-20f) { dz = -dz; oz = sideF - oz; flipZ = sideM1; }
        else if (dz < 1e-20f) { dz = 0f; if (!(oz >= 0f && oz < sideF)) return false; }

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

        if (dx > 0f)
        {
            float nearT = -ox * invX;
            float farT = (sideF - ox) * invX;
            if (nearT > tEnter) { tEnter = nearT; hitAxis = 1; }
            tExit = FastMin(tExit, farT);
        }
        if (dy > 0f)
        {
            float nearT = -oy * invY;
            float farT = (sideF - oy) * invY;
            if (nearT > tEnter) { tEnter = nearT; hitAxis = 2; }
            tExit = FastMin(tExit, farT);
        }
        if (dz > 0f)
        {
            float nearT = -oz * invZ;
            float farT = (sideF - oz) * invZ;
            if (nearT > tEnter) { tEnter = nearT; hitAxis = 3; }
            tExit = FastMin(tExit, farT);
        }

        float t = FastMax(tEnter, 0f);
        if (!(tExit > t))
            return false;
        if (tEnter < 0f) hitAxis = 0;

        int cx = hitAxis == 1 ? 0 : (dx > 0f ? ReconcilePos(0, sideM1, ox, dx, invX, t) : ClampFloorNonNeg(ox, 0, sideM1));
        int cy = hitAxis == 2 ? 0 : (dy > 0f ? ReconcilePos(0, sideM1, oy, dy, invY, t) : ClampFloorNonNeg(oy, 0, sideM1));
        int cz = hitAxis == 3 ? 0 : (dz > 0f ? ReconcilePos(0, sideM1, oz, dz, invZ, t) : ClampFloorNonNeg(oz, 0, sideM1));

        Span<uint> stackNodes = stackalloc uint[6];
        ref uint stackRef = ref MemoryMarshal.GetReference(stackNodes);
        uint uSide = (uint)side;
        uint leafLimit = uSide < 4u ? uSide : 4u;
        int flipLeafSlot = ((flipX & 3) << 4) | ((flipY & 3) << 2) | (flipZ & 3);
        int curShift = Tree64Codec.RootShift(levels);
        uint curNodeIdx = 0;
        int depth = 0;
        int stepCount = 0;
        int stepBudget = 3 * side + 8;

        ReadNodeMasksUnchecked(ref dataRef, 0, out ulong curChildMask, out ulong curLeafMask);

        while (stepCount < stepBudget)
        {
            if (curShift == 0)
            {
                int leafBaseX = cx & ~3;
                int leafBaseY = cy & ~3;
                int leafBaseZ = cz & ~3;
                int lx = cx & 3;
                int ly = cy & 3;
                int lz = cz & 3;

                // invX == +Inf when dx == 0, and (cx + 1) - ox > 0 strictly, so tMaxX is automatically +Inf!
                float tMaxX = ((cx + 1) - ox) * invX;
                float tMaxY = ((cy + 1) - oy) * invY;
                float tMaxZ = ((cz + 1) - oz) * invZ;

                while (stepCount < stepBudget)
                {
                    int b = ((lx << 4) | (ly << 2) | lz) ^ flipLeafSlot;
                    stepCount++;

                    if ((curLeafMask & (1UL << b)) != 0UL)
                    {
                        uint firstVal = ReadNodeFirstValueUnchecked(ref dataRef, curNodeIdx);
                        uint valIdx = firstVal + (uint)Tree64BitOps.PopCountPrefix(curLeafMask, b);
                        hit = MakeMirroredHit(t, cx ^ flipX, cy ^ flipY, cz ^ flipZ, 0,
                            hitAxis, flipX, flipY, flipZ, ReadValueUnchecked(ref dataRef, valuesOffset, valIdx), stepCount);
                        return true;
                    }

                    float tNext = FastMin(tMaxX, FastMin(tMaxY, tMaxZ));
                    if (tNext >= tExit) return false;
                    t = FastMax(t, tNext);

                    // Reverse Z -> Y -> X overwrite preserves X > Y > Z tie priority with zero extra branches!
                    if (tMaxZ <= tNext) { cz++; lz++; tMaxZ += invZ; hitAxis = 3; }
                    if (tMaxY <= tNext) { cy++; ly++; tMaxY += invY; hitAxis = 2; }
                    if (tMaxX <= tNext) { cx++; lx++; tMaxX += invX; hitAxis = 1; }

                    if ((uint)(lx | ly | lz) >= leafLimit)
                    {
                        if ((uint)(cx | cy | cz) >= uSide) return false;
                        uint diff = (uint)((leafBaseX ^ cx) | (leafBaseY ^ cy) | (leafBaseZ ^ cz));
                        int ascend = (31 - Tree64BitOps.LeadingZeroCount(diff)) >> 1;
                        depth -= ascend;
                        curShift = ascend << 1;
                        curNodeIdx = Unsafe.Add(ref stackRef, (nuint)(uint)depth);
                        ReadNodeMasksUnchecked(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask);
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
                uint firstChild = ReadNodeFirstChildUnchecked(ref dataRef, curNodeIdx);
                curNodeIdx = firstChild + (uint)Tree64BitOps.PopCountPrefix(curChildMask, cb);
                curShift -= 2;
                ReadNodeMasksUnchecked(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask);
                continue;
            }

            stepCount++;
            int blockSize = 1 << curShift;
            int alignMask = ~(blockSize - 1);
            int bx = cx & alignMask;
            int by = cy & alignMask;
            int bz = cz & alignMask;

            if ((curLeafMask & cbit) != 0UL)
            {
                uint firstVal = ReadNodeFirstValueUnchecked(ref dataRef, curNodeIdx);
                uint valIdx = firstVal + (uint)Tree64BitOps.PopCountPrefix(curLeafMask, cb);
                hit = MakeMirroredHit(t, (cx ^ flipX) & alignMask, (cy ^ flipY) & alignMask, (cz ^ flipZ) & alignMask,
                    curShift, hitAxis, flipX, flipY, flipZ, ReadValueUnchecked(ref dataRef, valuesOffset, valIdx), stepCount);
                return true;
            }

            int nextX = bx + blockSize;
            int nextY = by + blockSize;
            int nextZ = bz + blockSize;
            float tx = (nextX - ox) * invX;
            float ty = (nextY - oy) * invY;
            float tz = (nextZ - oz) * invZ;

            float tNextC = FastMin(tx, FastMin(ty, tz));
            if (tNextC >= tExit) return false;
            t = FastMax(t, tNextC);

            int oldX = cx, oldY = cy, oldZ = cz;
            if (tz <= tNextC) { cz = nextZ; hitAxis = 3; }
            else if (dz > 0f) cz = ReconcilePos(bz, nextZ - 1, oz, dz, invZ, t);

            if (ty <= tNextC) { cy = nextY; hitAxis = 2; }
            else if (dy > 0f) cy = ReconcilePos(by, nextY - 1, oy, dy, invY, t);

            if (tx <= tNextC) { cx = nextX; hitAxis = 1; }
            else if (dx > 0f) cx = ReconcilePos(bx, nextX - 1, ox, dx, invX, t);

            if ((uint)(cx | cy | cz) >= uSide) return false;

            uint cDiff = (uint)((oldX ^ cx) | (oldY ^ cy) | (oldZ ^ cz));
            if ((cDiff >> (curShift + 2)) != 0u)
            {
                int ascend = ((31 - Tree64BitOps.LeadingZeroCount(cDiff)) - curShift) >> 1;
                depth -= ascend;
                curShift += ascend << 1;
                curNodeIdx = Unsafe.Add(ref stackRef, (nuint)(uint)depth);
                ReadNodeMasksUnchecked(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask);
            }
        }

        return false;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
#else
    [MethodImpl(MethodImplOptions.NoInlining)]
#endif
    private static bool RaycastNonTree(
        ref byte dataRef,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out Tree64RayHit<T> hit)
    {
        hit = default;
        float dx = direction.X, dy = direction.Y, dz = direction.Z;
        if (maxDistance <= 0f || !(dx * dx + dy * dy + dz * dz > 0f) || kind == Tree64StorageKind.Empty)
            return false;

        int side = 1 << levels;
        int sideM1 = side - 1;
        float sideF = side;
        float ox = origin.X, oy = origin.Y, oz = origin.Z;

        int flipX = 0, flipY = 0, flipZ = 0;
        if (dx < -1e-20f) { dx = -dx; ox = sideF - ox; flipX = sideM1; }
        else if (dx < 1e-20f) { dx = 0f; if (!(ox >= 0f && ox < sideF)) return false; }

        if (dy < -1e-20f) { dy = -dy; oy = sideF - oy; flipY = sideM1; }
        else if (dy < 1e-20f) { dy = 0f; if (!(oy >= 0f && oy < sideF)) return false; }

        if (dz < -1e-20f) { dz = -dz; oz = sideF - oz; flipZ = sideM1; }
        else if (dz < 1e-20f) { dz = 0f; if (!(oz >= 0f && oz < sideF)) return false; }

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
        if (dx > 0f) { float n = -ox * invX, f = (sideF - ox) * invX; if (n > tEnter) { tEnter = n; hitAxis = 1; } tExit = FastMin(tExit, f); }
        if (dy > 0f) { float n = -oy * invY, f = (sideF - oy) * invY; if (n > tEnter) { tEnter = n; hitAxis = 2; } tExit = FastMin(tExit, f); }
        if (dz > 0f) { float n = -oz * invZ, f = (sideF - oz) * invZ; if (n > tEnter) { tEnter = n; hitAxis = 3; } tExit = FastMin(tExit, f); }

        float t = FastMax(tEnter, 0f);
        if (!(tExit > t)) return false;
        if (tEnter < 0f) hitAxis = 0;

        if (kind == Tree64StorageKind.Uniform)
        {
            T uVal = ReadValueUnchecked(ref dataRef, valuesOffset, 0);
            if (IsZero(in uVal)) return false;
            hit = MakeMirroredHit(t, 0, 0, 0, levels, hitAxis, flipX, flipY, flipZ, uVal, 1);
            return true;
        }

        int cx = hitAxis == 1 ? 0 : (dx > 0f ? ReconcilePos(0, sideM1, ox, dx, invX, t) : ClampFloorNonNeg(ox, 0, sideM1));
        int cy = hitAxis == 2 ? 0 : (dy > 0f ? ReconcilePos(0, sideM1, oy, dy, invY, t) : ClampFloorNonNeg(oy, 0, sideM1));
        int cz = hitAxis == 3 ? 0 : (dz > 0f ? ReconcilePos(0, sideM1, oz, dz, invZ, t) : ClampFloorNonNeg(oz, 0, sideM1));

        float tMaxX = ((cx + 1) - ox) * invX;
        float tMaxY = ((cy + 1) - oy) * invY;
        float tMaxZ = ((cz + 1) - oz) * invZ;

        int planeStride = side * side;
        int rx = cx ^ flipX, ry = cy ^ flipY, rz = cz ^ flipZ;
        int idx = (rx * side + ry) * side + rz;
        int dIdxX = flipX != 0 ? -planeStride : planeStride;
        int dIdxY = flipY != 0 ? -side : side;
        int dIdxZ = flipZ != 0 ? -1 : 1;
        uint uSide = (uint)side;

        int steps = 0;
        int maxSteps = 3 * side + 4;
        while (steps < maxSteps)
        {
            steps++;
            T val = ReadValueUnchecked(ref dataRef, valuesOffset, (uint)idx);
            if (!IsZero(in val))
            {
                hit = MakeMirroredHit(t, cx ^ flipX, cy ^ flipY, cz ^ flipZ, 0,
                    hitAxis, flipX, flipY, flipZ, val, steps);
                return true;
            }
            float tNext = FastMin(tMaxX, FastMin(tMaxY, tMaxZ));
            if (tNext >= tExit) return false;
            t = FastMax(t, tNext);
            if (tMaxZ <= tNext) { cz++; idx += dIdxZ; tMaxZ += invZ; hitAxis = 3; }
            if (tMaxY <= tNext) { cy++; idx += dIdxY; tMaxY += invY; hitAxis = 2; }
            if (tMaxX <= tNext) { cx++; idx += dIdxX; tMaxX += invX; hitAxis = 1; }
            if ((uint)(cx | cy | cz) >= uSide) return false;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReconcilePos(int lower, int hi, float origin, float dir, float invDir, float t)
    {
        int c = ClampFloorNonNeg(origin + dir * t, lower, hi);
        while (c < hi && ((c + 1) - origin) * invDir <= t) c++;
        while (c > lower && (c - origin) * invDir > t) c--;
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampInt(int val, int min, int max) =>
        val < min ? min : (val > max ? max : val);
}
