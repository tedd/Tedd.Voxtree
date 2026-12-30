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

internal static class Tree64SimdTables
{
    // 2 KiB L1D-resident SIMD-12 compaction table (ALG-08/SIMD-12):
    // CompressPerm8[m] packs the 0..7 bit positions set in 8-bit mask m into bytes 0..popcnt(m)-1.
    // Drives VPMOVZXBD+VPERMD (uint), VPSHUFB (byte), and UnpackLow+VPSHUFB (ushort) with one 2 KiB table!
    internal static readonly ulong[] CompressPerm8 = CreateCompressPerm8();

    // 2 KiB L1D-resident SIMD-12 inverse expansion table (ALG-08/SIMD-12):
    // ExpandPerm8[m] maps each output lane 0..7 to its packed source lane 0..popcnt(m)-1 when bit is set,
    // or 0x80 (-128 as sbyte) when bit is clear (automatically zeroes lanes via VPSHUFB or VPMOVSXBD+VPSRAD+VPANDN).
    internal static readonly ulong[] ExpandPerm8 = CreateExpandPerm8();

    private static ulong[] CreateCompressPerm8()
    {
        var table = new ulong[256];
        for (int m = 0; m < 256; m++)
        {
            ulong packed = 0UL;
            int outLane = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((m & (1 << bit)) != 0)
                {
                    packed |= (ulong)(uint)bit << (outLane << 3);
                    outLane++;
                }
            }
            table[m] = packed;
        }
        return table;
    }

    private static ulong[] CreateExpandPerm8()
    {
        var table = new ulong[256];
        for (int m = 0; m < 256; m++)
        {
            ulong packed = 0UL;
            int srcLane = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                byte ctrl = (m & (1 << bit)) != 0 ? (byte)srcLane++ : (byte)0x80;
                packed |= (ulong)ctrl << (bit << 3);
            }
            table[m] = packed;
        }
        return table;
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
    internal const byte FormatVersionV2 = 2;
    internal const int HeaderSize = 16;
    internal const int HeaderSizeV2 = 32;
    internal const int MaxLevels = 10; // up to 1024^3 sparse 64-tree

    [ThreadStatic]
    private static byte t_targetFormatVersion; // 0 or 1 = V1, 2 = V2

    internal static Tree64FormatVersion CurrentTargetFormatVersion
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => t_targetFormatVersion == FormatVersionV2 ? Tree64FormatVersion.V2 : Tree64FormatVersion.V1;
    }

    internal readonly struct FormatVersionScope : IDisposable
    {
        private readonly byte _previous;
        private readonly bool _active;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal FormatVersionScope(Tree64FormatVersion target)
        {
            byte tv = target == Tree64FormatVersion.V2 ? FormatVersionV2 : FormatVersion;
            if (tv != t_targetFormatVersion)
            {
                _previous = t_targetFormatVersion;
                t_targetFormatVersion = tv;
                _active = true;
            }
            else
            {
                _previous = 0;
                _active = false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_active)
                t_targetFormatVersion = _previous;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FormatVersionScope ScopeFormatVersion(Tree64FormatVersion version) => new(version);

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
    internal static void WriteHeaderV2(
        Span<byte> destination,
        byte sizeCode,
        int levels,
        Tree64StorageKind kind,
        uint internalNodeCount,
        uint leafNodeCount,
        uint leafNodesByteOffset,
        uint valueCount,
        uint valuesByteOffset)
    {
        uint word0 = Magic
            | ((uint)(FormatVersionV2 | (sizeCode << 4)) << 8)
            | ((uint)(byte)levels << 16)
            | ((uint)kind << 24);
        BinaryPrimitives.WriteUInt32LittleEndian(destination, word0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), internalNodeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), valueCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), valuesByteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(16, 4), leafNodeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(20, 4), leafNodesByteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(24, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(28, 4), 0u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadHeaderAny(
        ReadOnlySpan<byte> data,
        byte expectedSizeCode,
        out byte formatVersion,
        out int levels,
        out Tree64StorageKind kind,
        out uint internalOrNodeCount,
        out uint leafNodeCount,
        out uint leafNodesByteOffset,
        out uint valueCount,
        out uint valuesByteOffset)
    {
        formatVersion = 0;
        levels = 0;
        kind = default;
        internalOrNodeCount = 0;
        leafNodeCount = 0;
        leafNodesByteOffset = 0;
        valueCount = 0;
        valuesByteOffset = 0;

        if (data.Length < HeaderSize || (data.Length & 3) != 0)
            return false;

        uint word0 = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if ((byte)word0 != Magic)
            return false;

        byte verAndSize = (byte)(word0 >> 8);
        byte ver = (byte)(verAndSize & 0x0F);
        if ((verAndSize >> 4) != expectedSizeCode)
            return false;

        levels = (int)((word0 >> 16) & 0xFF);
        if ((uint)levels > MaxLevels)
            return false;

        byte rawKind = (byte)(word0 >> 24);
        if (rawKind > (byte)Tree64StorageKind.Dense)
            return false;

        kind = (Tree64StorageKind)rawKind;
        formatVersion = ver;

        if (ver == FormatVersion)
        {
            internalOrNodeCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            valueCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            valuesByteOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
            return true;
        }

        if (ver == FormatVersionV2)
        {
            if (data.Length < HeaderSizeV2)
                return false;
            internalOrNodeCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            valueCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            valuesByteOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
            leafNodeCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
            leafNodesByteOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadTrustedHeaderAny(
        ReadOnlySpan<byte> data,
        byte expectedSizeCode,
        int valueSize,
        out byte formatVersion,
        out int levels,
        out Tree64StorageKind kind,
        out uint internalOrNodeCount,
        out uint leafNodeCount,
        out uint leafNodesByteOffset,
        out uint valueCount,
        out uint valuesByteOffset)
    {
        if (!TryReadHeaderAny(data, expectedSizeCode, out formatVersion, out levels, out kind,
                out internalOrNodeCount, out leafNodeCount, out leafNodesByteOffset, out valueCount, out valuesByteOffset))
            return false;

        long len = data.Length;

        if (formatVersion == FormatVersion)
        {
            int valueAlign = valueSize > 4 ? valueSize : 4;
            if (kind == Tree64StorageKind.Empty)
                return len == HeaderSize && internalOrNodeCount == 0u && valueCount == 0u && valuesByteOffset == HeaderSize;
            if (kind == Tree64StorageKind.Uniform)
                return internalOrNodeCount == 0u && valueCount == 1u && valuesByteOffset == HeaderSize &&
                       len >= HeaderSize + AlignUp(valueSize, 4);
            if (kind == Tree64StorageKind.Dense)
            {
                if (levels > Octree.MaxLevels || internalOrNodeCount != 0u) return false;
                long expectedVoxels = 1L << (levels * 3);
                return valueCount == (uint)expectedVoxels &&
                       valuesByteOffset == (uint)AlignUp(HeaderSize, valueAlign) &&
                       len >= (long)valuesByteOffset + expectedVoxels * valueSize;
            }
            if (internalOrNodeCount == 0u) return false;
            long rawNodeEnd = HeaderSize + (long)internalOrNodeCount * Tree64Node.ByteSize;
            long expectedValOff = (rawNodeEnd + (valueAlign - 1)) & ~(long)(valueAlign - 1);
            return valuesByteOffset == (uint)expectedValOff &&
                   len >= expectedValOff + (long)valueCount * valueSize;
        }

        // FormatVersionV2
        if (kind == Tree64StorageKind.Empty)
            return len == HeaderSizeV2 && internalOrNodeCount == 0u && leafNodeCount == 0u &&
                   valueCount == 0u && leafNodesByteOffset == HeaderSizeV2 && valuesByteOffset == HeaderSizeV2;
        if (kind == Tree64StorageKind.Uniform)
            return internalOrNodeCount == 0u && leafNodeCount == 0u && valueCount == 1u &&
                   leafNodesByteOffset == HeaderSizeV2 && valuesByteOffset == HeaderSizeV2 &&
                   len >= HeaderSizeV2 + AlignUp(valueSize, 4);
        if (kind == Tree64StorageKind.Dense)
        {
            if (levels > Octree.MaxLevels || internalOrNodeCount != 0u || leafNodeCount != 0u) return false;
            long expectedVoxels = 1L << (levels * 3);
            return valueCount == (uint)expectedVoxels &&
                   leafNodesByteOffset == HeaderSizeV2 && valuesByteOffset == HeaderSizeV2 &&
                   len >= HeaderSizeV2 + expectedVoxels * valueSize;
        }

        // V2 Tree
        if (levels == 0) return false;
        if (levels <= 2)
        {
            if (internalOrNodeCount != 0u || leafNodeCount != 1u) return false;
        }
        else if (internalOrNodeCount == 0u)
        {
            return false;
        }

        long expectedLeafOff = HeaderSizeV2 + (long)internalOrNodeCount * Tree64InternalNodeV2.ByteSize;
        if (leafNodesByteOffset != (uint)expectedLeafOff) return false;
        long rawLeafEnd = expectedLeafOff + (long)leafNodeCount * Tree64LeafNodeV2.ByteSize;
        int v2Align = valueSize > 16 ? valueSize : 16;
        long expectedV2ValOff = (rawLeafEnd + (v2Align - 1)) & ~(long)(v2Align - 1);
        return valuesByteOffset == (uint)expectedV2ValOff &&
               len >= expectedV2ValOff + (long)valueCount * valueSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Tree64InternalNodeV2 ReadInternalNodeV2Unchecked(ReadOnlySpan<byte> data, uint index)
    {
        int byteOffset = HeaderSizeV2 + (int)(index << 5);
        if (BitConverter.IsLittleEndian)
            return Unsafe.ReadUnaligned<Tree64InternalNodeV2>(ref Unsafe.Add(ref MemoryMarshal.GetReference(data), byteOffset));

        var slice = data.Slice(byteOffset, Tree64InternalNodeV2.ByteSize);
        ulong cm = BinaryPrimitives.ReadUInt32LittleEndian(slice)
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
        ulong lm = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4))
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4)) << 32);
        uint fc = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(16, 4));
        uint fv = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(20, 4));
        uint fl = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(24, 4));
        return new Tree64InternalNodeV2(cm, lm, fc, fv, fl);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Tree64LeafNodeV2 ReadLeafNodeV2Unchecked(ReadOnlySpan<byte> data, uint leafNodesByteOffset, uint index)
    {
        int byteOffset = (int)leafNodesByteOffset + (int)(index << 4);
        if (BitConverter.IsLittleEndian)
            return Unsafe.ReadUnaligned<Tree64LeafNodeV2>(ref Unsafe.Add(ref MemoryMarshal.GetReference(data), byteOffset));

        var slice = data.Slice(byteOffset, Tree64LeafNodeV2.ByteSize);
        ulong lm = BinaryPrimitives.ReadUInt32LittleEndian(slice)
            | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(4, 4)) << 32);
        uint fv = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(8, 4));
        uint pc = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(12, 4));
        return new Tree64LeafNodeV2(lm, fv, pc);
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

    /// <summary>
    /// Validates the 16-byte header and top-level buffer byte bounds in O(1) without walking internal nodes.
    /// Intended for already-verified or trusted engine/GPU buffers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadTrustedHeader(
        ReadOnlySpan<byte> data,
        byte expectedSizeCode,
        int valueSize,
        out int levels,
        out Tree64StorageKind kind,
        out uint nodeCount,
        out uint valueCount,
        out uint valuesByteOffset)
    {
        if (!TryReadHeader(data, expectedSizeCode, out levels, out kind, out nodeCount, out valueCount, out valuesByteOffset))
            return false;

        int valueAlign = valueSize > 4 ? valueSize : 4;
        long len = data.Length;

        if (kind == Tree64StorageKind.Empty)
            return len == HeaderSize && nodeCount == 0u && valueCount == 0u && valuesByteOffset == HeaderSize;

        if (kind == Tree64StorageKind.Uniform)
            return nodeCount == 0u && valueCount == 1u && valuesByteOffset == HeaderSize &&
                   len >= HeaderSize + AlignUp(valueSize, 4);

        if (kind == Tree64StorageKind.Dense)
        {
            if (levels > Octree.MaxLevels || nodeCount != 0u) return false;
            long expectedVoxels = 1L << (levels * 3);
            return valueCount == (uint)expectedVoxels &&
                   valuesByteOffset == (uint)AlignUp(HeaderSize, valueAlign) &&
                   len >= (long)valuesByteOffset + expectedVoxels * valueSize;
        }

        // Tree
        if (nodeCount == 0u) return false;
        long rawNodeEnd = HeaderSize + (long)nodeCount * Tree64Node.ByteSize;
        long expectedValOff = (rawNodeEnd + (valueAlign - 1)) & ~(long)(valueAlign - 1);
        return valuesByteOffset == (uint)expectedValOff &&
               len >= expectedValOff + (long)valueCount * valueSize;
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

#if NET10_0_OR_GREATER
[InlineArray(4)]
internal struct Tree64NodeStack4
{
    private uint _element0;
}

internal struct Tree64ValidateFrame
{
    public uint Cur;
    public uint End;
    public int Shift;
}

[InlineArray(8)]
internal struct Tree64ValidateFrameStack8
{
    private Tree64ValidateFrame _element0;
}
#endif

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
        int hdr = Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2
            ? Tree64Codec.HeaderSizeV2
            : Tree64Codec.HeaderSize;
        return IsZero(in value)
            ? hdr
            : hdr + Tree64Codec.AlignUp(ValueSize, 4);
    }

    internal static bool TryBuildUniform(T value, int levels, Span<byte> destination, out int bytesWritten)
    {
        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
            return TryBuildUniformV2(value, levels, destination, out bytesWritten);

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
        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
            return BuildUniformOwnedV2(value, levels);

        var encoded = new byte[GetUniformSize(in value, levels)];
        TryBuildUniform(value, levels, encoded, out _);
        return encoded;
    }

    internal static int GetMaximumSize(int levels)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        if (levels == 0)
            return Tree64Codec.HeaderSizeV2 + Tree64Codec.AlignUp(ValueSize, 4);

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
        // Add +32 B headroom so buffers sized via GetMaximumSize fit both Format v1 and Format v2 across all levels 0..10.
        long nodeEnd = Tree64Codec.HeaderSizeV2 + totalNodes * Tree64Node.ByteSize;
        long valStart = (nodeEnd + Math.Max(16, ValueAlignment) - 1) & ~(long)(Math.Max(16, ValueAlignment) - 1);
        long total = (valStart + maxValues * ValueSize + 3) & ~3L;
        return checked((int)total);
    }

    internal static bool IsWellFormed(ReadOnlySpan<byte> data, out int levels, out Tree64StorageKind kind)
    {
        if (!Tree64Codec.TryReadHeaderAny(data, VoxelType<T>.SizeCode, out byte ver, out levels, out kind,
                out uint nodeCount, out uint leafNodeCount, out uint leafNodesOffset, out uint valueCount, out uint valuesOffset))
            return false;

        if (ver == Tree64Codec.FormatVersionV2)
            return IsWellFormedV2Body(data, levels, kind, nodeCount, leafNodeCount, leafNodesOffset, valueCount, valuesOffset);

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

                return ValidateTreeIterative(data, levels, nodeCount, valueCount);
            }

            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMarkContiguousRange64(ref ulong bitsetRef, uint start, int count)
    {
        // Marks contiguous bit range [start .. start + count) for count in 1..64 in O(1) (1-2 ulong words, ALG-13).
        nuint w = (nuint)(start >> 6);
        int shift = (int)(start & 63u);
        int loBits = 64 - shift;
        if (count <= loBits)
        {
            ulong mask = count == 64 ? ulong.MaxValue : (((1UL << count) - 1UL) << shift);
            ref ulong slot = ref Unsafe.Add(ref bitsetRef, w);
            ulong cur = slot;
            if ((cur & mask) != 0UL) return false;
            slot = cur | mask;
            return true;
        }
        else
        {
            ulong loMask = ulong.MaxValue << shift;
            ulong hiMask = (1UL << (count - loBits)) - 1UL;
            ref ulong slot0 = ref Unsafe.Add(ref bitsetRef, w);
            ref ulong slot1 = ref Unsafe.Add(ref bitsetRef, w + 1);
            ulong c0 = slot0;
            ulong c1 = slot1;
            if (((c0 & loMask) | (c1 & hiMask)) != 0UL) return false;
            slot0 = c0 | loMask;
            slot1 = c1 | hiMask;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadNodeRaw(
        ReadOnlySpan<byte> data, ref byte dataRef, uint nodeIndex,
        out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal)
    {
        if (BitConverter.IsLittleEndian)
        {
            nuint off = (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize;
            ref byte nr = ref Unsafe.Add(ref dataRef, off);
            childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
            return;
        }

        Tree64Node n = Tree64Codec.ReadNodeUnchecked(data, nodeIndex);
        childMask = n.ChildMask;
        leafMask = n.LeafMask;
        firstChild = n.FirstChildIndex;
        firstVal = n.FirstValueIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ValidateLeafRange(
        ReadOnlySpan<byte> data,
        ref byte dataRef,
        uint firstLeaf,
        int leafNodeCount,
        uint valueCount,
        ref ulong valBitsRef,
        ref uint totalLeafValues)
    {
        if (BitConverter.IsLittleEndian)
        {
            nuint byteOff = (nuint)Tree64Codec.HeaderSize + (nuint)firstLeaf * Tree64Node.ByteSize;
            for (int i = 0; i < leafNodeCount; i++, byteOff += Tree64Node.ByteSize)
            {
                ref byte nr = ref Unsafe.Add(ref dataRef, byteOff);
                if (Unsafe.ReadUnaligned<ulong>(ref nr) != 0UL)
                    return false;
                ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                int lc = Tree64BitOps.PopCount(leafMask);
                if (lc > 0)
                {
                    uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                    if ((ulong)fv + (ulong)lc > valueCount)
                        return false;
                    if (!TryMarkContiguousRange64(ref valBitsRef, fv, lc))
                        return false;
                    totalLeafValues += (uint)lc;
                }
            }
            return true;
        }

        for (int i = 0; i < leafNodeCount; i++)
        {
            Tree64Node n = Tree64Codec.ReadNodeUnchecked(data, firstLeaf + (uint)i);
            if (n.ChildMask != 0UL)
                return false;
            int lc = Tree64BitOps.PopCount(n.LeafMask);
            if (lc > 0)
            {
                if ((ulong)n.FirstValueIndex + (ulong)lc > valueCount)
                    return false;
                if (!TryMarkContiguousRange64(ref valBitsRef, n.FirstValueIndex, lc))
                    return false;
                totalLeafValues += (uint)lc;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryClaimMonotonicRange(uint start, uint count, ref uint lo, ref uint hi)
    {
        uint avail = hi - lo;
        if (count > avail)
            return false;
        if (start == lo)
        {
            lo = start + count;
            return true;
        }
        if (start == hi - count)
        {
            hi = start;
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ValidateLeafRangeMonotonic(
        ref byte dataRef,
        uint firstLeaf,
        int leafNodeCount,
        uint valueCount,
        ref uint nextValLo,
        ref uint nextValHi)
    {
        // Returns: 1 = ok, 0 = invalid tree, -1 = non-monotonic layout (fall back to bitset validator).
        nuint byteOff = (nuint)Tree64Codec.HeaderSize + (nuint)firstLeaf * Tree64Node.ByteSize;
        uint lo = nextValLo;
        uint hi = nextValHi;
        for (int i = 0; i < leafNodeCount; i++, byteOff += Tree64Node.ByteSize)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, byteOff);
            if (Unsafe.ReadUnaligned<ulong>(ref nr) != 0UL)
                return 0;
            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            uint lc = (uint)Tree64BitOps.PopCount(leafMask);
            if (lc != 0u)
            {
                uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                if ((ulong)fv + lc > valueCount)
                    return 0;
                if (fv == lo && lc <= hi - lo)
                    lo = fv + lc;
                else if (lc <= hi - lo && fv == hi - lc)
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
    private static bool ValidateTreeIterative(
        ReadOnlySpan<byte> data,
        int levels,
        uint nodeCount,
        uint valueCount)
    {
        // Zero-allocation, zero-bitset, zero-localloc double-ended monotonic interval validator (ALG-01/ALG-05/JIT-03b).
        // Any valid non-monotonic (e.g., GPU atomic-allocated) or big-endian layout falls back cleanly to exact bitsets.
        if (!BitConverter.IsLittleEndian)
            return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);

        ref byte dataRef = ref MemoryMarshal.GetReference(data);

        uint nextNodeLo = 1u;
        uint nextNodeHi = nodeCount;
        uint nextValLo = 0u;
        uint nextValHi = valueCount;

        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootValidMask = Tree64Codec.RootActiveMask(levels);

        ref byte rnr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize);
        ulong rChildMask = Unsafe.ReadUnaligned<ulong>(ref rnr);
        ulong rLeafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rnr, 8));
        uint rFirstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rnr, 16));
        uint rFirstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref rnr, 20));

        if ((rChildMask & rLeafMask) != 0UL || ((rChildMask | rLeafMask) & ~rootValidMask) != 0UL)
            return false;
        if (rootShift == 0 && rChildMask != 0UL)
            return false;

        int rLeafCount = Tree64BitOps.PopCount(rLeafMask);
        if (rLeafCount > 0)
        {
            if ((ulong)rFirstVal + (ulong)rLeafCount > valueCount)
                return false;
            if (!TryClaimMonotonicRange(rFirstVal, (uint)rLeafCount, ref nextValLo, ref nextValHi))
                return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
        }

        int rChildCount = Tree64BitOps.PopCount(rChildMask);
        if (rChildCount == 0)
            return nextNodeLo == nextNodeHi && nextValLo == nextValHi;

        if (rFirstChild == 0u || (ulong)rFirstChild + (ulong)rChildCount > nodeCount)
            return false;
        if (!TryClaimMonotonicRange(rFirstChild, (uint)rChildCount, ref nextNodeLo, ref nextNodeHi))
            return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);

        if (rootShift == 2)
        {
            int status = ValidateLeafRangeMonotonic(ref dataRef, rFirstChild, rChildCount, valueCount, ref nextValLo, ref nextValHi);
            if (status < 0) return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
            return status > 0 && nextNodeLo == nextNodeHi && nextValLo == nextValHi;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Tree64ValidateFrameStack8 stack);
        ref Tree64ValidateFrame stackRef = ref Unsafe.As<Tree64ValidateFrameStack8, Tree64ValidateFrame>(ref stack);
#else
        Span<uint> stackCur = stackalloc uint[8];
        Span<uint> stackEnd = stackalloc uint[8];
        Span<int> stackShift = stackalloc int[8];
        ref uint scRef = ref MemoryMarshal.GetReference(stackCur);
        ref uint seRef = ref MemoryMarshal.GetReference(stackEnd);
        ref int ssRef = ref MemoryMarshal.GetReference(stackShift);
#endif
        int sp = 1;
#if NET10_0_OR_GREATER
        stackRef = new Tree64ValidateFrame { Cur = rFirstChild, End = rFirstChild + (uint)rChildCount, Shift = rootShift - 2 };
#else
        scRef = rFirstChild;
        seRef = rFirstChild + (uint)rChildCount;
        ssRef = rootShift - 2;
#endif

        while (sp > 0)
        {
            nuint top = (nuint)(uint)(sp - 1);
#if NET10_0_OR_GREATER
            ref Tree64ValidateFrame f = ref Unsafe.Add(ref stackRef, top);
            uint cur = f.Cur;
            uint end = f.End;
            int shift = f.Shift;
#else
            int shift = Unsafe.Add(ref ssRef, top);
            uint cur = Unsafe.Add(ref scRef, top);
            uint end = Unsafe.Add(ref seRef, top);
#endif

            if (shift == 2)
            {
                sp--;
                nuint nByteOff = (nuint)Tree64Codec.HeaderSize + (nuint)cur * Tree64Node.ByteSize;
                nuint nByteEnd = (nuint)Tree64Codec.HeaderSize + (nuint)end * Tree64Node.ByteSize;
                for (; nByteOff < nByteEnd; nByteOff += Tree64Node.ByteSize)
                {
                    ref byte nr = ref Unsafe.Add(ref dataRef, nByteOff);
                    ulong cm = Unsafe.ReadUnaligned<ulong>(ref nr);
                    ulong lm = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
                    if ((cm & lm) != 0UL)
                        return false;

                    int lc = Tree64BitOps.PopCount(lm);
                    uint fv = 0u;
                    bool claimedCoarse = false;
                    if (lc > 0)
                    {
                        fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
                        if ((ulong)fv + (ulong)lc > valueCount)
                            return false;
                        claimedCoarse = TryClaimMonotonicRange(fv, (uint)lc, ref nextValLo, ref nextValHi);
                    }

                    int cc = Tree64BitOps.PopCount(cm);
                    if (cc > 0)
                    {
                        uint fc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
                        if (fc == 0u || (ulong)fc + (ulong)cc > nodeCount)
                            return false;
                        if (!TryClaimMonotonicRange(fc, (uint)cc, ref nextNodeLo, ref nextNodeHi))
                            return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
                        int status = ValidateLeafRangeMonotonic(ref dataRef, fc, cc, valueCount, ref nextValLo, ref nextValHi);
                        if (status <= 0)
                            return status < 0 && ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
                    }

                    if (lc > 0 && !claimedCoarse)
                    {
                        if (!TryClaimMonotonicRange(fv, (uint)lc, ref nextValLo, ref nextValHi))
                            return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
                    }
                }
                continue;
            }

            uint next = cur + 1u;
            if (next < end)
            {
#if NET10_0_OR_GREATER
                f.Cur = next;
#else
                Unsafe.Add(ref scRef, top) = next;
#endif
            }
            else
            {
                sp--;
            }

            ref byte hnr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)cur * Tree64Node.ByteSize);
            ulong childMask = Unsafe.ReadUnaligned<ulong>(ref hnr);
            ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hnr, 8));
            if ((childMask & leafMask) != 0UL)
                return false;

            int leafCount = Tree64BitOps.PopCount(leafMask);
            if (leafCount > 0)
            {
                uint firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref hnr, 20));
                if ((ulong)firstVal + (ulong)leafCount > valueCount)
                    return false;
                if (!TryClaimMonotonicRange(firstVal, (uint)leafCount, ref nextValLo, ref nextValHi))
                    return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);
            }

            int childCount = Tree64BitOps.PopCount(childMask);
            if (childCount > 0)
            {
                uint firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref hnr, 16));
                if (firstChild == 0u || (ulong)firstChild + (ulong)childCount > nodeCount)
                    return false;
                if (!TryClaimMonotonicRange(firstChild, (uint)childCount, ref nextNodeLo, ref nextNodeHi))
                    return ValidateTreeBitsetFallback(data, levels, nodeCount, valueCount);

                nuint push = (nuint)(uint)sp;
#if NET10_0_OR_GREATER
                Unsafe.Add(ref stackRef, push) = new Tree64ValidateFrame
                {
                    Cur = firstChild,
                    End = firstChild + (uint)childCount,
                    Shift = shift - 2
                };
#else
                Unsafe.Add(ref scRef, push) = firstChild;
                Unsafe.Add(ref seRef, push) = firstChild + (uint)childCount;
                Unsafe.Add(ref ssRef, push) = shift - 2;
#endif
                sp++;
            }
        }

        return nextNodeLo == nextNodeHi && nextValLo == nextValHi;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ValidateTreeBitsetFallback(
        ReadOnlySpan<byte> data,
        int levels,
        uint nodeCount,
        uint valueCount)
    {
        // Verify DAG-free, cycle-free, strictly disjoint tree topology and value ranges
        // across both CPU post-order and GPU breadth-first atomic node layouts.
        int nodeMaskWords = (int)(((ulong)nodeCount + 63UL) >> 6);
        int valMaskWords = (int)(((ulong)valueCount + 63UL) >> 6);
        ulong[]? rentedNodeMask = null;
        ulong[]? rentedValMask = null;
        Span<ulong> visitedNodes = nodeMaskWords <= 256
            ? stackalloc ulong[256].Slice(0, nodeMaskWords)
            : (rentedNodeMask = ArrayPool<ulong>.Shared.Rent(nodeMaskWords)).AsSpan(0, nodeMaskWords);
        Span<ulong> visitedVals = valMaskWords == 0
            ? Span<ulong>.Empty
            : (valMaskWords <= 512
                ? stackalloc ulong[512].Slice(0, valMaskWords)
                : (rentedValMask = ArrayPool<ulong>.Shared.Rent(valMaskWords)).AsSpan(0, valMaskWords));
        visitedNodes.Clear();
        visitedVals.Clear();

        try
        {
            ref byte dataRef = ref MemoryMarshal.GetReference(data);
            ref ulong nodeBitsRef = ref MemoryMarshal.GetReference(visitedNodes);
            ref ulong valBitsRef = ref MemoryMarshal.GetReference(visitedVals);

            // Validate root (node 0)
            nodeBitsRef = 1UL;
            uint visitedNodeCount = 1u;
            uint totalLeafValues = 0u;

            int rootShift = Tree64Codec.RootShift(levels);
            ulong rootValidMask = Tree64Codec.RootActiveMask(levels);

            ReadNodeRaw(data, ref dataRef, 0u, out ulong rChildMask, out ulong rLeafMask, out uint rFirstChild, out uint rFirstVal);
            if ((rChildMask & rLeafMask) != 0UL)
                return false;
            if (((rChildMask | rLeafMask) & ~rootValidMask) != 0UL)
                return false;
            if (rootShift == 0 && rChildMask != 0UL)
                return false;

            int rLeafCount = Tree64BitOps.PopCount(rLeafMask);
            if (rLeafCount > 0)
            {
                if ((ulong)rFirstVal + (ulong)rLeafCount > valueCount)
                    return false;
                if (!TryMarkContiguousRange64(ref valBitsRef, rFirstVal, rLeafCount))
                    return false;
                totalLeafValues += (uint)rLeafCount;
            }

            int rChildCount = Tree64BitOps.PopCount(rChildMask);
            if (rChildCount == 0)
                return visitedNodeCount == nodeCount && totalLeafValues == valueCount;

            if (rFirstChild == 0u || (ulong)rFirstChild + (ulong)rChildCount > nodeCount)
                return false;
            if (!TryMarkContiguousRange64(ref nodeBitsRef, rFirstChild, rChildCount))
                return false;
            visitedNodeCount += (uint)rChildCount;

            if (rootShift == 2)
            {
                if (!ValidateLeafRange(data, ref dataRef, rFirstChild, rChildCount, valueCount, ref valBitsRef, ref totalLeafValues))
                    return false;
                return visitedNodeCount == nodeCount && totalLeafValues == valueCount;
            }

            // MaxLevels == 10 -> RootShift <= 8 -> iterative stack holds at most 4 frames (shifts 6, 4, 2).
            Span<uint> stackCur = stackalloc uint[6];
            Span<uint> stackEnd = stackalloc uint[6];
            Span<int> stackShift = stackalloc int[6];
            ref uint scRef = ref MemoryMarshal.GetReference(stackCur);
            ref uint seRef = ref MemoryMarshal.GetReference(stackEnd);
            ref int ssRef = ref MemoryMarshal.GetReference(stackShift);

            scRef = rFirstChild;
            seRef = rFirstChild + (uint)rChildCount;
            ssRef = rootShift - 2;
            int sp = 1;

            while (sp > 0)
            {
                nuint top = (nuint)(uint)(sp - 1);
                int shift = Unsafe.Add(ref ssRef, top);
                uint cur = Unsafe.Add(ref scRef, top);
                uint end = Unsafe.Add(ref seRef, top);

                if (shift == 2)
                {
                    // Stream entire shift==2 sibling range and validate their shift==0 leaf children inline!
                    sp--;
                    for (uint n = cur; n < end; n++)
                    {
                        ReadNodeRaw(data, ref dataRef, n, out ulong cm, out ulong lm, out uint fc, out uint fv);
                        if ((cm & lm) != 0UL)
                            return false;

                        int lc = Tree64BitOps.PopCount(lm);
                        if (lc > 0)
                        {
                            if ((ulong)fv + (ulong)lc > valueCount)
                                return false;
                            if (!TryMarkContiguousRange64(ref valBitsRef, fv, lc))
                                return false;
                            totalLeafValues += (uint)lc;
                        }

                        int cc = Tree64BitOps.PopCount(cm);
                        if (cc > 0)
                        {
                            if (fc == 0u || (ulong)fc + (ulong)cc > nodeCount)
                                return false;
                            if (!TryMarkContiguousRange64(ref nodeBitsRef, fc, cc))
                                return false;
                            visitedNodeCount += (uint)cc;
                            if (!ValidateLeafRange(data, ref dataRef, fc, cc, valueCount, ref valBitsRef, ref totalLeafValues))
                                return false;
                        }
                    }
                    continue;
                }

                uint next = cur + 1u;
                if (next < end)
                    Unsafe.Add(ref scRef, top) = next;
                else
                    sp--;

                ReadNodeRaw(data, ref dataRef, cur, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal);
                if ((childMask & leafMask) != 0UL)
                    return false;

                int leafCount = Tree64BitOps.PopCount(leafMask);
                if (leafCount > 0)
                {
                    if ((ulong)firstVal + (ulong)leafCount > valueCount)
                        return false;
                    if (!TryMarkContiguousRange64(ref valBitsRef, firstVal, leafCount))
                        return false;
                    totalLeafValues += (uint)leafCount;
                }

                int childCount = Tree64BitOps.PopCount(childMask);
                if (childCount > 0)
                {
                    if (firstChild == 0u || (ulong)firstChild + (ulong)childCount > nodeCount)
                        return false;
                    if (!TryMarkContiguousRange64(ref nodeBitsRef, firstChild, childCount))
                        return false;
                    visitedNodeCount += (uint)childCount;

                    nuint push = (nuint)(uint)sp;
                    Unsafe.Add(ref scRef, push) = firstChild;
                    Unsafe.Add(ref seRef, push) = firstChild + (uint)childCount;
                    Unsafe.Add(ref ssRef, push) = shift - 2;
                    sp++;
                }
            }

            return visitedNodeCount == nodeCount && totalLeafValues == valueCount;
        }
        finally
        {
            if (rentedNodeMask is not null) ArrayPool<ulong>.Shared.Return(rentedNodeMask);
            if (rentedValMask is not null) ArrayPool<ulong>.Shared.Return(rentedValMask);
        }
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

    [ThreadStatic]
    private static Tree64ConverterScratch<T>? t_callerScratch;

    internal readonly struct ScratchScope : IDisposable
    {
        private readonly Tree64ConverterScratch<T>? _previous;
        private readonly bool _active;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ScratchScope(Tree64ConverterScratch<T>? scratch)
        {
            if (scratch is not null)
            {
                _previous = t_callerScratch;
                t_callerScratch = scratch;
                _active = true;
            }
            else
            {
                _previous = null;
                _active = false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_active)
                t_callerScratch = _previous;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ScratchScope ScopeScratch(Tree64ConverterScratch<T>? scratch) => new(scratch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Tree64Codec.FormatVersionScope ScopeBuildFormat(Tree64BuildOptions options) =>
        Tree64Codec.ScopeFormatVersion(options.FormatVersion);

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

        private Tree64ConverterScratch<T>? _borrowedFrom;

        public TopDownScratch(int initialNodes, int initialValues)
        {
            var caller = t_callerScratch;
            if (caller is not null)
            {
                t_callerScratch = null; // Prevent reentrant aliasing while active
                _borrowedFrom = caller;
                Nodes = caller.EnsureNodes(initialNodes);
                NodeStart = 0;
                NodeCount = 1;
                NodeCapacity = Nodes.Length;
                OwnsNodes = false;

                Values = caller.EnsureValues(initialValues);
                ValueStart = 0;
                ValueCount = 0;
                ValueCapacity = Values.Length;
                OwnsValues = false;
                return;
            }

            _borrowedFrom = null;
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
            _borrowedFrom = null;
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref T ReserveValuesWithSlack(int count, int slack, out uint start)
        {
            int needed = ValueCount + count + slack;
            if (needed > ValueCapacity)
                GrowValues(needed);
            start = (uint)ValueCount;
            int absStart = ValueStart + ValueCount;
            ValueCount += count;
#if NET10_0_OR_GREATER
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Values), (nuint)(uint)absStart);
#else
            return ref Values[absStart];
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureValueCapacity(int needed)
        {
            if (needed > ValueCapacity)
                GrowValues(needed);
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
            var borrowed = _borrowedFrom;
            if (borrowed is not null)
            {
                if (OwnsNodes && Nodes is not null) borrowed.AdoptNodes(Nodes);
                if (OwnsValues && Values is not null) borrowed.AdoptValues(Values);
                Nodes = null!;
                Values = null!;
                OwnsNodes = false;
                OwnsValues = false;
                _borrowedFrom = null;
                t_callerScratch = borrowed;
                return;
            }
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

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildSubtreeTopDown(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels));

            return FinalizeOwned(ref scratch, levels, in root);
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

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildSubtreeTopDown(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels));

            return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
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

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildLeafTopDown<TSampler>(
        ref TSampler sampler,
        ref TopDownScratch scratch,
        int baseX,
        int baseY,
        int baseZ,
        ulong activeMask)
        where TSampler : struct, ITree64Sampler<T>
    {
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf64<T> slotBuf);
        ref T slotRef = ref Unsafe.As<InlineBuf64<T>, T>(ref slotBuf);
        Span<T> slotValues = MemoryMarshal.CreateSpan(ref slotRef, 64);
#else
        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
#endif
        sampler.ClassifyNode(baseX, baseY, baseZ, 0, activeMask, out _, out ulong leafMask, slotValues);

        leafMask &= activeMask;
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

#if NET10_0_OR_GREATER
        if (Avx2.IsSupported && Ssse3.IsSupported && activeMask == Tree64Codec.FullActiveMask)
        {
            if (ValueSize == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref slotRef);
                Vector256<ushort> v0 = Vector256.LoadUnsafe(ref sRef, 0);
                Vector256<ushort> v1 = Vector256.LoadUnsafe(ref sRef, 16);
                Vector256<ushort> v2 = Vector256.LoadUnsafe(ref sRef, 32);
                Vector256<ushort> v3 = Vector256.LoadUnsafe(ref sRef, 48);
                Vector256<ushort> z = Vector256<ushort>.Zero;

                Vector256<sbyte> p01 = Avx2.PackSignedSaturate(
                    Avx2.CompareEqual(v0, z).AsInt16(), Avx2.CompareEqual(v1, z).AsInt16());
                Vector256<sbyte> p23 = Avx2.PackSignedSaturate(
                    Avx2.CompareEqual(v2, z).AsInt16(), Avx2.CompareEqual(v3, z).AsInt16());
                uint zLo = (uint)Avx2.MoveMask(Avx2.Permute4x64(p01.AsUInt64(), 0b11_01_10_00).AsByte());
                uint zHi = (uint)Avx2.MoveMask(Avx2.Permute4x64(p23.AsUInt64(), 0b11_01_10_00).AsByte());
                leafMask &= ~(zLo | ((ulong)zHi << 32));
                if (leafMask == 0UL)
                    return SubtreeOutcome.Empty;

                if (leafMask == ulong.MaxValue)
                {
                    Vector256<ushort> vF = Vector256.Create(sRef);
                    if ((((v0 ^ vF) | (v1 ^ vF)) | ((v2 ^ vF) | (v3 ^ vF))) == z)
                        return SubtreeOutcome.Uniform(slotRef);

                    ref ushort dFull = ref Unsafe.As<T, ushort>(ref scratch.ReserveValues(64, out uint fvFull));
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 16);
                    v2.StoreUnsafe(ref dFull, 32); v3.StoreUnsafe(ref dFull, 48);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fvFull));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref ushort dstS = ref Unsafe.As<T, ushort>(ref scratch.ReserveValuesWithSlack(cnt, 8, out uint fvIdx));
                CompactLeaf64UInt16(leafMask, ref sRef, ref dstS);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
            }

            if (ValueSize == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref slotRef);
                Vector256<uint> v0 = Vector256.LoadUnsafe(ref uRef, 0);
                Vector256<uint> v1 = Vector256.LoadUnsafe(ref uRef, 8);
                Vector256<uint> v2 = Vector256.LoadUnsafe(ref uRef, 16);
                Vector256<uint> v3 = Vector256.LoadUnsafe(ref uRef, 24);
                Vector256<uint> v4 = Vector256.LoadUnsafe(ref uRef, 32);
                Vector256<uint> v5 = Vector256.LoadUnsafe(ref uRef, 40);
                Vector256<uint> v6 = Vector256.LoadUnsafe(ref uRef, 48);
                Vector256<uint> v7 = Vector256.LoadUnsafe(ref uRef, 56);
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
                leafMask &= ~zm;
                if (leafMask == 0UL)
                    return SubtreeOutcome.Empty;

                if (leafMask == ulong.MaxValue)
                {
                    Vector256<uint> vF = Vector256.Create(uRef);
                    Vector256<uint> diff =
                        ((v0 ^ vF) | (v1 ^ vF)) | ((v2 ^ vF) | (v3 ^ vF)) |
                        ((v4 ^ vF) | (v5 ^ vF)) | ((v6 ^ vF) | (v7 ^ vF));
                    if (diff == z)
                        return SubtreeOutcome.Uniform(slotRef);

                    ref uint dFull = ref Unsafe.As<T, uint>(ref scratch.ReserveValues(64, out uint fvFull));
                    v0.StoreUnsafe(ref dFull, 0);  v1.StoreUnsafe(ref dFull, 8);
                    v2.StoreUnsafe(ref dFull, 16); v3.StoreUnsafe(ref dFull, 24);
                    v4.StoreUnsafe(ref dFull, 32); v5.StoreUnsafe(ref dFull, 40);
                    v6.StoreUnsafe(ref dFull, 48); v7.StoreUnsafe(ref dFull, 56);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fvFull));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref uint dstU = ref Unsafe.As<T, uint>(ref scratch.ReserveValuesWithSlack(cnt, 8, out uint fvIdx));
                CompactLeaf64UInt32(leafMask, ref uRef, ref dstU);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
            }

            if (ValueSize == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref slotRef);
                Vector256<byte> v0 = Vector256.LoadUnsafe(ref bRef, 0);
                Vector256<byte> v1 = Vector256.LoadUnsafe(ref bRef, 32);
                Vector256<byte> z = Vector256<byte>.Zero;
                ulong zm =
                    (ulong)Vector256.Equals(v0, z).ExtractMostSignificantBits() |
                    ((ulong)Vector256.Equals(v1, z).ExtractMostSignificantBits() << 32);
                leafMask &= ~zm;
                if (leafMask == 0UL)
                    return SubtreeOutcome.Empty;

                if (leafMask == ulong.MaxValue)
                {
                    Vector256<byte> vF = Vector256.Create(bRef);
                    if (((v0 ^ vF) | (v1 ^ vF)) == z)
                        return SubtreeOutcome.Uniform(slotRef);

                    ref byte dFull = ref Unsafe.As<T, byte>(ref scratch.ReserveValues(64, out uint fvFull));
                    v0.StoreUnsafe(ref dFull, 0);
                    v1.StoreUnsafe(ref dFull, 32);
                    return SubtreeOutcome.FromNode(new Tree64Node(0UL, ulong.MaxValue, 0u, fvFull));
                }

                int cnt = BitOperations.PopCount(leafMask);
                ref byte dstB = ref Unsafe.As<T, byte>(ref scratch.ReserveValuesWithSlack(cnt, 8, out uint fvIdx));
                CompactLeaf64Byte(leafMask, ref bRef, ref dstB);
                return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
            }
        }
#endif

        int maxCount = Tree64BitOps.PopCount(leafMask);
        int savedValCount = scratch.ValueCount;
        ref T dst = ref scratch.ReserveValues(maxCount, out uint firstValIdx);

        nuint outIdx = 0;
        T firstVal = default;
        bool allSame = true;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            T v = Unsafe.Add(ref slotRef, (nuint)(uint)b);
            if (IsZero(in v))
            {
                leafMask &= ~(1UL << b);
            }
            else
            {
                if (outIdx == 0)
                    firstVal = v;
                else if (allSame && !AreEqual(in v, in firstVal))
                    allSame = false;
                Unsafe.Add(ref dst, outIdx++) = v;
            }
            rem &= rem - 1UL;
        }

        if (outIdx == 0)
        {
            scratch.ValueCount = savedValCount;
            return SubtreeOutcome.Empty;
        }
        if (leafMask == activeMask && allSame)
        {
            scratch.ValueCount = savedValCount;
            return SubtreeOutcome.Uniform(firstVal);
        }

        scratch.ValueCount = savedValCount + (int)outIdx;
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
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
        if (childShift == 0)
            return BuildLeafTopDown(ref sampler, ref scratch, baseX, baseY, baseZ, activeMask);

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf64<T> slotBuf);
        ref T slotRef = ref Unsafe.As<InlineBuf64<T>, T>(ref slotBuf);
        Span<T> slotValues = MemoryMarshal.CreateSpan(ref slotRef, 64);
#else
        Span<T> slotValues = stackalloc T[64];
        ref T slotRef = ref MemoryMarshal.GetReference(slotValues);
#endif
        sampler.ClassifyNode(baseX, baseY, baseZ, childShift, activeMask, out ulong subMask, out ulong leafMask, slotValues);

        subMask &= activeMask;
        leafMask &= activeMask & ~subMask;

        ulong checkLeaves = leafMask;
        while (checkLeaves != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(checkLeaves);
            if (IsZero(in Unsafe.Add(ref slotRef, (nuint)(uint)b)))
                leafMask &= ~(1UL << b);
            checkLeaves &= checkLeaves - 1UL;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf64<Tree64Node> readyBuf);
        ref Tree64Node readyRef = ref Unsafe.As<InlineBuf64<Tree64Node>, Tree64Node>(ref readyBuf);
#else
        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        ref Tree64Node readyRef = ref MemoryMarshal.GetReference(readyChildren);
#endif
        int readyChildCount = 0;

        if (subMask != 0UL)
        {
            ulong remainingSub = subMask;
            int step = 1 << childShift;
            int nextShift = childShift - 2;
            while (remainingSub != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(remainingSub);
                ulong bit = 1UL << b;
                remainingSub &= remainingSub - 1UL;

                int cx = baseX + ((b >> 4) & 3) * step;
                int cy = baseY + ((b >> 2) & 3) * step;
                int cz = baseZ + (b & 3) * step;

                var subOutcome = nextShift == 0
                    ? BuildLeafTopDown(ref sampler, ref scratch, cx, cy, cz, Tree64Codec.FullActiveMask)
                    : BuildSubtreeTopDown(ref sampler, ref scratch, cx, cy, cz, nextShift, Tree64Codec.FullActiveMask);

                if (subOutcome.Kind == SubtreeKind.Node)
                {
                    Unsafe.Add(ref readyRef, (nuint)(uint)readyChildCount++) = subOutcome.Node;
                }
                else if (subOutcome.Kind == SubtreeKind.Uniform)
                {
                    subMask &= ~bit;
                    leafMask |= bit;
                    Unsafe.Add(ref slotRef, (nuint)(uint)b) = subOutcome.UniformValue;
                }
                else
                {
                    subMask &= ~bit;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask,
            MemoryMarshal.CreateReadOnlySpan(ref readyRef, readyChildCount), slotValues, ref scratch);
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
        DenseVoxelLayout layout) =>
        CopyToFast(data, levels, kind, valuesOffset, destination, layout);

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
        float dx = direction.X, dy = direction.Y, dz = direction.Z;
        if (maxDistance <= 0f || !(dx * dx + dy * dy + dz * dz > 0f))
            goto Miss;

        int side = 1 << levels;
        int sideM1 = side - 1;
        float sideF = side;
        float ox = origin.X, oy = origin.Y, oz = origin.Z;

        // Positive-octant ray mirroring (GPU 64-tree shader technique): all moving directions become > 0!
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
            goto Miss;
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

        ReadNodeMasksUnchecked(ref dataRef, 0, out ulong curChildMask, out ulong curLeafMask);

        while (stepCount < stepBudget)
        {
            if (curShift == 0)
            {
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
                    if (tNext >= tExit) goto Miss;
                    t = FastMax(t, tNext);

                    // Reverse Z -> Y -> X overwrite preserves X > Y > Z tie priority with zero extra branches!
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
                ReadNodeMasksUnchecked(ref dataRef, curNodeIdx, out curChildMask, out curLeafMask);
            }
        }

    Miss:
        hit = default;
        return false;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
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
        float dx = direction.X, dy = direction.Y, dz = direction.Z;
        if (maxDistance <= 0f || !(dx * dx + dy * dy + dz * dz > 0f) || kind == Tree64StorageKind.Empty)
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
        if (dx > 0f) { float n = -ox * invX, f = (sideF - ox) * invX; if (n > tEnter) { tEnter = n; hitAxis = 1; } tExit = FastMin(tExit, f); }
        if (dy > 0f) { float n = -oy * invY, f = (sideF - oy) * invY; if (n > tEnter) { tEnter = n; hitAxis = 2; } tExit = FastMin(tExit, f); }
        if (dz > 0f) { float n = -oz * invZ, f = (sideF - oz) * invZ; if (n > tEnter) { tEnter = n; hitAxis = 3; } tExit = FastMin(tExit, f); }

        float t = FastMax(tEnter, 0f);
        if (!(tExit > t)) goto Miss;
        if (tEnter < 0f) hitAxis = 0;

        if (kind == Tree64StorageKind.Uniform)
        {
            T uVal = ReadValueUnchecked(ref dataRef, valuesOffset, 0);
            if (IsZero(in uVal)) goto Miss;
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
            if (tNext >= tExit) goto Miss;
            t = FastMax(t, tNext);
            if (tMaxZ <= tNext) { cz++; idx += dIdxZ; tMaxZ += invZ; hitAxis = 3; }
            if (tMaxY <= tNext) { cy++; idx += dIdxY; tMaxY += invY; hitAxis = 2; }
            if (tMaxX <= tNext) { cx++; idx += dIdxX; tMaxX += invX; hitAxis = 1; }
            if ((uint)(cx | cy | cz) >= uSide) goto Miss;
        }
    Miss:
        hit = default;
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
