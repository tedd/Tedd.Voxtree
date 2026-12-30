using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

internal static partial class Tree64Codec<T> where T : unmanaged
{
    internal static unsafe void CopyToFast(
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
            if (BitConverter.IsLittleEndian || ValueSize == 1)
            {
                ReadOnlySpan<T> src = MemoryMarshal.Cast<byte, T>(data.Slice((int)valuesOffset, count * ValueSize));
                if (layout == DenseVoxelLayout.Linear)
                {
                    int byteCount = count * ValueSize;
                    if (byteCount >= 262144 && VoxelWorkScheduler.ComputeTargetConcurrency(8, VoxelWorkProfile.CoherenceSensitive) > 1)
                    {
                        CopyDenseLinearParallel(src, dst);
                        return;
                    }
                    src.CopyTo(dst);
                    return;
                }
                DenseVoxel.ConvertLayout(src, dst, levels, DenseVoxelLayout.Linear, layout);
                return;
            }

            int denseSide = 1 << levels;
            for (int x = 0; x < denseSide; x++)
                for (int y = 0; y < denseSide; y++)
                    for (int z = 0; z < denseSide; z++)
                        dst[DenseVoxel.Index(x, y, z, denseSide, layout)] =
                            ReadValueUnchecked(data, valuesOffset, (uint)((x * denseSide + y) * denseSide + z));
            return;
        }

        if (!BitConverter.IsLittleEndian && ValueSize > 1)
        {
            dst.Clear();
            ExpandNodeToDenseBigEndian(data, 0, 0, 0, 0, Tree64Codec.RootShift(levels),
                Tree64Codec.RootActiveMask(levels), valuesOffset, 1 << levels, layout, dst);
            return;
        }

        ref byte dataRef = ref MemoryMarshal.GetReference(data);
        ref T valBase = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref dataRef, (nuint)valuesOffset));
        ref T dstRef = ref MemoryMarshal.GetReference(dst);

        if (levels == 1)
        {
            dst.Clear();
            ExpandLevel1LittleEndian(ref dataRef, ref valBase, ref dstRef, layout);
            return;
        }

        int side = 1 << levels;
        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);
        nuint totalValElems = (nuint)((data.Length - (int)valuesOffset) / ValueSize);
        nuint safeExpandEnd = totalValElems > 70 ? totalValElems - 70 : 0;

        if (levels >= 6)
        {
            int taskCount = (levels & 1) == 0 ? 16 : 4;
            var profile = levels == 6 ? VoxelWorkProfile.CoherenceSensitive : VoxelWorkProfile.BandwidthBound;
            if (VoxelWorkScheduler.ComputeTargetConcurrency(taskCount, profile) > 1)
            {
                CopyToParallel(data, dst, levels, valuesOffset, safeExpandEnd, layout, taskCount, profile);
                return;
            }
        }

        if (layout == DenseVoxelLayout.Linear)
        {
            ExpandNodeLinear(ref dataRef, ref valBase, 0u, ref dstRef, 0, side, side * side, rootShift, rootMask, safeExpandEnd);
        }
        else if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            int brickSide = side >> 2;
            ExpandNodeBrick4x4x4(ref dataRef, ref valBase, 0u, ref dstRef, 0, 0, 0, brickSide, brickSide * brickSide, rootShift, rootMask, safeExpandEnd);
        }
        else if (layout == DenseVoxelLayout.Morton)
        {
            ExpandNodeMorton(ref dataRef, ref valBase, 0u, ref dstRef, 0, rootShift, rootMask, safeExpandEnd);
        }
        else
        {
            var strides = new LinearStrides(layout, side);
            ExpandNodeStrided(ref dataRef, ref valBase, 0u, ref dstRef, 0, strides.X, strides.Y, strides.Z, rootShift, rootMask, safeExpandEnd);
        }
    }

    private unsafe struct DenseCopyParallelState
    {
        public T* SrcPtr;
        public T* DstPtr;
        public int ChunkElems;
    }

    private static unsafe void DenseCopyChunkWorker(object? _, nint stateAddr, int chunk)
    {
        ref readonly var s = ref *(DenseCopyParallelState*)stateAddr;
        int off = chunk * s.ChunkElems;
        new ReadOnlySpan<T>(s.SrcPtr + off, s.ChunkElems).CopyTo(new Span<T>(s.DstPtr + off, s.ChunkElems));
    }

    private static unsafe void CopyDenseLinearParallel(ReadOnlySpan<T> src, Span<T> dst)
    {
        const int chunks = 8;
        fixed (T* srcPtr = src)
        fixed (T* dstPtr = dst)
        {
            var state = new DenseCopyParallelState
            {
                SrcPtr = srcPtr,
                DstPtr = dstPtr,
                ChunkElems = src.Length >> 3
            };
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.CoherenceSensitive, &DenseCopyChunkWorker, null, (nint)(&state));
#else
            nint addr = (nint)(&state);
            VoxelWorkScheduler.Execute(chunks, VoxelWorkProfile.CoherenceSensitive, i => DenseCopyChunkWorker(null, addr, i));
#endif
        }
    }

    private static void ExpandLevel1LittleEndian(ref byte dataRef, ref T valBase, ref T dstRef, DenseVoxelLayout layout)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8)) & Tree64Codec.OddRootActiveMask;
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
        while (leafMask != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(leafMask);
            int x = (b >> 4) & 1;
            int y = (b >> 2) & 1;
            int z = b & 1;
            Unsafe.Add(ref dstRef, (nuint)(uint)DenseVoxel.Index(x, y, z, 2, layout)) = Unsafe.Add(ref valBase, vc++);
            leafMask &= leafMask - 1UL;
        }
    }

    // -------------------------------------------------------------------------
    // Parallel CopyTo (levels >= 6): cache-line-disjoint root-slot partitioning
    // along each layout's two outermost major axes (PAR-01, PAR-05b).
    // -------------------------------------------------------------------------

    private unsafe struct CopyToParallelState
    {
        public byte* DataPtr;
        public T* ValPtr;
        public T* DstPtr;
        public nuint SafeExpandEnd;
        public byte* RootKind;       // 0 = Empty, 1 = Uniform, 2 = Child (indexed by slot b 0..63)
        public uint* RootChildIdx;
        public T* RootUniformVal;
        public int Levels;
        public int Side;
        public int PlaneStride;
        public int RootShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
    }

    private static unsafe void CopyToWorker(object? _, nint stateAddr, int task)
    {
        ref readonly var s = ref *(CopyToParallelState*)stateAddr;
        ref byte dataRef = ref Unsafe.AsRef<byte>(s.DataPtr);
        ref T valBase = ref Unsafe.AsRef<T>(s.ValPtr);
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
                    ExpandLeaf4Linear(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, (nuint)(uint)s.Side, (nuint)(uint)s.PlaneStride, s.SafeExpandEnd);
                else
                    ExpandNodeLinear(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, s.Side, s.PlaneStride, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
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
                    ExpandLeaf4Brick4x4x4(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, baseBX * brickPlane + baseBY * brickSide + baseBZ, s.SafeExpandEnd);
                else
                    ExpandNodeBrick4x4x4(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, baseBX, baseBY, baseBZ, brickSide, brickPlane, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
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
                    ExpandLeaf4Morton(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotMorton, s.SafeExpandEnd);
                else
                    ExpandNodeMorton(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotMorton, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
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
                ExpandLeaf4Strided(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, sx, sy, sz, s.SafeExpandEnd);
            else
                ExpandNodeStrided(ref dataRef, ref valBase, s.RootChildIdx[b], ref dstRef, slotOff, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, s.SafeExpandEnd);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe void CopyToParallel(
        ReadOnlySpan<byte> data,
        Span<T> dst,
        int levels,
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
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize);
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
        fixed (byte* dataPtr = data)
        fixed (T* dstPtr = dst)
        {
            var state = new CopyToParallelState
            {
                DataPtr = dataPtr,
                ValPtr = (T*)(dataPtr + valuesOffset),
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
            VoxelWorkScheduler.Execute(taskCount, profile, &CopyToWorker, null, (nint)(&state));
#else
            nint addr = (nint)(&state);
            VoxelWorkScheduler.Execute(taskCount, profile, t => CopyToWorker(null, addr, t));
#endif
        }
    }

    // -------------------------------------------------------------------------
    // A. Linear XYZ Specialized Expander (unit-stride Z, SIMD 4-wide row stores)
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRow4Zero(ref T dstRef, nuint offset)
    {
#if NET10_0_OR_GREATER
        if (ValueSize == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128<uint>.Zero.StoreUnsafe(ref Unsafe.As<T, uint>(ref dstRef), offset);
            return;
        }
        if (ValueSize == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong>.Zero.StoreUnsafe(ref Unsafe.As<T, ulong>(ref dstRef), offset);
            return;
        }
#endif
        if (ValueSize == 1)
        {
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, offset)), 0u);
            return;
        }
        if (ValueSize == 2)
        {
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, offset)), 0UL);
            return;
        }
        MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, offset), 4).Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRow4Value(ref T dstRef, nuint offset, T val)
    {
#if NET10_0_OR_GREATER
        if (ValueSize == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128.Create(Unsafe.As<T, uint>(ref val)).StoreUnsafe(ref Unsafe.As<T, uint>(ref dstRef), offset);
            return;
        }
        if (ValueSize == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256.Create(Unsafe.As<T, ulong>(ref val)).StoreUnsafe(ref Unsafe.As<T, ulong>(ref dstRef), offset);
            return;
        }
#endif
        if (ValueSize == 1)
        {
            uint v = Unsafe.As<T, byte>(ref val) * 0x01010101u;
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, offset)), v);
            return;
        }
        if (ValueSize == 2)
        {
            ulong v = Unsafe.As<T, ushort>(ref val) * 0x0001000100010001UL;
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, offset)), v);
            return;
        }
        MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, offset), 4).Fill(val);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow4(ref T srcRef, nuint srcOff, ref T dstRef, nuint dstOff)
    {
#if NET10_0_OR_GREATER
        if (ValueSize == 4 && Vector128.IsHardwareAccelerated)
        {
            Vector128.LoadUnsafe(ref Unsafe.As<T, uint>(ref srcRef), srcOff)
                .StoreUnsafe(ref Unsafe.As<T, uint>(ref dstRef), dstOff);
            return;
        }
        if (ValueSize == 8 && Vector256.IsHardwareAccelerated)
        {
            Vector256.LoadUnsafe(ref Unsafe.As<T, ulong>(ref srcRef), srcOff)
                .StoreUnsafe(ref Unsafe.As<T, ulong>(ref dstRef), dstOff);
            return;
        }
#endif
        if (ValueSize == 1)
        {
            uint v = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref srcRef, srcOff)));
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, dstOff)), v);
            return;
        }
        if (ValueSize == 2)
        {
            ulong v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref srcRef, srcOff)));
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref dstRef, dstOff)), v);
            return;
        }
        Unsafe.Add(ref dstRef, dstOff) = Unsafe.Add(ref srcRef, srcOff);
        Unsafe.Add(ref dstRef, dstOff + 1) = Unsafe.Add(ref srcRef, srcOff + 1);
        Unsafe.Add(ref dstRef, dstOff + 2) = Unsafe.Add(ref srcRef, srcOff + 2);
        Unsafe.Add(ref dstRef, dstOff + 3) = Unsafe.Add(ref srcRef, srcOff + 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillCubeLinearZero(ref T dstRef, nuint baseOff, int side, int planeStride, int step)
    {
        nuint rStride = (nuint)(uint)side;
        nuint pStride = (nuint)(uint)planeStride;
        if (step == 4)
        {
            nuint px = baseOff;
            for (int x = 0; x < 4; x++, px += pStride)
            {
                WriteRow4Zero(ref dstRef, px);
                WriteRow4Zero(ref dstRef, px + rStride);
                WriteRow4Zero(ref dstRef, px + rStride * 2);
                WriteRow4Zero(ref dstRef, px + rStride * 3);
            }
            return;
        }

        nuint ox = baseOff;
        for (int x = 0; x < step; x++, ox += pStride)
        {
            nuint oy = ox;
            for (int y = 0; y < step; y++, oy += rStride)
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, oy), step).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillCubeLinear(ref T dstRef, nuint baseOff, int side, int planeStride, int step, T val)
    {
        nuint rStride = (nuint)(uint)side;
        nuint pStride = (nuint)(uint)planeStride;
        if (step == 4)
        {
            nuint px = baseOff;
            for (int x = 0; x < 4; x++, px += pStride)
            {
                WriteRow4Value(ref dstRef, px, val);
                WriteRow4Value(ref dstRef, px + rStride, val);
                WriteRow4Value(ref dstRef, px + rStride * 2, val);
                WriteRow4Value(ref dstRef, px + rStride * 3, val);
            }
            return;
        }

        nuint ox = baseOff;
        for (int x = 0; x < step; x++, ox += pStride)
        {
            nuint oy = ox;
            for (int y = 0; y < step; y++, oy += rStride)
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, oy), step).Fill(val);
        }
    }

    private static void ExpandNodeLinear(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint baseOff,
        int side,
        int planeStride,
        int shift,
        ulong activeMask,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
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
                ExpandLeaf4Linear(ref dataRef, ref valBase, childCursor++, ref dstRef, off, uSide, uPlane, safeExpandEnd);
            else
                ExpandNodeLinear(ref dataRef, ref valBase, childCursor++, ref dstRef, off, side, planeStride, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4LinearUInt32PartialAvx2(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        ref uint dstRef,
        nuint baseOff,
        nuint rowStride,
        nuint planeStride)
    {
        ref ulong expPermRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.ExpandPerm8);
        nuint rowStride2 = rowStride + rowStride;
        nuint rowStride3 = rowStride2 + rowStride;
        nuint ox = baseOff;
        for (int x = 0; x < 4; x++, ox += planeStride, leafMask >>= 16)
        {
            Vector256<uint> v01 = Expand8UInt32(ref valBase, ref vc, (uint)leafMask & 0xFFu, ref expPermRef);
            v01.GetLower().StoreUnsafe(ref dstRef, ox);
            v01.GetUpper().StoreUnsafe(ref dstRef, ox + rowStride);

            Vector256<uint> v23 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 8) & 0xFFu, ref expPermRef);
            v23.GetLower().StoreUnsafe(ref dstRef, ox + rowStride2);
            v23.GetUpper().StoreUnsafe(ref dstRef, ox + rowStride3);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4Brick4x4x4UInt32PartialAvx2(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        ref uint dstBrick)
    {
        ref ulong expPermRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.ExpandPerm8);
        for (nuint off = 0; off < 64; off += 8, leafMask >>= 8)
            Expand8UInt32(ref valBase, ref vc, (uint)leafMask & 0xFFu, ref expPermRef).StoreUnsafe(ref dstBrick, off);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4Linear(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint baseOff,
        nuint rowStride,
        nuint planeStride,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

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

    // -------------------------------------------------------------------------
    // B. Morton Specialized Expander (every subtree is a single contiguous slice!)
    // -------------------------------------------------------------------------

    private static void ExpandNodeMorton(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint mortonBase,
        int shift,
        ulong activeMask,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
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
                ExpandLeaf4Morton(ref dataRef, ref valBase, childCursor++, ref dstRef, off, safeExpandEnd);
            else
                ExpandNodeMorton(ref dataRef, ref valBase, childCursor++, ref dstRef, off, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

#if NET10_0_OR_GREATER
    // Branchless AVX2 8-lane expand (SIMD-12/JIT-12): ExpandPerm8[0] zeroes all lanes via VPSRAD+VPANDN,
    // ExpandPerm8[0xFF] is identity -> 0 branches, 6 straight-line instructions, safe whenever vc < safeExpandEnd.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Expand8UInt32(
        ref uint valBase,
        ref nuint vc,
        uint m8,
        ref ulong expPermRef)
    {
        Vector256<uint> v = Vector256.LoadUnsafe(ref valBase, vc);
        Vector256<int> ctrl = Avx2.ConvertToVector256Int32(
            Vector128.CreateScalarUnsafe(Unsafe.Add(ref expPermRef, (nuint)m8)).AsSByte());
        vc += (nuint)System.Numerics.BitOperations.PopCount(m8);
        Vector256<uint> permuted = Avx2.PermuteVar8x32(v, ctrl.AsUInt32());
        Vector256<uint> zeroMask = Avx2.ShiftRightArithmetic(ctrl, 31).AsUInt32();
        return Avx2.AndNot(zeroMask, permuted);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreMortonPairUInt32(
        Vector256<uint> a, Vector256<uint> b,
        ref uint dst, nuint offLo, nuint offHi)
    {
        Vector256<ulong> u0 = Avx2.UnpackLow(a, b).AsUInt64();
        Vector256<ulong> u1 = Avx2.UnpackHigh(a, b).AsUInt64();
        Avx2.Permute4x64(u0, 0b11_01_10_00).AsUInt32().StoreUnsafe(ref dst, offLo);
        Avx2.Permute4x64(u1, 0b11_01_10_00).AsUInt32().StoreUnsafe(ref dst, offHi);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4MortonUInt32PartialAvx2(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        nuint safeExpandEnd,
        ref uint dstBlock)
    {
        if (leafMask == 0UL)
        {
            Vector256<uint> z = Vector256<uint>.Zero;
            z.StoreUnsafe(ref dstBlock, 0);  z.StoreUnsafe(ref dstBlock, 8);
            z.StoreUnsafe(ref dstBlock, 16); z.StoreUnsafe(ref dstBlock, 24);
            z.StoreUnsafe(ref dstBlock, 32); z.StoreUnsafe(ref dstBlock, 40);
            z.StoreUnsafe(ref dstBlock, 48); z.StoreUnsafe(ref dstBlock, 56);
            return;
        }

        if (vc < safeExpandEnd)
        {
            ref ulong expPermRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.ExpandPerm8);
            nuint dstOff = 0;
            for (int half = 0; half < 2; half++, leafMask >>= 32, dstOff = 8)
            {
                Vector256<uint> t0 = Expand8UInt32(ref valBase, ref vc, (uint)leafMask & 0xFFu, ref expPermRef);
                Vector256<uint> t1 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 8) & 0xFFu, ref expPermRef);
                Vector256<uint> t2 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 16) & 0xFFu, ref expPermRef);
                Vector256<uint> t3 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 24) & 0xFFu, ref expPermRef);
                StoreMortonPairUInt32(t0, t2, ref dstBlock, dstOff,      dstOff + 32);
                StoreMortonPairUInt32(t1, t3, ref dstBlock, dstOff + 16, dstOff + 48);
            }
            return;
        }

        ExpandLeaf4MortonUInt32ScalarSlow(leafMask, ref valBase, vc, ref dstBlock);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4MortonUInt32ScalarSlow(ulong leafMask, ref uint valBase, nuint vc, ref uint dstBlock)
    {
        Vector256<uint> z = Vector256<uint>.Zero;
        z.StoreUnsafe(ref dstBlock, 0);  z.StoreUnsafe(ref dstBlock, 8);
        z.StoreUnsafe(ref dstBlock, 16); z.StoreUnsafe(ref dstBlock, 24);
        z.StoreUnsafe(ref dstBlock, 32); z.StoreUnsafe(ref dstBlock, 40);
        z.StoreUnsafe(ref dstBlock, 48); z.StoreUnsafe(ref dstBlock, 56);
        ref byte t2mRef = ref MemoryMarshal.GetReference(Tree64LookupTables.Tree64ToMorton64);
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = System.Numerics.BitOperations.TrailingZeroCount(rem);
            Unsafe.Add(ref dstBlock, (nuint)Unsafe.Add(ref t2mRef, (nuint)(uint)b)) = Unsafe.Add(ref valBase, vc++);
            rem &= rem - 1UL;
        }
    }

    // Shared V1 & V2 AVX2 inverse Tree64->Morton 4x4x4 leaf expander (SIMD-08/SIMD-12/JIT-03b):
    // Full leaf (common case) stays tiny (~198 B inline); partial leaf uses branchless 2-half NoInlining helper.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4MortonUInt32Avx2(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        nuint safeExpandEnd,
        ref uint dstBlock)
    {
        if (leafMask == ulong.MaxValue)
        {
            StoreMortonPairUInt32(Vector256.LoadUnsafe(ref valBase, vc + 0),  Vector256.LoadUnsafe(ref valBase, vc + 16), ref dstBlock, 0,  32);
            StoreMortonPairUInt32(Vector256.LoadUnsafe(ref valBase, vc + 8),  Vector256.LoadUnsafe(ref valBase, vc + 24), ref dstBlock, 16, 48);
            StoreMortonPairUInt32(Vector256.LoadUnsafe(ref valBase, vc + 32), Vector256.LoadUnsafe(ref valBase, vc + 48), ref dstBlock, 8,  40);
            StoreMortonPairUInt32(Vector256.LoadUnsafe(ref valBase, vc + 40), Vector256.LoadUnsafe(ref valBase, vc + 56), ref dstBlock, 24, 56);
            return;
        }

        ExpandLeaf4MortonUInt32PartialAvx2(leafMask, ref valBase, vc, safeExpandEnd, ref dstBlock);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4Morton(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint mortonBase,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));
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

    // -------------------------------------------------------------------------
    // C. General Strided Layouts (unit-stride innermost Span.Fill/Clear, MEM-10)
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillCubeStridedZero(ref T dstRef, nuint baseOff, int sx, int sy, int sz, int step)
    {
        nuint outerStride, midStride;
        if (sx == 1)
        {
            if (sy < sz) { outerStride = (nuint)(uint)sz; midStride = (nuint)(uint)sy; }
            else         { outerStride = (nuint)(uint)sy; midStride = (nuint)(uint)sz; }
        }
        else if (sy == 1)
        {
            if (sx < sz) { outerStride = (nuint)(uint)sz; midStride = (nuint)(uint)sx; }
            else         { outerStride = (nuint)(uint)sx; midStride = (nuint)(uint)sz; }
        }
        else
        {
            if (sx < sy) { outerStride = (nuint)(uint)sy; midStride = (nuint)(uint)sx; }
            else         { outerStride = (nuint)(uint)sx; midStride = (nuint)(uint)sy; }
        }

        if (step == 4)
        {
            nuint oa = baseOff;
            for (int a = 0; a < 4; a++, oa += outerStride)
            {
                WriteRow4Zero(ref dstRef, oa);
                WriteRow4Zero(ref dstRef, oa + midStride);
                WriteRow4Zero(ref dstRef, oa + midStride * 2);
                WriteRow4Zero(ref dstRef, oa + midStride * 3);
            }
            return;
        }

        nuint o = baseOff;
        for (int a = 0; a < step; a++, o += outerStride)
        {
            nuint m = o;
            for (int b = 0; b < step; b++, m += midStride)
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, m), step).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillCubeStrided(ref T dstRef, nuint baseOff, int sx, int sy, int sz, int step, T val)
    {
        nuint outerStride, midStride;
        if (sx == 1)
        {
            if (sy < sz) { outerStride = (nuint)(uint)sz; midStride = (nuint)(uint)sy; }
            else         { outerStride = (nuint)(uint)sy; midStride = (nuint)(uint)sz; }
        }
        else if (sy == 1)
        {
            if (sx < sz) { outerStride = (nuint)(uint)sz; midStride = (nuint)(uint)sx; }
            else         { outerStride = (nuint)(uint)sx; midStride = (nuint)(uint)sz; }
        }
        else
        {
            if (sx < sy) { outerStride = (nuint)(uint)sy; midStride = (nuint)(uint)sx; }
            else         { outerStride = (nuint)(uint)sx; midStride = (nuint)(uint)sy; }
        }

        if (step == 4)
        {
            nuint oa = baseOff;
            for (int a = 0; a < 4; a++, oa += outerStride)
            {
                WriteRow4Value(ref dstRef, oa, val);
                WriteRow4Value(ref dstRef, oa + midStride, val);
                WriteRow4Value(ref dstRef, oa + midStride * 2, val);
                WriteRow4Value(ref dstRef, oa + midStride * 3, val);
            }
            return;
        }

        nuint o = baseOff;
        for (int a = 0; a < step; a++, o += outerStride)
        {
            nuint m = o;
            for (int b = 0; b < step; b++, m += midStride)
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref dstRef, m), step).Fill(val);
        }
    }

    private static void ExpandNodeStrided(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint baseOff,
        int sx, int sy, int sz,
        int shift,
        ulong activeMask,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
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
                ExpandLeaf4Strided(ref dataRef, ref valBase, childCursor++, ref dstRef, off, sx, sy, sz, safeExpandEnd);
            else
                ExpandNodeStrided(ref dataRef, ref valBase, childCursor++, ref dstRef, off, sx, sy, sz, nextShift, Tree64Codec.FullActiveMask, safeExpandEnd);
            childMask &= childMask - 1UL;
        }
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeStoreUnitX2YAvx2(
        Vector256<uint> x0, Vector256<uint> x1, Vector256<uint> x2, Vector256<uint> x3,
        ref uint dstRef, nuint dyOff, nuint uy, nuint uz, nuint uz2, nuint uz3)
    {
        // In-lane 128-bit 4x4 transpose processes y and y+1 simultaneously with 0 cross-lane permutes (SIMD-08)!
        Vector256<uint> t0 = Avx2.UnpackLow(x0, x1);
        Vector256<uint> t1 = Avx2.UnpackHigh(x0, x1);
        Vector256<uint> t2 = Avx2.UnpackLow(x2, x3);
        Vector256<uint> t3 = Avx2.UnpackHigh(x2, x3);

        Vector256<uint> r0 = Avx2.UnpackLow(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
        Vector256<uint> r1 = Avx2.UnpackHigh(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
        Vector256<uint> r2 = Avx2.UnpackLow(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();
        Vector256<uint> r3 = Avx2.UnpackHigh(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();

        nuint dy1 = dyOff + uy;
        r0.GetLower().StoreUnsafe(ref dstRef, dyOff);
        r0.GetUpper().StoreUnsafe(ref dstRef, dy1);
        r1.GetLower().StoreUnsafe(ref dstRef, dyOff + uz);
        r1.GetUpper().StoreUnsafe(ref dstRef, dy1 + uz);
        r2.GetLower().StoreUnsafe(ref dstRef, dyOff + uz2);
        r2.GetUpper().StoreUnsafe(ref dstRef, dy1 + uz2);
        r3.GetLower().StoreUnsafe(ref dstRef, dyOff + uz3);
        r3.GetUpper().StoreUnsafe(ref dstRef, dy1 + uz3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4StridedUnitXUInt32PartialAvx2(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        ref uint dstRef,
        nuint baseOff,
        nuint uy,
        nuint uz)
    {
        ref ulong expPermRef = ref MemoryMarshal.GetArrayDataReference(Tree64SimdTables.ExpandPerm8);
        Vector256<uint> p00 = Expand8UInt32(ref valBase, ref vc, (uint)leafMask & 0xFFu, ref expPermRef);
        Vector256<uint> p01 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 8) & 0xFFu, ref expPermRef);
        Vector256<uint> p10 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 16) & 0xFFu, ref expPermRef);
        Vector256<uint> p11 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 24) & 0xFFu, ref expPermRef);
        Vector256<uint> p20 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 32) & 0xFFu, ref expPermRef);
        Vector256<uint> p21 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 40) & 0xFFu, ref expPermRef);
        Vector256<uint> p30 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 48) & 0xFFu, ref expPermRef);
        Vector256<uint> p31 = Expand8UInt32(ref valBase, ref vc, (uint)(leafMask >> 56), ref expPermRef);

        nuint uz2 = uz + uz;
        nuint uz3 = uz2 + uz;
        TransposeStoreUnitX2YAvx2(p00, p10, p20, p30, ref dstRef, baseOff, uy, uz, uz2, uz3);
        TransposeStoreUnitX2YAvx2(p01, p11, p21, p31, ref dstRef, baseOff + uy + uy, uy, uz, uz2, uz3);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandLeaf4StridedUnitXUInt32Fallback(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        ref uint dstRef,
        nuint baseOff,
        nuint uy,
        nuint uz)
    {
        Span<uint> buf = stackalloc uint[64];
        ref uint bufRef = ref MemoryMarshal.GetReference(buf);
        if (leafMask == ulong.MaxValue)
        {
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref valBase, vc), 64).CopyTo(buf);
        }
        else
        {
            buf.Clear();
            ulong rem = leafMask;
            while (rem != 0UL)
            {
                int b = System.Numerics.BitOperations.TrailingZeroCount(rem);
                Unsafe.Add(ref bufRef, (nuint)(uint)b) = Unsafe.Add(ref valBase, vc++);
                rem &= rem - 1UL;
            }
        }

        nuint uz2 = uz + uz;
        nuint uz3 = uz2 + uz;
        nuint dyOff = baseOff;
        for (nuint y = 0; y < 4; y++, dyOff += uy)
        {
            nuint yOff = y << 2;
            Vector128<uint> x0 = Vector128.LoadUnsafe(ref bufRef, yOff);
            Vector128<uint> x1 = Vector128.LoadUnsafe(ref bufRef, 16 + yOff);
            Vector128<uint> x2 = Vector128.LoadUnsafe(ref bufRef, 32 + yOff);
            Vector128<uint> x3 = Vector128.LoadUnsafe(ref bufRef, 48 + yOff);

            Vector128<uint> t0 = Sse2.UnpackLow(x0, x1);
            Vector128<uint> t1 = Sse2.UnpackHigh(x0, x1);
            Vector128<uint> t2 = Sse2.UnpackLow(x2, x3);
            Vector128<uint> t3 = Sse2.UnpackHigh(x2, x3);

            Sse2.UnpackLow(t0.AsUInt64(), t2.AsUInt64()).AsUInt32().StoreUnsafe(ref dstRef, dyOff);
            Sse2.UnpackHigh(t0.AsUInt64(), t2.AsUInt64()).AsUInt32().StoreUnsafe(ref dstRef, dyOff + uz);
            Sse2.UnpackLow(t1.AsUInt64(), t3.AsUInt64()).AsUInt32().StoreUnsafe(ref dstRef, dyOff + uz2);
            Sse2.UnpackHigh(t1.AsUInt64(), t3.AsUInt64()).AsUInt32().StoreUnsafe(ref dstRef, dyOff + uz3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4StridedUnitXUInt32(
        ulong leafMask,
        ref uint valBase,
        nuint vc,
        nuint safeExpandEnd,
        ref uint dstRef,
        nuint baseOff,
        nuint uy,
        nuint uz)
    {
        if (Avx2.IsSupported)
        {
            if (leafMask == ulong.MaxValue)
            {
                // Zero-stack direct AVX2 2-Y-plane 4x4 transpose straight from valBase (MEM-15/SIMD-08)!
                nuint uz2 = uz + uz;
                nuint uz3 = uz2 + uz;
                TransposeStoreUnitX2YAvx2(
                    Vector256.LoadUnsafe(ref valBase, vc + 0),
                    Vector256.LoadUnsafe(ref valBase, vc + 16),
                    Vector256.LoadUnsafe(ref valBase, vc + 32),
                    Vector256.LoadUnsafe(ref valBase, vc + 48),
                    ref dstRef, baseOff, uy, uz, uz2, uz3);
                TransposeStoreUnitX2YAvx2(
                    Vector256.LoadUnsafe(ref valBase, vc + 8),
                    Vector256.LoadUnsafe(ref valBase, vc + 24),
                    Vector256.LoadUnsafe(ref valBase, vc + 40),
                    Vector256.LoadUnsafe(ref valBase, vc + 56),
                    ref dstRef, baseOff + uy + uy, uy, uz, uz2, uz3);
                return;
            }
            if (vc < safeExpandEnd)
            {
                ExpandLeaf4StridedUnitXUInt32PartialAvx2(leafMask, ref valBase, vc, ref dstRef, baseOff, uy, uz);
                return;
            }
        }

        ExpandLeaf4StridedUnitXUInt32Fallback(leafMask, ref valBase, vc, ref dstRef, baseOff, uy, uz);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandLeaf4Strided(
        ref byte dataRef,
        ref T valBase,
        uint nodeIndex,
        ref T dstRef,
        nuint baseOff,
        int sx, int sy, int sz,
        nuint safeExpandEnd)
    {
        ref byte nr = ref Unsafe.Add(ref dataRef, (nuint)Tree64Codec.HeaderSize + (nuint)nodeIndex * Tree64Node.ByteSize);
        ulong leafMask = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref nr, 8));
        nuint vc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nr, 20));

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
    // Big-Endian Fallback
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExpandNodeToDenseBigEndian(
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
            for (int x = sx; x < sx + step; x++)
                for (int y = sy; y < sy + step; y++)
                    for (int z = sz; z < sz + step; z++)
                        destination[DenseVoxel.Index(x, y, z, side, layout)] = val;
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
            ExpandNodeToDenseBigEndian(data, childCursor++, sx, sy, sz, shift - 2,
                Tree64Codec.FullActiveMask, valuesOffset, side, layout, destination);
            children &= children - 1UL;
        }
    }
}
