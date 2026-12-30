using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd.Voxtree;

// 64-byte padded per-slot parallel result for zero false sharing (PAR-01).
[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct Tree64ToOctreeSlotMeta
{
    [FieldOffset(0)] public bool Completed;
    [FieldOffset(1)] public bool IsUniform;
    [FieldOffset(4)] public int Length;
    [FieldOffset(8)] public int RootOffset;
}

// Per-worker L2-private packed slab for parallel Tree64 -> Octree encoding (MEM-11/MEM-15/PAR-01).
// Non-generic so byte/ushort/uint/ulong/VoxelUInt128 share one L2-hot 128 KiB byte[] per core.
internal sealed class ToOctreeWorkerSlab
{
    public const int InitialCap = 131072; // 128 KiB (fits comfortably inside per-core 512 KiB L2)
    public readonly byte[] Buffer;
    public int UsedBytes;
    public int ItemCount;
    public readonly byte[] ItemSlotIdx = new byte[64];
    public readonly int[] ItemSrcOffset = new int[64];
    public readonly byte[]?[] Overflow = new byte[]?[64];
    public bool HasAnyOverflow;
    public bool InUse;

    public ToOctreeWorkerSlab()
    {
#if NET10_0_OR_GREATER
        Buffer = GC.AllocateUninitializedArray<byte>(InitialCap);
#else
        Buffer = new byte[InitialCap];
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void ReturnOverflows()
    {
        int n = ItemCount;
        for (int i = 0; i < n; i++)
        {
            if (Overflow[i] is { } b)
            {
                ArrayPool<byte>.Shared.Return(b);
                Overflow[i] = null;
            }
        }
        HasAnyOverflow = false;
    }
}

internal sealed class ToOctreeTwoPhaseContext
{
    public bool InUse;
    public int MaxLanes;
    public byte[]? OwnedResult;
    public readonly ToOctreeWorkerSlab?[] Lanes = new ToOctreeWorkerSlab?[64];

    [ThreadStatic]
    private static ToOctreeWorkerSlab? t_workerSlab;

    [ThreadStatic]
    private static ToOctreeTwoPhaseContext? t_ctx;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ToOctreeTwoPhaseContext Acquire(out bool ownsCtx)
    {
        var ctx = t_ctx ??= new ToOctreeTwoPhaseContext();
        if (!ctx.InUse)
        {
            ctx.InUse = true;
            ctx.MaxLanes = 64;
            ctx.OwnedResult = null;
            ownsCtx = true;
            return ctx;
        }
        ownsCtx = false;
        return new ToOctreeTwoPhaseContext { InUse = true, MaxLanes = 64 };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Release(ToOctreeTwoPhaseContext ctx, bool ownsCtx)
    {
        int n = ctx.MaxLanes;
        var lanes = ctx.Lanes;
        for (int l = 0; l < n; l++)
        {
            if (lanes[l] is { } slab)
            {
                if (slab.HasAnyOverflow)
                    slab.ReturnOverflows();
                slab.InUse = false;
                lanes[l] = null;
            }
        }
        ctx.OwnedResult = null;
        if (ownsCtx)
            ctx.InUse = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ToOctreeWorkerSlab AcquireLane(int lane)
    {
        var slab = Lanes[lane];
        return slab is not null ? slab : AcquireLaneSlow(lane);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ToOctreeWorkerSlab AcquireLaneSlow(int lane)
    {
        var slab = t_workerSlab;
        if (slab is not null && !slab.InUse)
        {
            slab.InUse = true;
            slab.UsedBytes = 0;
            slab.ItemCount = 0;
            slab.HasAnyOverflow = false;
        }
        else if (slab is null)
        {
            slab = new ToOctreeWorkerSlab { InUse = true };
            t_workerSlab = slab;
        }
        else
        {
            slab = new ToOctreeWorkerSlab { InUse = true };
        }
        Lanes[lane] = slab;
        return slab;
    }
}

internal enum ToOctreeMidStatus : byte
{
    FallbackDense = 0,
    CopyTree = 1,
    Uniform = 2,
    DestTooSmall = 3
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    private const byte OctreeMagic = 0x4F; // 'O'
    private const int OctreeV2HeaderSize = 3;
    private const int OctreeMinNodeSize = 9;
    private static readonly int OctreeMaxVarIntBytes = ValueSize switch
    {
        1 => 2,
        2 => 3,
        4 => 5,
        8 => 10,
        _ => 19
    };
    private static readonly int OctreeMaxNodeSize = 1 + 8 * Math.Max(OctreeMaxVarIntBytes, 5);

    private readonly struct OctSubtree
    {
        public readonly bool IsUniform;
        public readonly T Value;
        public readonly int NodeOffset;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private OctSubtree(bool isUniform, T value, int nodeOffset)
        {
            IsUniform = isUniform;
            Value = value;
            NodeOffset = nodeOffset;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static OctSubtree Uniform(T value) => new(true, value, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static OctSubtree Node(int offset) => new(false, default, offset);
    }

#if NET10_0_OR_GREATER
    [InlineArray(64)]
    private struct InlineBuf64<TElem> where TElem : unmanaged
    {
        private TElem _e0;
    }

    [InlineArray(8)]
    private struct InlineBuf8<TElem> where TElem : unmanaged
    {
        private TElem _e0;
    }
#endif

    private ref struct OctBytesWriter
    {
        private readonly Span<byte> _dst;
        private readonly int _limit;
        public int Position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public OctBytesWriter(Span<byte> dst, int startPos, int limit)
        {
            _dst = dst;
            _limit = limit;
            Position = startPos;
        }

        public int Remaining
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _limit - Position;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte GetBaseRef() => ref MemoryMarshal.GetReference(_dst);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteByte(byte b)
        {
            int pos = Position;
            if ((uint)pos >= (uint)_limit) return false;
            Unsafe.Add(ref MemoryMarshal.GetReference(_dst), (nuint)(uint)pos) = b;
            Position = pos + 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteSingleByteNode(byte uniformMask, ulong packed)
        {
            int pos = Position;
            if ((uint)(_limit - pos) < 9u) return false;
            ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_dst), (nuint)(uint)pos);
            dst = uniformMask;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), packed);
            Position = pos + 9;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteVarUInt(uint value)
        {
            int pos = Position;
            if (value < 0x80u)
            {
                if ((uint)pos >= (uint)_limit) return false;
                Unsafe.Add(ref MemoryMarshal.GetReference(_dst), (nuint)(uint)pos) = (byte)value;
                Position = pos + 1;
                return true;
            }
            if (value < 0x4000u)
            {
                if ((uint)(_limit - pos) < 2u) return false;
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_dst), (nuint)(uint)pos);
                if (BitConverter.IsLittleEndian)
                {
                    Unsafe.WriteUnaligned(ref dst, (ushort)((value & 0x7Fu) | 0x80u | ((value >> 7) << 8)));
                }
                else
                {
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
            while (value >= 0x80u)
            {
                if (!WriteByte((byte)(value | 0x80u))) return false;
                value >>= 7;
            }
            return WriteByte((byte)value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteValue(T value)
        {
            if (ValueSize == 1)
            {
                byte b = Unsafe.As<T, byte>(ref value);
                if (b < 0x80) return WriteByte(b);
                int pos = Position;
                if ((uint)(_limit - pos) < 2u) return false;
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_dst), (nuint)(uint)pos);
                dst = (byte)(b | 0x80);
                Unsafe.Add(ref dst, 1) = 1;
                Position = pos + 2;
                return true;
            }
            if (ValueSize == 2)
                return WriteVarUInt(Unsafe.As<T, ushort>(ref value));
            if (ValueSize == 4)
                return WriteVarUInt(Unsafe.As<T, uint>(ref value));
            if (ValueSize == 8)
            {
                ulong v = Unsafe.As<T, ulong>(ref value);
                if (v < 0x80UL) return WriteByte((byte)v);
                if (v < 0x4000UL) return WriteVarUInt((uint)v);
                return WriteVarUInt64Wide(v);
            }
            var w = Unsafe.As<T, VoxelUInt128>(ref value);
            if (w.High == 0 && w.Low < 0x80UL) return WriteByte((byte)w.Low);
            return WriteVarUInt128Wide(w);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WriteVarUInt64Wide(ulong v)
        {
            while (v >= 0x80UL)
            {
                if (!WriteByte((byte)(v | 0x80UL))) return false;
                v >>= 7;
            }
            return WriteByte((byte)v);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WriteVarUInt128Wide(VoxelUInt128 w)
        {
            while (w.High != 0 || w.Low >= 0x80UL)
            {
                if (!WriteByte((byte)(w.Low | 0x80UL))) return false;
                w.Low = (w.Low >> 7) | (w.High << 57);
                w.High >>= 7;
            }
            return WriteByte((byte)w.Low);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteOctreeV2Header(Span<byte> destination, int levels, StorageKind kind)
    {
        destination[0] = OctreeMagic;
        destination[1] = (byte)((2 << 6) | ((levels & 0x0F) << 2) | ((byte)kind & 0x03));
        destination[2] = VoxelType<T>.SizeCode;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ToUInt32Fast(T value)
    {
        if (ValueSize == 1) return Unsafe.As<T, byte>(ref value);
        if (ValueSize == 2) return Unsafe.As<T, ushort>(ref value);
        return Unsafe.As<T, uint>(ref value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetSingleByteOctreeToken(T value, out uint tok)
    {
        if (ValueSize <= 4)
        {
            uint v = ToUInt32Fast(value);
            tok = v;
            return v < 0x80u;
        }
        if (ValueSize == 8)
        {
            ulong v = Unsafe.As<T, ulong>(ref value);
            tok = (uint)v;
            return v < 0x80UL;
        }
        var w = Unsafe.As<T, VoxelUInt128>(ref value);
        tok = (uint)w.Low;
        return w.High == 0 && w.Low < 0x80UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EmitOctreeUniformLeaf8(
        T v0, T v1, T v2, T v3,
        T v4, T v5, T v6, T v7,
        ref OctBytesWriter writer,
        out OctSubtree result)
    {
        if (BitConverter.IsLittleEndian && ValueSize <= 4)
        {
            uint t0 = ToUInt32Fast(v0), t1 = ToUInt32Fast(v1), t2 = ToUInt32Fast(v2), t3 = ToUInt32Fast(v3);
            uint t4 = ToUInt32Fast(v4), t5 = ToUInt32Fast(v5), t6 = ToUInt32Fast(v6), t7 = ToUInt32Fast(v7);
            if (((t0 | t1 | t2 | t3 | t4 | t5 | t6 | t7) & ~0x7Fu) == 0u)
            {
                int nodeOffset = writer.Position;
                ulong packed = (ulong)t0 | ((ulong)t1 << 8) | ((ulong)t2 << 16) | ((ulong)t3 << 24) |
                               ((ulong)t4 << 32) | ((ulong)t5 << 40) | ((ulong)t6 << 48) | ((ulong)t7 << 56);
                if (!writer.WriteSingleByteNode(0xFF, packed))
                {
                    result = default;
                    return false;
                }
                result = OctSubtree.Node(nodeOffset);
                return true;
            }
        }
        return EmitOctreeUniformLeaf8Slow(v0, v1, v2, v3, v4, v5, v6, v7, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitOctreeUniformLeaf8Slow(
        T v0, T v1, T v2, T v3,
        T v4, T v5, T v6, T v7,
        ref OctBytesWriter writer,
        out OctSubtree result)
    {
        int nodeOffset = writer.Position;
        if (!writer.WriteByte(0xFF) ||
            !writer.WriteValue(v0) || !writer.WriteValue(v1) || !writer.WriteValue(v2) || !writer.WriteValue(v3) ||
            !writer.WriteValue(v4) || !writer.WriteValue(v5) || !writer.WriteValue(v6) || !writer.WriteValue(v7))
        {
            result = default;
            return false;
        }
        result = OctSubtree.Node(nodeOffset);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitOctreeUniformLeaf8UInt32Slow(
        ulong p01, ulong p23, ulong p45, ulong p67,
        ref OctBytesWriter writer,
        out int nodeOffset)
    {
        nodeOffset = writer.Position;
        if (!writer.WriteByte(0xFF) ||
            !writer.WriteVarUInt((uint)p01) || !writer.WriteVarUInt((uint)(p01 >> 32)) ||
            !writer.WriteVarUInt((uint)p23) || !writer.WriteVarUInt((uint)(p23 >> 32)) ||
            !writer.WriteVarUInt((uint)p45) || !writer.WriteVarUInt((uint)(p45 >> 32)) ||
            !writer.WriteVarUInt((uint)p67) || !writer.WriteVarUInt((uint)(p67 >> 32)))
        {
            nodeOffset = 0;
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitOctreeUniformLeaf8UInt16Slow(
        ulong a, ulong b,
        ref OctBytesWriter writer,
        out int nodeOffset)
    {
        nodeOffset = writer.Position;
        if (!writer.WriteByte(0xFF) ||
            !writer.WriteVarUInt((ushort)a) || !writer.WriteVarUInt((ushort)(a >> 16)) ||
            !writer.WriteVarUInt((ushort)(a >> 32)) || !writer.WriteVarUInt((ushort)(a >> 48)) ||
            !writer.WriteVarUInt((ushort)b) || !writer.WriteVarUInt((ushort)(b >> 16)) ||
            !writer.WriteVarUInt((ushort)(b >> 32)) || !writer.WriteVarUInt((ushort)(b >> 48)))
        {
            nodeOffset = 0;
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitOctreeUniformLeaf8ByteSlow(
        ulong packed,
        ref OctBytesWriter writer,
        out int nodeOffset)
    {
        nodeOffset = writer.Position;
        if (!writer.WriteByte(0xFF)) { nodeOffset = 0; return false; }
        for (int i = 0; i < 8; i++)
        {
            uint v = (byte)(packed >> (i << 3));
            if (!writer.WriteVarUInt(v)) { nodeOffset = 0; return false; }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEmitOctreeOctantFromFlat(
        ref T s,
        bool allPresent,
        ref OctBytesWriter writer,
        out bool isUniform,
        out T uniformVal,
        out int nodeOffset)
    {
        if (BitConverter.IsLittleEndian && ValueSize == 4)
        {
            ref uint u = ref Unsafe.As<T, uint>(ref s);
            ulong p01 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref u));
            ulong p23 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref u, 4)));
            ulong p45 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref u, 16)));
            ulong p67 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref u, 20)));
            if (allPresent)
            {
                uint f = (uint)p01;
                ulong rep = (ulong)f | ((ulong)f << 32);
                if (((p01 ^ rep) | (p23 ^ rep) | (p45 ^ rep) | (p67 ^ rep)) == 0UL)
                {
                    isUniform = true;
                    uniformVal = Unsafe.As<uint, T>(ref f);
                    nodeOffset = 0;
                    return true;
                }
            }
            isUniform = false;
            uniformVal = default;
            if (((p01 | p23 | p45 | p67) & 0xFFFFFF80_FFFFFF80UL) == 0UL)
            {
                uint lo32 = (uint)(p01 | (p01 >> 24)) | ((uint)(p23 | (p23 >> 24)) << 16);
                uint hi32 = (uint)(p45 | (p45 >> 24)) | ((uint)(p67 | (p67 >> 24)) << 16);
                ulong packed = (ulong)lo32 | ((ulong)hi32 << 32);
                nodeOffset = writer.Position;
                return writer.WriteSingleByteNode(0xFF, packed);
            }
            return EmitOctreeUniformLeaf8UInt32Slow(p01, p23, p45, p67, ref writer, out nodeOffset);
        }

        if (BitConverter.IsLittleEndian && ValueSize == 1)
        {
            ref byte rb = ref Unsafe.As<T, byte>(ref s);
            ulong packed =
                (ulong)Unsafe.ReadUnaligned<ushort>(ref rb) |
                ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref rb, 4)) << 16) |
                ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref rb, 16)) << 32) |
                ((ulong)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref rb, 20)) << 48);
            if (allPresent)
            {
                byte f = (byte)packed;
                if (packed == (ulong)f * 0x01010101_01010101UL)
                {
                    isUniform = true;
                    uniformVal = Unsafe.As<byte, T>(ref f);
                    nodeOffset = 0;
                    return true;
                }
            }
            isUniform = false;
            uniformVal = default;
            if ((packed & 0x80808080_80808080UL) == 0UL)
            {
                nodeOffset = writer.Position;
                return writer.WriteSingleByteNode(0xFF, packed);
            }
            return EmitOctreeUniformLeaf8ByteSlow(packed, ref writer, out nodeOffset);
        }

        if (BitConverter.IsLittleEndian && ValueSize == 2)
        {
            ref ushort rs = ref Unsafe.As<T, ushort>(ref s);
            uint p01 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref rs));
            uint p23 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref rs, 4)));
            uint p45 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref rs, 16)));
            uint p67 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref rs, 20)));
            ulong a = (ulong)p01 | ((ulong)p23 << 32);
            ulong b = (ulong)p45 | ((ulong)p67 << 32);
            if (allPresent)
            {
                ushort f = (ushort)p01;
                ulong rep = (ulong)f * 0x0001_0001_0001_0001UL;
                if (((a ^ rep) | (b ^ rep)) == 0UL)
                {
                    isUniform = true;
                    uniformVal = Unsafe.As<ushort, T>(ref f);
                    nodeOffset = 0;
                    return true;
                }
            }
            isUniform = false;
            uniformVal = default;
            if (((a | b) & 0xFF80_FF80_FF80_FF80UL) == 0UL)
            {
                uint lo32 = ((p01 | (p01 >> 8)) & 0xFFFFu) | ((p23 | (p23 >> 8)) << 16);
                uint hi32 = ((p45 | (p45 >> 8)) & 0xFFFFu) | ((p67 | (p67 >> 8)) << 16);
                ulong packed = (ulong)lo32 | ((ulong)hi32 << 32);
                nodeOffset = writer.Position;
                return writer.WriteSingleByteNode(0xFF, packed);
            }
            return EmitOctreeUniformLeaf8UInt16Slow(a, b, ref writer, out nodeOffset);
        }

        T v0 = s;
        T v1 = Unsafe.Add(ref s, 1);
        T v2 = Unsafe.Add(ref s, 4);
        T v3 = Unsafe.Add(ref s, 5);
        T v4 = Unsafe.Add(ref s, 16);
        T v5 = Unsafe.Add(ref s, 17);
        T v6 = Unsafe.Add(ref s, 20);
        T v7 = Unsafe.Add(ref s, 21);

        if (allPresent &&
            AreEqual(in v1, in v0) && AreEqual(in v2, in v0) && AreEqual(in v3, in v0) &&
            AreEqual(in v4, in v0) && AreEqual(in v5, in v0) && AreEqual(in v6, in v0) && AreEqual(in v7, in v0))
        {
            isUniform = true;
            uniformVal = v0;
            nodeOffset = 0;
            return true;
        }
        isUniform = false;
        uniformVal = default;
        if (!EmitOctreeUniformLeaf8(v0, v1, v2, v3, v4, v5, v6, v7, ref writer, out var octSub))
        {
            nodeOffset = 0;
            return false;
        }
        nodeOffset = octSub.NodeOffset;
        return true;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EmitOctreeParentNode(
        byte uniformMask,
        scoped ReadOnlySpan<T> vals,
        scoped ReadOnlySpan<int> childOffsets,
        ref OctBytesWriter writer,
        out OctSubtree result)
    {
        if (uniformMask == 0xFF)
        {
            ref T vRef = ref MemoryMarshal.GetReference(vals);
            if (BitConverter.IsLittleEndian && ValueSize == 4)
            {
                ref byte rb = ref Unsafe.As<T, byte>(ref vRef);
                ulong p01 = Unsafe.ReadUnaligned<ulong>(ref rb);
                ulong p23 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rb, 8));
                ulong p45 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rb, 16));
                ulong p67 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rb, 24));
                uint f = (uint)p01;
                ulong rep = (ulong)f | ((ulong)f << 32);
                if (((p01 ^ rep) | (p23 ^ rep) | (p45 ^ rep) | (p67 ^ rep)) == 0UL)
                {
                    result = OctSubtree.Uniform(Unsafe.As<uint, T>(ref f));
                    return true;
                }
                if (((p01 | p23 | p45 | p67) & 0xFFFFFF80_FFFFFF80UL) == 0UL)
                {
                    uint lo32 = (uint)(p01 | (p01 >> 24)) | ((uint)(p23 | (p23 >> 24)) << 16);
                    uint hi32 = (uint)(p45 | (p45 >> 24)) | ((uint)(p67 | (p67 >> 24)) << 16);
                    ulong packed = (ulong)lo32 | ((ulong)hi32 << 32);
                    int nOff = writer.Position;
                    if (!writer.WriteSingleByteNode(0xFF, packed)) { result = default; return false; }
                    result = OctSubtree.Node(nOff);
                    return true;
                }
                if (!EmitOctreeUniformLeaf8UInt32Slow(p01, p23, p45, p67, ref writer, out int sOff)) { result = default; return false; }
                result = OctSubtree.Node(sOff);
                return true;
            }

            T first = vRef;
            if (AreEqual(in Unsafe.Add(ref vRef, 1), in first) && AreEqual(in Unsafe.Add(ref vRef, 2), in first) &&
                AreEqual(in Unsafe.Add(ref vRef, 3), in first) && AreEqual(in Unsafe.Add(ref vRef, 4), in first) &&
                AreEqual(in Unsafe.Add(ref vRef, 5), in first) && AreEqual(in Unsafe.Add(ref vRef, 6), in first) &&
                AreEqual(in Unsafe.Add(ref vRef, 7), in first))
            {
                result = OctSubtree.Uniform(first);
                return true;
            }
            return EmitOctreeUniformLeaf8(
                vRef, Unsafe.Add(ref vRef, 1), Unsafe.Add(ref vRef, 2), Unsafe.Add(ref vRef, 3),
                Unsafe.Add(ref vRef, 4), Unsafe.Add(ref vRef, 5), Unsafe.Add(ref vRef, 6), Unsafe.Add(ref vRef, 7),
                ref writer, out result);
        }

        int nodeOffset = writer.Position;
        if (BitConverter.IsLittleEndian)
        {
            ref T vRef = ref MemoryMarshal.GetReference(vals);
            ref int oRef = ref MemoryMarshal.GetReference(childOffsets);
            ulong packed = 0UL;
            uint orAll = 0u;
            bool okSingle = true;
            for (nuint c = 0; c < 8; c++)
            {
                uint tok;
                if ((uniformMask & (1 << (int)c)) != 0)
                {
                    if (ValueSize <= 4) tok = ToUInt32Fast(Unsafe.Add(ref vRef, c));
                    else if (!TryGetSingleByteOctreeToken(Unsafe.Add(ref vRef, c), out tok)) { okSingle = false; break; }
                }
                else
                {
                    tok = (uint)(nodeOffset - Unsafe.Add(ref oRef, c));
                }
                orAll |= tok;
                packed |= (ulong)(byte)tok << ((int)c << 3);
            }
            if (okSingle && (orAll & ~0x7Fu) == 0u)
            {
                if (!writer.WriteSingleByteNode(uniformMask, packed))
                {
                    result = default;
                    return false;
                }
                result = OctSubtree.Node(nodeOffset);
                return true;
            }
        }

        return EmitOctreeParentNodeSlow(uniformMask, vals, childOffsets, nodeOffset, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitOctreeParentNodeSlow(
        byte uniformMask,
        scoped ReadOnlySpan<T> vals,
        scoped ReadOnlySpan<int> childOffsets,
        int nodeOffset,
        ref OctBytesWriter writer,
        out OctSubtree result)
    {
        ref T vRef = ref MemoryMarshal.GetReference(vals);
        ref int oRef = ref MemoryMarshal.GetReference(childOffsets);

        // Fast unchecked path when remaining buffer holds worst-case parent node (99.999% of calls):
        // 0 bounds checks, 0 per-child limit checks, unified 1/2/wide varint writer, single ushort 2B store (MEM-12/JIT-01/JIT-02).
        if (BitConverter.IsLittleEndian && ValueSize <= 4 && (uint)writer.Remaining >= (uint)OctreeMaxNodeSize)
        {
            ref byte dst = ref writer.GetBaseRef();
            nuint p = (nuint)(uint)nodeOffset;
            Unsafe.Add(ref dst, p++) = uniformMask;
            for (nuint c = 0; c < 8; c++)
            {
                uint tok = (uniformMask & (1 << (int)c)) != 0
                    ? ToUInt32Fast(Unsafe.Add(ref vRef, c))
                    : (uint)(nodeOffset - Unsafe.Add(ref oRef, c));
                if (tok < 0x80u)
                {
                    Unsafe.Add(ref dst, p++) = (byte)tok;
                }
                else if (tok < 0x4000u)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, p), (ushort)((tok & 0x7Fu) | 0x80u | ((tok >> 7) << 8)));
                    p += 2;
                }
                else
                {
                    do
                    {
                        Unsafe.Add(ref dst, p++) = (byte)(tok | 0x80u);
                        tok >>= 7;
                    } while (tok >= 0x80u);
                    Unsafe.Add(ref dst, p++) = (byte)tok;
                }
            }
            writer.Position = (int)p;
            result = OctSubtree.Node(nodeOffset);
            return true;
        }

        if (!writer.WriteByte(uniformMask)) { result = default; return false; }
        for (nuint c = 0; c < 8; c++)
        {
            if ((uniformMask & (1 << (int)c)) != 0)
            {
                if (!writer.WriteValue(Unsafe.Add(ref vRef, c))) { result = default; return false; }
            }
            else
            {
                if (!writer.WriteVarUInt((uint)(nodeOffset - Unsafe.Add(ref oRef, c)))) { result = default; return false; }
            }
        }
        result = OctSubtree.Node(nodeOffset);
        return true;
    }

    // Encodes a dense 64-element Tree64 4x4x4 leaf directly from a contiguous 64-element source
    // (either directly from valBase[firstVal..] when leafMask==~0, or from an L1D-hot zeroed scratch buffer).
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EncodeFlat64ToOctree(
        scoped ref T flatRef,
        ulong leafMask,
        ref OctBytesWriter writer,
        out OctSubtree result)
    {
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf8<T> pValsBuf);
        Unsafe.SkipInit(out InlineBuf8<int> pOffsBuf);
        Span<T> pVals = pValsBuf;
        Span<int> pOffs = pOffsBuf;
#else
        Span<T> pVals = stackalloc T[8];
        Span<int> pOffs = stackalloc int[8];
#endif
        ref T pvRef = ref MemoryMarshal.GetReference(pVals);
        ref int poRef = ref MemoryMarshal.GetReference(pOffs);
        byte pUniformMask = 0;

        ref byte baseSlotsRef = ref MemoryMarshal.GetReference(Tree64OctreeTables.OctantBaseSlot);
#if NET10_0_OR_GREATER
        ref ulong octMasksRef = ref MemoryMarshal.GetArrayDataReference(Tree64OctreeTables.OctantMask64);
#else
        ref ulong octMasksRef = ref MemoryMarshal.GetReference(Tree64OctreeTables.OctantMask64.AsSpan());
#endif

        for (nuint o = 0; o < 8; o++)
        {
            ulong om = Unsafe.Add(ref octMasksRef, o);
            ulong ol = leafMask & om;
            if (ol == 0UL)
            {
                pUniformMask |= (byte)(1 << (int)o);
                Unsafe.Add(ref pvRef, o) = default;
                continue;
            }

            nuint b = Unsafe.Add(ref baseSlotsRef, o);
            if (!TryEmitOctreeOctantFromFlat(ref Unsafe.Add(ref flatRef, b), ol == om, ref writer,
                out bool isUniform, out T uVal, out int nOff))
            {
                result = default;
                return false;
            }
            if (isUniform)
            {
                pUniformMask |= (byte)(1 << (int)o);
                Unsafe.Add(ref pvRef, o) = uVal;
            }
            else
            {
                Unsafe.Add(ref poRef, o) = nOff;
            }
        }

        return EmitOctreeParentNode(pUniformMask, pVals, pOffs, ref writer, out result);
    }

    internal interface ITree64OctreeReader
    {
        void ReadInternal(ref byte dataRef, uint nodeIndex, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal);
        void ReadLeaf(ref byte dataRef, ref byte leafBase, uint nodeIndex, out ulong leafMask, out uint firstVal);
        void ExpandToLinear(ReadOnlySpan<byte> data, int levels, uint leafNodesOffset, uint valuesOffset, Span<T> destination);
    }

    internal readonly struct V1OctreeReader : ITree64OctreeReader
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadInternal(ref byte dataRef, uint nodeIndex, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
            childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadLeaf(ref byte dataRef, ref byte leafBase, uint nodeIndex, out ulong leafMask, out uint firstVal)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
        }

        public void ExpandToLinear(ReadOnlySpan<byte> data, int levels, uint leafNodesOffset, uint valuesOffset, Span<T> destination) =>
            CopyToFast(data, levels, Tree64StorageKind.Tree, valuesOffset, destination, DenseVoxelLayout.Linear);
    }

    internal readonly struct V2OctreeReader : ITree64OctreeReader
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadInternal(ref byte dataRef, uint nodeIndex, out ulong childMask, out ulong leafMask, out uint firstChild, out uint firstVal)
        {
            ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSizeV2 + ((nuint)nodeIndex << 5));
            childMask = Unsafe.ReadUnaligned<ulong>(ref nr);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
            firstChild = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 16));
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadLeaf(ref byte dataRef, ref byte leafBase, uint nodeIndex, out ulong leafMask, out uint firstVal)
        {
            ref byte lr = ref Unsafe.Add(ref leafBase, (nuint)nodeIndex << 4);
            leafMask = Unsafe.ReadUnaligned<ulong>(ref lr);
            firstVal = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref lr, 8));
        }

        public void ExpandToLinear(ReadOnlySpan<byte> data, int levels, uint leafNodesOffset, uint valuesOffset, Span<T> destination) =>
            CopyToFastV2(data, levels, Tree64StorageKind.Tree, leafNodesOffset, valuesOffset, destination, DenseVoxelLayout.Linear);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool EncodeTree64Leaf4ToOctree<TReader>(
        ref byte dataRef,
        ref byte leafBase,
        ref T valBase,
        uint nodeIndex,
        ref OctBytesWriter writer,
        out OctSubtree result) where TReader : struct, ITree64OctreeReader
    {
        default(TReader).ReadLeaf(ref dataRef, ref leafBase, nodeIndex, out ulong leafMask, out uint fv);
        if (leafMask == 0UL)
        {
            result = OctSubtree.Uniform(default);
            return true;
        }

        nuint vc = fv;
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf64<T> flatBuf);
        scoped ref T srcRef = ref Unsafe.Add(ref valBase, vc);
        if (leafMask != ulong.MaxValue)
        {
            Span<T> flat = flatBuf;
            flat.Clear();
            srcRef = ref MemoryMarshal.GetReference(flat);
            ulong rem = leafMask;
            do
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                Unsafe.Add(ref srcRef, (nuint)(uint)b) = Unsafe.Add(ref valBase, vc++);
                rem &= rem - 1UL;
            } while (rem != 0UL);
        }
        return EncodeFlat64ToOctree(ref srcRef, leafMask, ref writer, out result);
#else
        if (leafMask == ulong.MaxValue)
            return EncodeFlat64ToOctree(ref Unsafe.Add(ref valBase, vc), ulong.MaxValue, ref writer, out result);

        Span<T> flat = stackalloc T[64];
        flat.Clear();
        ref T flatRef = ref MemoryMarshal.GetReference(flat);
        ulong rem = leafMask;
        do
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            Unsafe.Add(ref flatRef, (nuint)(uint)b) = Unsafe.Add(ref valBase, vc++);
            rem &= rem - 1UL;
        } while (rem != 0UL);

        return EncodeFlat64ToOctree(ref flatRef, leafMask, ref writer, out result);
#endif
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool EncodeTree64NodeToOctree<TReader>(
        ref byte dataRef,
        ref byte leafBase,
        ref T valBase,
        uint nodeIndex,
        int octLevel,
        ref OctBytesWriter writer,
        out OctSubtree result) where TReader : struct, ITree64OctreeReader
    {
        if (octLevel == 2)
            return EncodeTree64Leaf4ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, nodeIndex, ref writer, out result);

        default(TReader).ReadInternal(ref dataRef, nodeIndex, out ulong childMask, out ulong leafMask, out uint firstChild, out uint fv);
        if ((childMask | leafMask) == 0UL)
        {
            result = OctSubtree.Uniform(default);
            return true;
        }

        nuint firstVal = fv;

        // Unpack child indices and leaf values once in sequential slot order (eliminates repeated PopCountPrefix).
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf64<uint> childSlotBuf);
        Unsafe.SkipInit(out InlineBuf64<T> leafSlotBuf);
        Span<uint> childSlotIdx = childSlotBuf;
        Span<T> leafSlotVal = leafSlotBuf;
#else
        Span<uint> childSlotIdx = stackalloc uint[64];
        Span<T> leafSlotVal = stackalloc T[64];
#endif
        ref uint cIdxRef = ref MemoryMarshal.GetReference(childSlotIdx);
        ref T lValRef = ref MemoryMarshal.GetReference(leafSlotVal);

        if (childMask != 0UL)
        {
            uint cc = firstChild;
            ulong rc = childMask;
            do
            {
                int b = Tree64BitOps.TrailingZeroCount(rc);
                Unsafe.Add(ref cIdxRef, (nuint)(uint)b) = cc++;
                rc &= rc - 1UL;
            } while (rc != 0UL);
        }
        if (leafMask != 0UL)
        {
            if (leafMask != ulong.MaxValue) leafSlotVal.Clear();
            nuint vc = firstVal;
            ulong rl = leafMask;
            do
            {
                int b = Tree64BitOps.TrailingZeroCount(rl);
                Unsafe.Add(ref lValRef, (nuint)(uint)b) = Unsafe.Add(ref valBase, vc++);
                rl &= rl - 1UL;
            } while (rl != 0UL);
        }

        if (childMask == 0UL)
            return EncodeFlat64ToOctree(ref lValRef, leafMask, ref writer, out result);

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out InlineBuf8<T> pValsBuf);
        Unsafe.SkipInit(out InlineBuf8<int> pOffsBuf);
        Unsafe.SkipInit(out InlineBuf8<T> gValsBuf);
        Unsafe.SkipInit(out InlineBuf8<int> gOffsBuf);
        Span<T> pVals = pValsBuf;
        Span<int> pOffs = pOffsBuf;
        Span<T> gVals = gValsBuf;
        Span<int> gOffs = gOffsBuf;
#else
        Span<T> pVals = stackalloc T[8];
        Span<int> pOffs = stackalloc int[8];
        Span<T> gVals = stackalloc T[8];
        Span<int> gOffs = stackalloc int[8];
#endif
        ref T pvRef = ref MemoryMarshal.GetReference(pVals);
        ref int poRef = ref MemoryMarshal.GetReference(pOffs);
        ref T gvRef = ref MemoryMarshal.GetReference(gVals);
        ref int goRef = ref MemoryMarshal.GetReference(gOffs);
        byte pUniformMask = 0;

        ref byte baseSlotsRef = ref MemoryMarshal.GetReference(Tree64OctreeTables.OctantBaseSlot);
        ref byte gOffsetsRef = ref MemoryMarshal.GetReference(Tree64OctreeTables.GrandchildSlotOffset);
#if NET10_0_OR_GREATER
        ref ulong octMasksRef = ref MemoryMarshal.GetArrayDataReference(Tree64OctreeTables.OctantMask64);
#else
        var octMasks = Tree64OctreeTables.OctantMask64;
#endif
        int nextOctLevel = octLevel - 2;

        for (nuint o = 0; o < 8; o++)
        {
#if NET10_0_OR_GREATER
            ulong om = Unsafe.Add(ref octMasksRef, o);
#else
            ulong om = octMasks[(int)o];
#endif
            ulong oc = childMask & om;
            ulong ol = leafMask & om;

            if ((oc | ol) == 0UL)
            {
                pUniformMask |= (byte)(1 << (int)o);
                Unsafe.Add(ref pvRef, o) = default;
                continue;
            }

            nuint bBase = Unsafe.Add(ref baseSlotsRef, o);
            if (oc == 0UL)
            {
                if (!TryEmitOctreeOctantFromFlat(ref Unsafe.Add(ref lValRef, bBase), ol == om, ref writer,
                    out bool isUniform, out T uVal, out int nOff))
                {
                    result = default;
                    return false;
                }
                if (isUniform)
                {
                    pUniformMask |= (byte)(1 << (int)o);
                    Unsafe.Add(ref pvRef, o) = uVal;
                }
                else
                {
                    Unsafe.Add(ref poRef, o) = nOff;
                }
                continue;
            }

            byte gUniformMask = 0;
            for (nuint g = 0; g < 8; g++)
            {
                nuint b = bBase + Unsafe.Add(ref gOffsetsRef, g);
                ulong bit = 1UL << (int)b;
                if ((oc & bit) != 0UL)
                {
                    uint childIdx = Unsafe.Add(ref cIdxRef, b);
                    bool ok = nextOctLevel == 2
                        ? EncodeTree64Leaf4ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, ref writer, out var sub)
                        : EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, nextOctLevel, ref writer, out sub);
                    if (!ok) { result = default; return false; }
                    if (sub.IsUniform) { gUniformMask |= (byte)(1 << (int)g); Unsafe.Add(ref gvRef, g) = sub.Value; }
                    else { Unsafe.Add(ref goRef, g) = sub.NodeOffset; }
                }
                else
                {
                    gUniformMask |= (byte)(1 << (int)g);
                    Unsafe.Add(ref gvRef, g) = (ol & bit) != 0UL ? Unsafe.Add(ref lValRef, b) : default;
                }
            }

            if (!EmitOctreeParentNode(gUniformMask, gVals, gOffs, ref writer, out var octSub))
            {
                result = default;
                return false;
            }
            if (octSub.IsUniform) { pUniformMask |= (byte)(1 << (int)o); Unsafe.Add(ref pvRef, o) = octSub.Value; }
            else { Unsafe.Add(ref poRef, o) = octSub.NodeOffset; }
        }

        return EmitOctreeParentNode(pUniformMask, pVals, pOffs, ref writer, out result);
    }

    // -------------------------------------------------------------------------
    // Parallel Single-Barrier Two-Phase Depth-2 Sub-Octant Fusion (levels >= 6 even)
    // Dynamic work stealing over all active depth-2 subtrees into per-worker L2-private
    // packed 128 KiB slabs + parallel Phase 2 L2-hot copy directly into encoded (ALG-07/MEM-11/PAR-05b).
    // -------------------------------------------------------------------------

    private unsafe struct ToOctreeTwoPhaseState
    {
        public byte* DataPtr;
        public byte* LeafPtr;
        public T* ValPtr;
        public byte* DestPtr;
        public int DestLength;
        public int Levels;
        public int ChildOctLevel;
        public int DenseLength;
        public int ExactSubCap;
        public int* WorkSlotIdx;   // Maps work item w -> depth-2 index idx in 0..63
        public uint* WorkChildIdx; // Tree64 child node index for work item w
        public int* DstSlotOffsets;
        public Tree64ToOctreeSlotMeta* Meta;
        public byte* UniformBuf;
        public int TotalLength;
        public byte AllocateOwned;
        public ToOctreeMidStatus MidStatus;
    }

#if !NET10_0_OR_GREATER
    private static readonly Func<object?, nint, int, bool> s_toOctreeMidPhase = ToOctreeMidPhase;
    private static readonly Action<object?, nint, int> s_toOctreePhase2 = ToOctreePhase2CopyWorker;

    private static class ToOctreePhase1Delegate<TReader> where TReader : struct, ITree64OctreeReader
    {
        public static readonly Action<object?, nint, int, int> Invoke = ToOctreePhase1Worker<TReader>;
    }
#endif

    private static unsafe void ToOctreePhase1Worker<TReader>(object? ctxObj, nint stateAddr, int lane, int w)
        where TReader : struct, ITree64OctreeReader
    {
        ref readonly var s = ref *(ToOctreeTwoPhaseState*)stateAddr;
        var slab = ((ToOctreeTwoPhaseContext)ctxObj!).AcquireLane(lane);

        ref byte dataRef = ref Unsafe.AsRef<byte>(s.DataPtr);
        ref byte leafBase = ref Unsafe.AsRef<byte>(s.LeafPtr);
        ref T valBase = ref Unsafe.AsRef<T>(s.ValPtr);

        int idx = s.WorkSlotIdx[w];
        uint childIdx = s.WorkChildIdx[w];
        int startOff = slab.UsedBytes;
        int avail = slab.Buffer.Length - startOff;
        int cap = avail < s.ExactSubCap ? avail : s.ExactSubCap;

        bool ok = false;
        OctSubtree sub = default;
        int writtenLen = 0;

        if (cap >= OctreeMaxNodeSize)
        {
            var writer = new OctBytesWriter(slab.Buffer.AsSpan(startOff, cap), startPos: 0, limit: cap);
            ok = s.ChildOctLevel == 2
                ? EncodeTree64Leaf4ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, ref writer, out sub)
                : EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, s.ChildOctLevel, ref writer, out sub);
            writtenLen = writer.Position;
        }

        if (!ok && cap < s.ExactSubCap)
        {
            ToOctreePhase1Overflow<TReader>(in s, slab, idx, childIdx, ref dataRef, ref leafBase, ref valBase);
            return;
        }

        if (ok && sub.IsUniform)
        {
            Unsafe.WriteUnaligned(s.UniformBuf + idx * 64, sub.Value);
            s.Meta[idx] = new Tree64ToOctreeSlotMeta { Completed = true, IsUniform = true, Length = 0, RootOffset = 0 };
            return;
        }

        if (ok)
        {
            slab.UsedBytes = startOff + writtenLen;
            int li = slab.ItemCount++;
            slab.ItemSlotIdx[li] = (byte)idx;
            slab.ItemSrcOffset[li] = startOff;
            s.Meta[idx] = new Tree64ToOctreeSlotMeta
            {
                Completed = true,
                IsUniform = false,
                Length = writtenLen,
                RootOffset = sub.NodeOffset
            };
            return;
        }

        s.Meta[idx] = new Tree64ToOctreeSlotMeta { Completed = false, IsUniform = false, Length = 0, RootOffset = 0 };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void ToOctreePhase1Overflow<TReader>(
        in ToOctreeTwoPhaseState s,
        ToOctreeWorkerSlab slab,
        int idx,
        uint childIdx,
        ref byte dataRef,
        ref byte leafBase,
        ref T valBase) where TReader : struct, ITree64OctreeReader
    {
        var extra = ArrayPool<byte>.Shared.Rent(s.ExactSubCap);
        var extraWriter = new OctBytesWriter(extra.AsSpan(0, s.ExactSubCap), startPos: 0, limit: s.ExactSubCap);
        bool ok = s.ChildOctLevel == 2
            ? EncodeTree64Leaf4ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, ref extraWriter, out var sub)
            : EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, childIdx, s.ChildOctLevel, ref extraWriter, out sub);

        if (!ok || sub.IsUniform)
        {
            ArrayPool<byte>.Shared.Return(extra);
            if (ok && sub.IsUniform)
                Unsafe.WriteUnaligned(s.UniformBuf + idx * 64, sub.Value);
            s.Meta[idx] = new Tree64ToOctreeSlotMeta
            {
                Completed = ok,
                IsUniform = ok && sub.IsUniform,
                Length = 0,
                RootOffset = 0
            };
            return;
        }

        int li = slab.ItemCount++;
        slab.ItemSlotIdx[li] = (byte)idx;
        slab.ItemSrcOffset[li] = -1;
        slab.Overflow[li] = extra;
        slab.HasAnyOverflow = true;
        s.Meta[idx] = new Tree64ToOctreeSlotMeta
        {
            Completed = true,
            IsUniform = false,
            Length = extraWriter.Position,
            RootOffset = sub.NodeOffset
        };
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ToOctreeMidPhase(object? ctxObj, nint stateAddr, int maxLanes)
    {
        var ctx = (ToOctreeTwoPhaseContext)ctxObj!;
        ctx.MaxLanes = maxLanes;
        ref var s = ref *(ToOctreeTwoPhaseState*)stateAddr;

        long payloadEnd = OctreeV2HeaderSize;
        Span<T> d1Vals = stackalloc T[8];
        Span<int> d1Offs = stackalloc int[8];
        byte d1UniformMask = 0;
        Span<byte> depth1Headers = stackalloc byte[8 * OctreeMaxNodeSize];
        Span<int> depth1HeaderLens = stackalloc int[8];
        Span<T> d2Vals = stackalloc T[8];
        Span<int> d2Offs = stackalloc int[8];

        for (int c0 = 0; c0 < 8; c0++)
        {
            int baseIdx = c0 << 3;
            byte d2Mask = 0;
            long c0Start = payloadEnd;

            for (int c1 = 0; c1 < 8; c1++)
            {
                int idx = baseIdx + c1;
                ref readonly var m = ref s.Meta[idx];
                if (!m.Completed)
                {
                    s.MidStatus = ToOctreeMidStatus.FallbackDense;
                    return false;
                }

                if (m.IsUniform)
                {
                    d2Mask |= (byte)(1 << c1);
                    d2Vals[c1] = Unsafe.ReadUnaligned<T>(s.UniformBuf + idx * 64);
                }
                else
                {
                    s.DstSlotOffsets[idx] = (int)payloadEnd;
                    d2Offs[c1] = (int)payloadEnd + m.RootOffset;
                    payloadEnd += m.Length;
                }
            }

            if (d2Mask == 0xFF)
            {
                T first = d2Vals[0];
                if (AreEqual(in d2Vals[1], in first) && AreEqual(in d2Vals[2], in first) &&
                    AreEqual(in d2Vals[3], in first) && AreEqual(in d2Vals[4], in first) &&
                    AreEqual(in d2Vals[5], in first) && AreEqual(in d2Vals[6], in first) &&
                    AreEqual(in d2Vals[7], in first))
                {
                    payloadEnd = c0Start;
                    depth1HeaderLens[c0] = 0;
                    d1UniformMask |= (byte)(1 << c0);
                    d1Vals[c0] = first;
                    continue;
                }
            }

            if (payloadEnd + OctreeMinNodeSize + 1 >= s.DenseLength)
            {
                s.MidStatus = ToOctreeMidStatus.FallbackDense;
                return false;
            }

            int c0NodeOffset = (int)payloadEnd;
            var hdrSlice = depth1Headers.Slice(c0 * OctreeMaxNodeSize, OctreeMaxNodeSize);
            var hdrWriter = new OctBytesWriter(hdrSlice, startPos: 0, limit: OctreeMaxNodeSize);
            hdrWriter.WriteByte(d2Mask);
            for (int c1 = 0; c1 < 8; c1++)
            {
                if ((d2Mask & (1 << c1)) != 0)
                    hdrWriter.WriteValue(d2Vals[c1]);
                else
                    hdrWriter.WriteVarUInt((uint)(c0NodeOffset - d2Offs[c1]));
            }
            int hdrLen = hdrWriter.Position;
            depth1HeaderLens[c0] = hdrLen;
            d1Offs[c0] = c0NodeOffset;
            payloadEnd += hdrLen;
        }

        if (d1UniformMask == 0xFF)
        {
            T first = d1Vals[0];
            if (allSameUniform(d1Vals, first))
            {
                Unsafe.WriteUnaligned(s.UniformBuf, first);
                s.MidStatus = ToOctreeMidStatus.Uniform;
                return false;
            }
        }

        Span<byte> rootScratch = stackalloc byte[OctreeMaxNodeSize];
        var rootWriter = new OctBytesWriter(rootScratch, startPos: 0, limit: OctreeMaxNodeSize);
        int rootNodeOffset = (int)payloadEnd;
        rootWriter.WriteByte(d1UniformMask);
        for (int c0 = 0; c0 < 8; c0++)
        {
            if ((d1UniformMask & (1 << c0)) != 0)
                rootWriter.WriteValue(d1Vals[c0]);
            else
                rootWriter.WriteVarUInt((uint)(rootNodeOffset - d1Offs[c0]));
        }
        int rootLen = rootWriter.Position;
        int totalLength = rootNodeOffset + rootLen + 1;
        if (rootLen < OctreeMinNodeSize || rootLen > OctreeMaxNodeSize || rootLen > byte.MaxValue ||
            totalLength >= s.DenseLength)
        {
            s.MidStatus = ToOctreeMidStatus.FallbackDense;
            return false;
        }

        Span<byte> encoded;
        if (s.AllocateOwned != 0)
        {
#if NET10_0_OR_GREATER
            var owned = GC.AllocateUninitializedArray<byte>(totalLength);
#else
            var owned = new byte[totalLength];
#endif
            ctx.OwnedResult = owned;
            encoded = owned;
        }
        else
        {
            if (s.DestLength < totalLength)
            {
                s.MidStatus = ToOctreeMidStatus.DestTooSmall;
                return false;
            }
            encoded = new Span<byte>(s.DestPtr, totalLength);
        }

        WriteOctreeV2Header(encoded, s.Levels, StorageKind.Tree);
        for (int c0 = 0; c0 < 8; c0++)
        {
            int hdrLen = depth1HeaderLens[c0];
            if (hdrLen > 0)
                depth1Headers.Slice(c0 * OctreeMaxNodeSize, hdrLen).CopyTo(encoded.Slice(d1Offs[c0], hdrLen));
        }
        rootScratch.Slice(0, rootLen).CopyTo(encoded.Slice(rootNodeOffset, rootLen));
        encoded[totalLength - 1] = (byte)rootLen;

        s.TotalLength = totalLength;
        s.MidStatus = ToOctreeMidStatus.CopyTree;
        return true;
    }

    private static unsafe void ToOctreePhase2CopyWorker(object? ctxObj, nint stateAddr, int lane)
    {
        var ctx = (ToOctreeTwoPhaseContext)ctxObj!;
        var slab = ctx.Lanes[lane];
        if (slab is null)
            return;
        int count = slab.ItemCount;
        if (count == 0)
            return;

        ref readonly var s = ref *(ToOctreeTwoPhaseState*)stateAddr;
#if NET10_0_OR_GREATER
        ref byte dstBase = ref (ctx.OwnedResult is { } owned
            ? ref MemoryMarshal.GetArrayDataReference(owned)
            : ref Unsafe.AsRef<byte>(s.DestPtr));
        ref byte slabBufRef = ref MemoryMarshal.GetArrayDataReference(slab.Buffer);
#else
        ref byte dstBase = ref (ctx.OwnedResult is { } owned
            ? ref MemoryMarshal.GetReference(owned.AsSpan())
            : ref Unsafe.AsRef<byte>(s.DestPtr));
        ref byte slabBufRef = ref MemoryMarshal.GetReference(slab.Buffer.AsSpan());
#endif
        var slotIdxArr = slab.ItemSlotIdx;
        var srcOffArr = slab.ItemSrcOffset;
        var overflowArr = slab.Overflow;

        for (int i = 0; i < count; i++)
        {
            int idx = slotIdxArr[i];
            uint len = (uint)s.Meta[idx].Length;
            int dstOff = s.DstSlotOffsets[idx];
            int srcOff = srcOffArr[i];
#if NET10_0_OR_GREATER
            ref byte src = ref (srcOff >= 0
                ? ref Unsafe.Add(ref slabBufRef, (nuint)(uint)srcOff)
                : ref MemoryMarshal.GetArrayDataReference(overflowArr[i]!));
#else
            ref byte src = ref (srcOff >= 0
                ? ref Unsafe.Add(ref slabBufRef, (nuint)(uint)srcOff)
                : ref MemoryMarshal.GetReference(overflowArr[i]!.AsSpan()));
#endif
            Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref dstBase, (nuint)(uint)dstOff), ref src, len);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWriteOctreeV2Uniform(T value, int levels, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.Length < OctreeV2HeaderSize + 1)
            return false;
        Span<byte> tmp = stackalloc byte[OctreeV2HeaderSize + 20];
        WriteOctreeV2Header(tmp, levels, StorageKind.Uniform);
        var w = new OctBytesWriter(tmp, OctreeV2HeaderSize, tmp.Length);
        if (!w.WriteValue(value) || w.Position > destination.Length)
            return false;
        tmp.Slice(0, w.Position).CopyTo(destination);
        bytesWritten = w.Position;
        return true;
    }

    internal static bool TryToOctreeV2(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset,
        Span<byte> destination,
        out int bytesWritten) =>
        TryToOctreeV2Core<V1OctreeReader>(data, levels, kind, 0u, valuesOffset, destination, out bytesWritten);

    internal static unsafe bool TryToOctreeV2Core<TReader>(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset,
        Span<byte> destination,
        out int bytesWritten) where TReader : struct, ITree64OctreeReader
    {
        bytesWritten = 0;
        if (levels > Octree.MaxLevels)
            throw new NotSupportedException("Octree<T> supports levels up to 9.");
        if (data.Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source Tree64 data.", nameof(destination));

        if (kind == Tree64StorageKind.Empty)
            return TryWriteOctreeV2Uniform(default, levels, destination, out bytesWritten);

        if (kind == Tree64StorageKind.Uniform)
            return TryWriteOctreeV2Uniform(ReadValueUnchecked(data, valuesOffset, 0), levels, destination, out bytesWritten);

        if (kind == Tree64StorageKind.Dense)
        {
            if (levels == 0)
                return TryWriteOctreeV2Uniform(ReadValueUnchecked(data, valuesOffset, 0), 0, destination, out bytesWritten);
            var ownedDense = ToOctreeV2OwnedCore<TReader>(data, levels, kind, leafNodesOffset, valuesOffset);
            if (ownedDense.Length > destination.Length)
                return false;
            ownedDense.CopyTo(destination);
            bytesWritten = ownedDense.Length;
            return true;
        }

        if (!BitConverter.IsLittleEndian && ValueSize > 1)
        {
            var ownedBe = ToOctreeV2OwnedCore<TReader>(data, levels, kind, leafNodesOffset, valuesOffset);
            if (ownedBe.Length > destination.Length)
                return false;
            ownedBe.CopyTo(destination);
            bytesWritten = ownedBe.Length;
            return true;
        }

        int voxelCount = 1 << (levels * 3);
        int denseLength = OctreeV2HeaderSize + voxelCount * ValueSize;

        if (levels >= 6 && (levels & 1) == 0 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(64, GetParallelProfile(levels)) > 1)
        {
            if (TryToOctreeV2ParallelEvenCore<TReader>(data, levels, leafNodesOffset, valuesOffset, denseLength, destination, out bytesWritten, out _, allocateOwned: false, out bool handled))
                return true;
            if (handled)
                return false;
        }

        // Fast zero-alloc, zero-copy path when caller supplies a buffer >= denseLength (guaranteed to fit any tree or dense fallback!).
        bool direct = destination.Length >= denseLength;
        byte[]? rented = direct ? null : ArrayPool<byte>.Shared.Rent(denseLength);
        try
        {
            Span<byte> target = direct ? destination : rented!.AsSpan(0, denseLength);
            ref byte dataRef = ref MemoryMarshal.GetReference(data);
            ref byte leafBase = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset);
            ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
            var writer = new OctBytesWriter(target, OctreeV2HeaderSize, denseLength);

            bool ok;
            OctSubtree root;
            if (levels == 1)
                ok = EncodeLevel1Tree64ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, ref writer, out root);
            else if ((levels & 1) == 0)
                ok = EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, 0u, levels, ref writer, out root);
            else
                ok = EncodeOddRootTree64ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, levels, ref writer, out root);

            if (ok && root.IsUniform)
                return TryWriteOctreeV2Uniform(root.Value, levels, destination, out bytesWritten);

            if (ok)
            {
                int rootLen = writer.Position - root.NodeOffset;
                if (rootLen >= OctreeMinNodeSize && rootLen <= OctreeMaxNodeSize && rootLen <= byte.MaxValue &&
                    writer.WriteByte((byte)rootLen) && writer.Position < denseLength)
                {
                    int totalLen = writer.Position;
                    WriteOctreeV2Header(target, levels, StorageKind.Tree);
                    if (!direct)
                    {
                        if (totalLen > destination.Length)
                            return false;
                        target.Slice(0, totalLen).CopyTo(destination);
                    }
                    bytesWritten = totalLen;
                    return true;
                }
            }

            if (destination.Length < denseLength)
                return false;
            WriteOctreeV2Header(destination, levels, StorageKind.Dense);
            default(TReader).ExpandToLinear(data, levels, leafNodesOffset, valuesOffset,
                MemoryMarshal.Cast<byte, T>(destination.Slice(OctreeV2HeaderSize, voxelCount * ValueSize)));
            bytesWritten = denseLength;
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static byte[] ToOctreeV2Owned(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint valuesOffset) =>
        ToOctreeV2OwnedCore<V1OctreeReader>(data, levels, kind, 0u, valuesOffset);

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static unsafe byte[] ToOctreeV2OwnedCore<TReader>(
        ReadOnlySpan<byte> data,
        int levels,
        Tree64StorageKind kind,
        uint leafNodesOffset,
        uint valuesOffset) where TReader : struct, ITree64OctreeReader
    {
        if (kind == Tree64StorageKind.Empty)
            return VoxelCodec<T>.BuildUniformOwned(default, levels);

        if (kind == Tree64StorageKind.Uniform)
            return VoxelCodec<T>.BuildUniformOwned(ReadValueUnchecked(data, valuesOffset, 0), levels);

        if (kind == Tree64StorageKind.Dense)
        {
            if (levels == 0)
                return VoxelCodec<T>.BuildUniformOwned(ReadValueUnchecked(data, valuesOffset, 0), 0);
            int denseVoxels = 1 << (levels * 3);
            if (BitConverter.IsLittleEndian || ValueSize == 1)
                return VoxelCodec<T>.BuildOwned(
                    MemoryMarshal.Cast<byte, T>(data.Slice((int)valuesOffset, denseVoxels * ValueSize)),
                    levels, DenseVoxelLayout.Linear);
            var temp = ArrayPool<T>.Shared.Rent(denseVoxels);
            try
            {
                for (int i = 0; i < denseVoxels; i++)
                    temp[i] = ReadValueUnchecked(data, valuesOffset, (uint)i);
                return VoxelCodec<T>.BuildOwned(temp.AsSpan(0, denseVoxels), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<T>.Shared.Return(temp);
            }
        }

        if (!BitConverter.IsLittleEndian && ValueSize > 1)
        {
            int count = 1 << (levels * 3);
            var temp = ArrayPool<T>.Shared.Rent(count);
            try
            {
                default(TReader).ExpandToLinear(data, levels, leafNodesOffset, valuesOffset, temp.AsSpan(0, count));
                return VoxelCodec<T>.BuildOwned(temp.AsSpan(0, count), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<T>.Shared.Return(temp);
            }
        }

        int voxelCount = 1 << (levels * 3);
        int denseLength = OctreeV2HeaderSize + voxelCount * ValueSize;

        if (levels >= 6 && (levels & 1) == 0 &&
            VoxelWorkScheduler.ComputeTargetConcurrency(64, GetParallelProfile(levels)) > 1)
        {
            if (TryToOctreeV2ParallelEvenCore<TReader>(data, levels, leafNodesOffset, valuesOffset, denseLength, Span<byte>.Empty, out _, out var par, allocateOwned: true, out _))
                return par!;
        }

        // Sequential single-pass Tree64 -> Octree v2 fusion.
        var scratch = ArrayPool<byte>.Shared.Rent(denseLength);
        try
        {
            ref byte dataRef = ref MemoryMarshal.GetReference(data);
            ref byte leafBase = ref Unsafe.Add(ref dataRef, (nuint)leafNodesOffset);
            ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
            var writer = new OctBytesWriter(scratch.AsSpan(0, denseLength), OctreeV2HeaderSize, denseLength);

            bool ok;
            OctSubtree root;
            if (levels == 1)
            {
                ok = EncodeLevel1Tree64ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, ref writer, out root);
            }
            else if ((levels & 1) == 0)
            {
                ok = EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, 0u, levels, ref writer, out root);
            }
            else
            {
                ok = EncodeOddRootTree64ToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, levels, ref writer, out root);
            }

            if (ok && root.IsUniform)
                return VoxelCodec<T>.BuildUniformOwned(root.Value, levels);

            if (ok)
            {
                int rootLen = writer.Position - root.NodeOffset;
                if (rootLen >= OctreeMinNodeSize && rootLen <= OctreeMaxNodeSize && rootLen <= byte.MaxValue &&
                    writer.WriteByte((byte)rootLen) && writer.Position < denseLength)
                {
                    int totalLen = writer.Position;
                    WriteOctreeV2Header(scratch, levels, StorageKind.Tree);
#if NET10_0_OR_GREATER
                    var encoded = GC.AllocateUninitializedArray<byte>(totalLen);
#else
                    var encoded = new byte[totalLen];
#endif
                    scratch.AsSpan(0, totalLen).CopyTo(encoded);
                    return encoded;
                }
            }

            return BuildDenseOctreeV2FromTree64<TReader>(data, levels, leafNodesOffset, valuesOffset, denseLength);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool EncodeOddRootTree64ToOctree<TReader>(
        ref byte dataRef, ref byte leafBase, ref T valBase, int levels, ref OctBytesWriter writer, out OctSubtree root)
        where TReader : struct, ITree64OctreeReader
    {
        default(TReader).ReadInternal(ref dataRef, 0u, out ulong childMask, out ulong leafMask, out uint cc, out uint fv);
        childMask &= Tree64Codec.OddRootActiveMask;
        leafMask &= Tree64Codec.OddRootActiveMask;
        nuint vc = fv;

        Span<T> rVals = stackalloc T[8];
        Span<int> rOffs = stackalloc int[8];
        byte rMask = 0;
        var oddSlots = Tree64LookupTables.OddRootSlots;
        int childOctLevel = levels - 1;

        for (int c0 = 0; c0 < 8; c0++)
        {
            ulong bit = 1UL << oddSlots[c0];
            if ((childMask & bit) != 0UL)
            {
                if (!EncodeTree64NodeToOctree<TReader>(ref dataRef, ref leafBase, ref valBase, cc++, childOctLevel, ref writer, out var sub))
                {
                    root = default;
                    return false;
                }
                if (sub.IsUniform) { rMask |= (byte)(1 << c0); rVals[c0] = sub.Value; }
                else { rOffs[c0] = sub.NodeOffset; }
            }
            else if ((leafMask & bit) != 0UL)
            {
                rMask |= (byte)(1 << c0);
                rVals[c0] = Unsafe.Add(ref valBase, vc++);
            }
            else
            {
                rMask |= (byte)(1 << c0);
                rVals[c0] = default;
            }
        }
        return EmitOctreeParentNode(rMask, rVals, rOffs, ref writer, out root);
    }

    private static bool EncodeLevel1Tree64ToOctree<TReader>(
        ref byte dataRef, ref byte leafBase, ref T valBase, ref OctBytesWriter writer, out OctSubtree result)
        where TReader : struct, ITree64OctreeReader
    {
        default(TReader).ReadLeaf(ref dataRef, ref leafBase, 0u, out ulong leafMask, out uint fv);
        leafMask &= Tree64Codec.OddRootActiveMask;
        if (leafMask == 0UL) { result = OctSubtree.Uniform(default); return true; }
        nuint vc = fv;
        Span<T> vals = stackalloc T[8];
        var oddSlots = Tree64LookupTables.OddRootSlots;
        for (int i = 0; i < 8; i++)
            vals[i] = (leafMask & (1UL << oddSlots[i])) != 0UL ? Unsafe.Add(ref valBase, vc++) : default;

        T v0 = vals[0];
        if (leafMask == Tree64Codec.OddRootActiveMask &&
            AreEqual(in vals[1], in v0) && AreEqual(in vals[2], in v0) && AreEqual(in vals[3], in v0) &&
            AreEqual(in vals[4], in v0) && AreEqual(in vals[5], in v0) && AreEqual(in vals[6], in v0) && AreEqual(in vals[7], in v0))
        {
            result = OctSubtree.Uniform(v0);
            return true;
        }
        return EmitOctreeUniformLeaf8(vals[0], vals[1], vals[2], vals[3],
            vals[4], vals[5], vals[6], vals[7], ref writer, out result);
    }

    private static byte[] BuildDenseOctreeV2FromTree64<TReader>(
        ReadOnlySpan<byte> data, int levels, uint leafNodesOffset, uint valuesOffset, int denseLength)
        where TReader : struct, ITree64OctreeReader
    {
#if NET10_0_OR_GREATER
        var encoded = GC.AllocateUninitializedArray<byte>(denseLength);
#else
        var encoded = new byte[denseLength];
#endif
        WriteOctreeV2Header(encoded, levels, StorageKind.Dense);
        default(TReader).ExpandToLinear(data, levels, leafNodesOffset, valuesOffset,
            MemoryMarshal.Cast<byte, T>(encoded.AsSpan(OctreeV2HeaderSize)));
        return encoded;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool TryToOctreeV2ParallelEvenCore<TReader>(
        ReadOnlySpan<byte> data,
        int levels,
        uint leafNodesOffset,
        uint valuesOffset,
        int denseLength,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned,
        out bool handled) where TReader : struct, ITree64OctreeReader
    {
        bytesWritten = 0;
        ownedResult = null;
        handled = false;
        ref byte dataRef = ref MemoryMarshal.GetReference(data);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        default(TReader).ReadInternal(ref dataRef, 0u, out ulong rChildMask, out ulong rLeafMask, out uint rFirstChild, out uint rFv);
        nuint rFirstVal = rFv;

        // Pre-unpack root 64 slots once in sequential order.
        Span<uint> slotChildIdx = stackalloc uint[64];
        Span<T> slotLeafVal = stackalloc T[64];
        if (rChildMask != 0UL)
        {
            uint cc = rFirstChild;
            ulong rc = rChildMask;
            do { int b = Tree64BitOps.TrailingZeroCount(rc); slotChildIdx[b] = cc++; rc &= rc - 1UL; } while (rc != 0UL);
        }
        if (rLeafMask != 0UL)
        {
            nuint vc = rFirstVal;
            ulong rl = rLeafMask;
            do { int b = Tree64BitOps.TrailingZeroCount(rl); slotLeafVal[b] = Unsafe.Add(ref valBase, vc++); rl &= rl - 1UL; } while (rl != 0UL);
        }

        Tree64ToOctreeSlotMeta* meta = stackalloc Tree64ToOctreeSlotMeta[64];
        byte* uniformBuf = stackalloc byte[64 * 64];
        int* workSlotIdx = stackalloc int[64];
        uint* workChildIdx = stackalloc uint[64];
        int* dstSlotOffsets = stackalloc int[64];
        int workCount = 0;

        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;
        for (int c0 = 0; c0 < 8; c0++)
        {
            int bBase = baseSlots[c0];
            for (int c1 = 0; c1 < 8; c1++)
            {
                int idx = (c0 << 3) | c1;
                int b = bBase + gOffsets[c1];
                ulong bit = 1UL << b;
                if ((rChildMask & bit) != 0UL)
                {
                    workSlotIdx[workCount] = idx;
                    workChildIdx[workCount] = slotChildIdx[b];
                    workCount++;
                }
                else
                {
                    T v = (rLeafMask & bit) != 0UL ? slotLeafVal[b] : default;
                    Unsafe.WriteUnaligned(uniformBuf + idx * 64, v);
                    meta[idx] = new Tree64ToOctreeSlotMeta { Completed = true, IsUniform = true, Length = 0, RootOffset = 0 };
                }
            }
        }

        if (workCount <= 1)
            return false; // Tiny tree -> fall back to single-pass sequential without thread dispatch.

        int subVoxels = 1 << ((levels - 2) * 3);
        int exactSubCap = levels <= 7
            ? Math.Min(denseLength, checked((int)(((long)(subVoxels - 1) / 7L) * OctreeMaxNodeSize + 64L)))
            : (denseLength >> 6) + 4096;

        var ctx = ToOctreeTwoPhaseContext.Acquire(out bool ownsCtx);
        try
        {
            ToOctreeTwoPhaseState state;
            fixed (byte* dataPtr = data)
            fixed (byte* destPtr = destination)
            {
                state = new ToOctreeTwoPhaseState
                {
                    DataPtr = dataPtr,
                    LeafPtr = dataPtr + leafNodesOffset,
                    ValPtr = (T*)(dataPtr + valuesOffset),
                    DestPtr = allocateOwned ? null : destPtr,
                    DestLength = allocateOwned ? 0 : destination.Length,
                    Levels = levels,
                    ChildOctLevel = levels - 2,
                    DenseLength = denseLength,
                    ExactSubCap = exactSubCap,
                    WorkSlotIdx = workSlotIdx,
                    WorkChildIdx = workChildIdx,
                    DstSlotOffsets = dstSlotOffsets,
                    Meta = meta,
                    UniformBuf = uniformBuf,
                    AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                };
                var profile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.ExecuteTwoPhase(workCount, profile,
                    &ToOctreePhase1Worker<TReader>, &ToOctreeMidPhase, &ToOctreePhase2CopyWorker, ctx, (nint)(&state));
#else
                VoxelWorkScheduler.ExecuteTwoPhase(workCount, profile,
                    ToOctreePhase1Delegate<TReader>.Invoke, s_toOctreeMidPhase, s_toOctreePhase2, ctx, (nint)(&state));
#endif
            }

            handled = true;
            switch (state.MidStatus)
            {
                case ToOctreeMidStatus.CopyTree:
                    ownedResult = ctx.OwnedResult;
                    bytesWritten = state.TotalLength;
                    return true;
                case ToOctreeMidStatus.DestTooSmall:
                    return false;
                case ToOctreeMidStatus.Uniform:
                {
                    T first = Unsafe.ReadUnaligned<T>(uniformBuf);
                    if (allocateOwned)
                    {
                        ownedResult = VoxelCodec<T>.BuildUniformOwned(first, levels);
                        bytesWritten = ownedResult.Length;
                        return true;
                    }
                    return TryWriteOctreeV2Uniform(first, levels, destination, out bytesWritten);
                }
                default:
                    return EmitDenseFallback<TReader>(data, levels, leafNodesOffset, valuesOffset, denseLength, destination, out bytesWritten, out ownedResult, allocateOwned);
            }
        }
        finally
        {
            ToOctreeTwoPhaseContext.Release(ctx, ownsCtx);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool allSameUniform(ReadOnlySpan<T> d1Vals, in T first) =>
        AreEqual(in d1Vals[1], in first) && AreEqual(in d1Vals[2], in first) &&
        AreEqual(in d1Vals[3], in first) && AreEqual(in d1Vals[4], in first) &&
        AreEqual(in d1Vals[5], in first) && AreEqual(in d1Vals[6], in first) &&
        AreEqual(in d1Vals[7], in first);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EmitDenseFallback<TReader>(
        ReadOnlySpan<byte> data, int levels, uint leafNodesOffset, uint valuesOffset, int denseLength,
        Span<byte> destination, out int bytesWritten, out byte[]? ownedResult, bool allocateOwned)
        where TReader : struct, ITree64OctreeReader
    {
        ownedResult = null;
        bytesWritten = 0;
        if (allocateOwned)
        {
            ownedResult = BuildDenseOctreeV2FromTree64<TReader>(data, levels, leafNodesOffset, valuesOffset, denseLength);
            bytesWritten = ownedResult.Length;
            return true;
        }
        if (destination.Length < denseLength)
            return false;
        int voxelCount = 1 << (levels * 3);
        WriteOctreeV2Header(destination, levels, StorageKind.Dense);
        default(TReader).ExpandToLinear(data, levels, leafNodesOffset, valuesOffset,
            MemoryMarshal.Cast<byte, T>(destination.Slice(OctreeV2HeaderSize, voxelCount * ValueSize)));
        bytesWritten = denseLength;
        return true;
    }
}
