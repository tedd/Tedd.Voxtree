using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

/// <summary>The order of voxels within each dense channel.</summary>
public enum DenseVoxelLayout
{
    /// <summary>X/Y/Z-major: (x * side + y) * side + z.</summary>
    Linear = 0,
    /// <summary>Tedd.MortonEncoding.Encode(x, y, z): X occupies the least significant interleaved bits.</summary>
    Morton = 1,
    /// <summary>Alias for Linear, Z fastest.</summary>
    LinearXYZ = Linear,
    /// <summary>Linear XZY order, Y fastest.</summary>
    LinearXZY = 2,
    /// <summary>Linear YXZ order, Z fastest.</summary>
    LinearYXZ = 3,
    /// <summary>Linear YZX order, X fastest.</summary>
    LinearYZX = 4,
    /// <summary>Linear ZXY order, Y fastest.</summary>
    LinearZXY = 5,
    /// <summary>Linear ZYX order, X fastest.</summary>
    LinearZYX = 6,
    /// <summary>
    /// Tree64-native 4x4x4 brick-tiled order: bricks in X/Y/Z-major order, each storing 64 contiguous voxels in
    /// <c>((lx &lt;&lt; 4) | (ly &lt;&lt; 2) | lz)</c> order (zero-transpose SIMD <see cref="Tree64{T}"/> builds and decodes).
    /// </summary>
    Brick4x4x4 = 7
}

/// <summary>A mutable, allocation-free view over channel-major dense cubic data.</summary>
/// <remarks>All channels use the same layout. Caller storage remains exclusive while editing.</remarks>
public ref struct DenseVoxelBlockSpan
{
    private readonly Span<uint> _values;
    /// <summary>Creates a view over exactly channelCount * side cubed values.</summary>
    public DenseVoxelBlockSpan(Span<uint> values, int levels, int channelCount = 1, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        OctreeCodec.ValidateLevels(levels);
        DenseVoxel.Validate(layout);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        if (values.Length != checked(OctreeCodec.GetVoxelCount(levels) * channelCount))
            throw new ArgumentException("Storage must exactly match the block and channel count.", nameof(values));
        _values = values; Levels = levels; ChannelCount = channelCount; Layout = layout;
    }
    /// <summary>The block depth.</summary>
    public readonly int Levels { get; }
    /// <summary>The block side length.</summary>
    public readonly int SideLength => 1 << Levels;
    /// <summary>The number of independent channels.</summary>
    public readonly int ChannelCount { get; }
    /// <summary>The dense order used by every channel.</summary>
    public readonly DenseVoxelLayout Layout { get; }
    /// <summary>Reads or writes one channel's voxel.</summary>
    public uint this[int channel, int x, int y, int z]
    {
        readonly get => GetChannelSpan(channel)[DenseVoxel.CheckedIndex(x, y, z, SideLength, Layout)];
        set => GetChannelSpan(channel)[DenseVoxel.CheckedIndex(x, y, z, SideLength, Layout)] = value;
    }
    /// <summary>Obtains one channel's contiguous dense slice for bulk editing.</summary>
    public readonly Span<uint> GetChannelSpan(int channel)
    {
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
        var count = OctreeCodec.GetVoxelCount(Levels);
        return _values.Slice(channel * count, count);
    }
}

/// <summary>Allocation-free indexing and conversion of dense cubic voxel buffers.</summary>
public static class DenseVoxel
{
    // Precomputed 256-entry 3D Morton X-axis table for aligned 2x2x2 cube origins (1 KiB, L1-resident; covers levels 1..9).
    private static readonly int[] s_mortonAxis2 = CreateMortonAxis2Table();

    private static int[] CreateMortonAxis2Table()
    {
        var table = new int[256];
        for (int i = 0; i < 256; i++)
            table[i] = (int)global::Tedd.MortonEncoding.Encode((uint)(2 * i), 0u, 0u);
        return table;
    }

    internal static void Validate(DenseVoxelLayout layout)
    {
        if ((uint)layout > (uint)DenseVoxelLayout.Brick4x4x4)
            throw new ArgumentOutOfRangeException(nameof(layout));
    }
    /// <summary>Calculates a checked dense-block index. The default order is XYZ, with Z fastest.</summary>
    public static int GetIndex(int x, int y, int z, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        OctreeCodec.ValidateLevels(levels);
        return CheckedIndex(x, y, z, 1 << levels, layout);
    }

    /// <summary>Calculates a checked dense-block index using a statically selected layout.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetIndex<TLayout>(int x, int y, int z, int levels) where TLayout : struct, IVoxelLayout
    {
        OctreeCodec.ValidateLevels(levels);
        var side = 1 << levels;
        ValidateCoordinates(x, y, z, side);
        return default(TLayout).Index(x, y, z, side);
    }

    // Constructed views/editors have already validated depth and layout. The side
    // is a power of two, so OR combines all three coordinate bounds checks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateCoordinates(int x, int y, int z, int side)
    {
        if ((uint)(x | y | z) >= (uint)side)
            throw new ArgumentOutOfRangeException(nameof(x));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CheckedIndex(int x, int y, int z, int side, DenseVoxelLayout layout)
    {
        ValidateCoordinates(x, y, z, side);
        return Index(x, y, z, side, layout);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Index(int x, int y, int z, int side, DenseVoxelLayout layout) =>
        layout switch
        {
            DenseVoxelLayout.LinearXYZ => default(LinearXYZ).Index(x, y, z, side),
            DenseVoxelLayout.LinearXZY => default(LinearXZY).Index(x, y, z, side),
            DenseVoxelLayout.LinearYXZ => default(LinearYXZ).Index(x, y, z, side),
            DenseVoxelLayout.LinearYZX => default(LinearYZX).Index(x, y, z, side),
            DenseVoxelLayout.LinearZXY => default(LinearZXY).Index(x, y, z, side),
            DenseVoxelLayout.LinearZYX => default(LinearZYX).Index(x, y, z, side),
            DenseVoxelLayout.Morton => default(MortonLayout).Index(x, y, z, side),
            DenseVoxelLayout.Brick4x4x4 => default(Brick4x4x4Layout).Index(x, y, z, side),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };

    /// <summary>Converts one channel between dense layouts into caller storage.</summary>
    /// <remarks>Different layouts cannot overlap. Equal layouts permit overlap, like Span.CopyTo.</remarks>
    public static void Convert(ReadOnlySpan<uint> source, Span<uint> destination, int levels,
        DenseVoxelLayout sourceLayout, DenseVoxelLayout destinationLayout)
    {
        OctreeCodec.ValidateLevels(levels); Validate(sourceLayout); Validate(destinationLayout);
        var count = OctreeCodec.GetVoxelCount(levels);
        if (source.Length != count || destination.Length < count) throw new ArgumentException("Incorrect buffer capacity.");
        destination = destination[..count];
        if (sourceLayout == destinationLayout) { source.CopyTo(destination); return; }
        if (source.Overlaps(destination)) throw new ArgumentException("Layout conversion buffers must not overlap.");
        ConvertLayout(source, destination, levels, sourceLayout, destinationLayout);
    }

    // Both spans are validated, disjoint, and have different layouts.
    internal static unsafe void ConvertLayout<T>(ReadOnlySpan<T> source, Span<T> destination, int levels,
        DenseVoxelLayout sourceLayout, DenseVoxelLayout destinationLayout) where T : unmanaged
    {
        if (levels == 0)
        {
            destination[0] = source[0];
            return;
        }

        var side = 1 << levels;
        if (sourceLayout == DenseVoxelLayout.Brick4x4x4 || destinationLayout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
            {
                var effSrc = sourceLayout == DenseVoxelLayout.Brick4x4x4 ? DenseVoxelLayout.Linear : sourceLayout;
                var effDst = destinationLayout == DenseVoxelLayout.Brick4x4x4 ? DenseVoxelLayout.Linear : destinationLayout;
                if (effSrc == effDst) { source.CopyTo(destination); return; }
                ConvertLayout(source, destination, levels, effSrc, effDst);
                return;
            }
            ConvertBrick4x4x4Layout(source, destination, levels, side, sourceLayout, destinationLayout);
            return;
        }

        if (sourceLayout != DenseVoxelLayout.Morton && destinationLayout != DenseVoxelLayout.Morton)
        {
            var input = new LinearStrides(sourceLayout, side);
            var (planeStep, rowStep, step) = destinationLayout switch
            {
                DenseVoxelLayout.LinearXYZ => (input.X, input.Y, input.Z),
                DenseVoxelLayout.LinearXZY => (input.X, input.Z, input.Y),
                DenseVoxelLayout.LinearYXZ => (input.Y, input.X, input.Z),
                DenseVoxelLayout.LinearYZX => (input.Y, input.Z, input.X),
                DenseVoxelLayout.LinearZXY => (input.Z, input.X, input.Y),
                DenseVoxelLayout.LinearZYX => (input.Z, input.Y, input.X),
                _ => throw new ArgumentOutOfRangeException(nameof(destinationLayout))
            };

            fixed (T* srcPtr = source)
            fixed (T* dstPtr = destination)
            {
                int dop = levels >= 6
                    ? VoxelWorkScheduler.ComputeTargetConcurrency(side, VoxelWorkProfile.BandwidthBound)
                    : 1;
                if (dop > 1)
                {
                    var state = new LinearConvertState<T>(srcPtr, dstPtr, side, planeStep, rowStep, step, dop);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, &LinearConvertWorker<T>, null, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, w => LinearConvertWorker<T>(null, addr, w));
#endif
                    return;
                }
                ConvertLinearSlice(srcPtr, dstPtr, side, planeStep, rowStep, step, 0, side);
            }
            return;
        }

        // The eight voxels of an aligned 2x2x2 cube are consecutive in Morton order.
        // Interleave only its origin using the static L1-resident Morton table (ALG-08).
        int halfSide = side >> 1;
        var toMorton = destinationLayout == DenseVoxelLayout.Morton;
        var linear = toMorton ? sourceLayout : destinationLayout;

        fixed (int* axis = s_mortonAxis2)
        fixed (T* srcPtr = source)
        fixed (T* dstPtr = destination)
        {
            if (linear != DenseVoxelLayout.Linear)
            {
                var strides = new LinearStrides(linear, side);
                int dop = levels >= 6
                    ? VoxelWorkScheduler.ComputeTargetConcurrency(side, VoxelWorkProfile.BandwidthBound)
                    : 1;
                if (dop > 1)
                {
                    var state = new GeneralMortonState<T>(srcPtr, dstPtr, axis, side, strides, toMorton, dop);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, &GeneralMortonWorker<T>, null, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, w => GeneralMortonWorker<T>(null, addr, w));
#endif
                    return;
                }
                ConvertGeneralMortonSlice(srcPtr, dstPtr, axis, side, in strides, toMorton, 0, side);
                return;
            }

            int mortonDop = levels >= 6
                ? VoxelWorkScheduler.ComputeTargetConcurrency(halfSide, VoxelWorkProfile.BandwidthBound)
                : 1;
            if (mortonDop > 1)
            {
                var state = new LinearXyzMortonState<T>(srcPtr, dstPtr, axis, side, toMorton, mortonDop);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(mortonDop, VoxelWorkProfile.BandwidthBound, &LinearXyzMortonWorker<T>, null, (nint)(&state));
#else
                nint addr = (nint)(&state);
                VoxelWorkScheduler.Execute(mortonDop, VoxelWorkProfile.BandwidthBound, w => LinearXyzMortonWorker<T>(null, addr, w));
#endif
                return;
            }
            ConvertLinearXyzMortonSlice(srcPtr, dstPtr, axis, side, toMorton, 0, halfSide);
        }
    }

    private readonly unsafe struct LinearConvertState<T> where T : unmanaged
    {
        public readonly T* Src;
        public readonly T* Dst;
        public readonly int Side, PlaneStep, RowStep, Step, Workers;
        public LinearConvertState(T* src, T* dst, int side, int planeStep, int rowStep, int step, int workers)
        {
            Src = src; Dst = dst; Side = side; PlaneStep = planeStep; RowStep = rowStep; Step = step; Workers = workers;
        }
    }

    private static unsafe void LinearConvertWorker<T>(object? _, nint statePtr, int workerIdx) where T : unmanaged
    {
        ref readonly var s = ref Unsafe.AsRef<LinearConvertState<T>>((void*)statePtr);
        int start = (workerIdx * s.Side) / s.Workers;
        int end = ((workerIdx + 1) * s.Side) / s.Workers;
        if (start < end)
            ConvertLinearSlice(s.Src, s.Dst, s.Side, s.PlaneStep, s.RowStep, s.Step, start, end);
    }

    private static unsafe void ConvertLinearSlice<T>(T* src, T* dst, int side, int planeStep, int rowStep, int step,
        int sliceStart, int sliceEnd) where T : unmanaged
    {
        int plane = side * side;
        if (step == 1)
        {
            long rowBytes = (long)side * sizeof(T);
            for (int p = sliceStart; p < sliceEnd; p++)
            {
                T* dstPlane = dst + (long)p * plane;
                T* srcPlane = src + (long)p * planeStep;
                for (int row = 0; row < side; row++)
                    Buffer.MemoryCopy(srcPlane + (long)row * rowStep, dstPlane + (long)row * side, rowBytes, rowBytes);
            }
            return;
        }

        if (rowStep == 1)
        {
            // Within each plane p, transpose contiguous src[i * step + row] -> dst[row * side + i] in 8x8 tiles (MEM-11, SIMD-08).
            for (int p = sliceStart; p < sliceEnd; p++)
            {
                T* srcPlane = src + (long)p * planeStep;
                T* dstPlane = dst + (long)p * plane;
#if NET10_0_OR_GREATER
                if (typeof(T) == typeof(uint) && Avx2.IsSupported && side >= 8)
                {
                    Transpose2DUInt32Avx2((uint*)srcPlane, (uint*)dstPlane, side, step, side);
                    continue;
                }
#endif
                Transpose2DTiled(srcPlane, dstPlane, side, step, side);
            }
            return;
        }

        // planeStep == 1: slice over row in [sliceStart..sliceEnd), transpose (p, i) tiles.
        for (int row = sliceStart; row < sliceEnd; row++)
        {
            T* srcRow = src + (long)row * rowStep;
            T* dstRow = dst + (long)row * side;
#if NET10_0_OR_GREATER
            if (typeof(T) == typeof(uint) && Avx2.IsSupported && side >= 8)
            {
                Transpose2DUInt32Avx2((uint*)srcRow, (uint*)dstRow, side, step, plane);
                continue;
            }
#endif
            Transpose2DTiled(srcRow, dstRow, side, step, plane);
        }
    }

#if NET10_0_OR_GREATER
    private static unsafe void Transpose2DUInt32Avx2(uint* src, uint* dst, int side, int srcStride, int dstStride)
    {
        for (int r = 0; r < side; r += 8)
        {
            for (int c = 0; c < side; c += 8)
            {
                uint* s = src + (long)c * srcStride + r;
                var r0 = Avx.LoadVector256(s);
                var r1 = Avx.LoadVector256(s + srcStride);
                var r2 = Avx.LoadVector256(s + (long)srcStride * 2);
                var r3 = Avx.LoadVector256(s + (long)srcStride * 3);
                var r4 = Avx.LoadVector256(s + (long)srcStride * 4);
                var r5 = Avx.LoadVector256(s + (long)srcStride * 5);
                var r6 = Avx.LoadVector256(s + (long)srcStride * 6);
                var r7 = Avx.LoadVector256(s + (long)srcStride * 7);

                var t0 = Avx2.UnpackLow(r0, r1);
                var t1 = Avx2.UnpackHigh(r0, r1);
                var t2 = Avx2.UnpackLow(r2, r3);
                var t3 = Avx2.UnpackHigh(r2, r3);
                var t4 = Avx2.UnpackLow(r4, r5);
                var t5 = Avx2.UnpackHigh(r4, r5);
                var t6 = Avx2.UnpackLow(r6, r7);
                var t7 = Avx2.UnpackHigh(r6, r7);

                var s0 = Avx2.UnpackLow(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
                var s1 = Avx2.UnpackHigh(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
                var s2 = Avx2.UnpackLow(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();
                var s3 = Avx2.UnpackHigh(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();
                var s4 = Avx2.UnpackLow(t4.AsUInt64(), t6.AsUInt64()).AsUInt32();
                var s5 = Avx2.UnpackHigh(t4.AsUInt64(), t6.AsUInt64()).AsUInt32();
                var s6 = Avx2.UnpackLow(t5.AsUInt64(), t7.AsUInt64()).AsUInt32();
                var s7 = Avx2.UnpackHigh(t5.AsUInt64(), t7.AsUInt64()).AsUInt32();

                uint* d = dst + (long)r * dstStride + c;
                Avx.Store(d, Avx2.Permute2x128(s0, s4, 0x20));
                Avx.Store(d + dstStride, Avx2.Permute2x128(s1, s5, 0x20));
                Avx.Store(d + (long)dstStride * 2, Avx2.Permute2x128(s2, s6, 0x20));
                Avx.Store(d + (long)dstStride * 3, Avx2.Permute2x128(s3, s7, 0x20));
                Avx.Store(d + (long)dstStride * 4, Avx2.Permute2x128(s0, s4, 0x31));
                Avx.Store(d + (long)dstStride * 5, Avx2.Permute2x128(s1, s5, 0x31));
                Avx.Store(d + (long)dstStride * 6, Avx2.Permute2x128(s2, s6, 0x31));
                Avx.Store(d + (long)dstStride * 7, Avx2.Permute2x128(s3, s7, 0x31));
            }
        }
    }
#endif

    private static unsafe void Transpose2DTiled<T>(T* src, T* dst, int side, int srcStride, int dstStride) where T : unmanaged
    {
        const int Tile = 8;
        for (int r0 = 0; r0 < side; r0 += Tile)
        {
            int rEnd = Math.Min(r0 + Tile, side);
            for (int c0 = 0; c0 < side; c0 += Tile)
            {
                int cEnd = Math.Min(c0 + Tile, side);
                for (int r = r0; r < rEnd; r++)
                {
                    T* dstRow = dst + (long)r * dstStride;
                    for (int c = c0; c < cEnd; c++)
                        dstRow[c] = src[(long)c * srcStride + r];
                }
            }
        }
    }

    private readonly unsafe struct GeneralMortonState<T> where T : unmanaged
    {
        public readonly T* Src;
        public readonly T* Dst;
        public readonly int* Axis;
        public readonly int Side;
        public readonly LinearStrides Strides;
        public readonly bool ToMorton;
        public readonly int Workers;

        public GeneralMortonState(T* src, T* dst, int* axis, int side, LinearStrides strides, bool toMorton, int workers)
        {
            Src = src; Dst = dst; Axis = axis; Side = side; Strides = strides; ToMorton = toMorton; Workers = workers;
        }
    }

    private static unsafe void GeneralMortonWorker<T>(object? _, nint statePtr, int workerIdx) where T : unmanaged
    {
        ref readonly var s = ref Unsafe.AsRef<GeneralMortonState<T>>((void*)statePtr);
        int start = (workerIdx * s.Side) / s.Workers;
        int end = ((workerIdx + 1) * s.Side) / s.Workers;
        if (start < end)
            ConvertGeneralMortonSlice(s.Src, s.Dst, s.Axis, s.Side, in s.Strides, s.ToMorton, start, end);
    }

    private static unsafe void ConvertGeneralMortonSlice<T>(T* src, T* dst, int* axis, int side,
        in LinearStrides strides, bool toMorton, int xStart, int xEnd) where T : unmanaged
    {
        int sz = strides.Z;
        for (int x = xStart; x < xEnd; x++)
        {
            int ax = axis[x >> 1] | (x & 1);
            for (int y = 0; y < side; y++)
            {
                int start = strides.Index(x, y, 0);
                int xy = ax | (axis[y >> 1] << 1) | ((y & 1) << 1);
                if (toMorton)
                {
                    for (int z = 0; z < side; z += 2)
                    {
                        int m = xy | (axis[z >> 1] << 2);
                        int i = start + z * sz;
                        dst[m] = src[i];
                        dst[m + 4] = src[i + sz];
                    }
                }
                else
                {
                    for (int z = 0; z < side; z += 2)
                    {
                        int m = xy | (axis[z >> 1] << 2);
                        int i = start + z * sz;
                        dst[i] = src[m];
                        dst[i + sz] = src[m + 4];
                    }
                }
            }
        }
    }

    private readonly unsafe struct LinearXyzMortonState<T> where T : unmanaged
    {
        public readonly T* Src;
        public readonly T* Dst;
        public readonly int* Axis;
        public readonly int Side;
        public readonly bool ToMorton;
        public readonly int Workers;

        public LinearXyzMortonState(T* src, T* dst, int* axis, int side, bool toMorton, int workers)
        {
            Src = src; Dst = dst; Axis = axis; Side = side; ToMorton = toMorton; Workers = workers;
        }
    }

    private static unsafe void LinearXyzMortonWorker<T>(object? _, nint statePtr, int workerIdx) where T : unmanaged
    {
        ref readonly var s = ref Unsafe.AsRef<LinearXyzMortonState<T>>((void*)statePtr);
        int halfSide = s.Side >> 1;
        int start = (workerIdx * halfSide) / s.Workers;
        int end = ((workerIdx + 1) * halfSide) / s.Workers;
        if (start < end)
            ConvertLinearXyzMortonSlice(s.Src, s.Dst, s.Axis, s.Side, s.ToMorton, start, end);
    }

    private static unsafe void ConvertLinearXyzMortonSlice<T>(T* src, T* dst, int* axis, int side,
        bool toMorton, int xPairStart, int xPairEnd) where T : unmanaged
    {
        int plane = side * side;
#if NET10_0_OR_GREATER
        if (typeof(T) == typeof(uint) && Avx2.IsSupported && side >= 8)
        {
            uint* sPtr = (uint*)src;
            uint* dPtr = (uint*)dst;
            if (toMorton)
            {
                for (int xp = xPairStart; xp < xPairEnd; xp++)
                {
                    int x = xp << 1;
                    int ax = axis[xp];
                    int xOff = x * plane;
                    for (int y = 0; y < side; y += 2)
                    {
                        int xy = ax | (axis[y >> 1] << 1);
                        int start = xOff + y * side;
                        uint* row00 = sPtr + start;
                        uint* row10 = row00 + plane;
                        uint* row01 = row00 + side;
                        uint* row11 = row10 + side;
                        for (int z = 0; z < side; z += 8)
                        {
                            var a = Avx.LoadVector256(row00 + z);
                            var b = Avx.LoadVector256(row10 + z);
                            var c = Avx.LoadVector256(row01 + z);
                            var d = Avx.LoadVector256(row11 + z);

                            var abLo = Avx2.UnpackLow(a, b);
                            var abHi = Avx2.UnpackHigh(a, b);
                            var cdLo = Avx2.UnpackLow(c, d);
                            var cdHi = Avx2.UnpackHigh(c, d);

                            var m02 = Avx2.UnpackLow(abLo.AsUInt64(), cdLo.AsUInt64()).AsUInt32();
                            var m13 = Avx2.UnpackHigh(abLo.AsUInt64(), cdLo.AsUInt64()).AsUInt32();
                            var m46 = Avx2.UnpackLow(abHi.AsUInt64(), cdHi.AsUInt64()).AsUInt32();
                            var m57 = Avx2.UnpackHigh(abHi.AsUInt64(), cdHi.AsUInt64()).AsUInt32();

                            int zp = z >> 1;
                            Avx.Store(dPtr + (xy | (axis[zp] << 2)), Avx2.Permute2x128(m02, m13, 0x20));
                            Avx.Store(dPtr + (xy | (axis[zp + 1] << 2)), Avx2.Permute2x128(m46, m57, 0x20));
                            Avx.Store(dPtr + (xy | (axis[zp + 2] << 2)), Avx2.Permute2x128(m02, m13, 0x31));
                            Avx.Store(dPtr + (xy | (axis[zp + 3] << 2)), Avx2.Permute2x128(m46, m57, 0x31));
                        }
                    }
                }
            }
            else
            {
                for (int xp = xPairStart; xp < xPairEnd; xp++)
                {
                    int x = xp << 1;
                    int ax = axis[xp];
                    int xOff = x * plane;
                    for (int y = 0; y < side; y += 2)
                    {
                        int xy = ax | (axis[y >> 1] << 1);
                        int start = xOff + y * side;
                        uint* row00 = dPtr + start;
                        uint* row10 = row00 + plane;
                        uint* row01 = row00 + side;
                        uint* row11 = row10 + side;
                        for (int z = 0; z < side; z += 8)
                        {
                            int zp = z >> 1;
                            var c0 = Avx.LoadVector256(sPtr + (xy | (axis[zp] << 2)));
                            var c1 = Avx.LoadVector256(sPtr + (xy | (axis[zp + 1] << 2)));
                            var c2 = Avx.LoadVector256(sPtr + (xy | (axis[zp + 2] << 2)));
                            var c3 = Avx.LoadVector256(sPtr + (xy | (axis[zp + 3] << 2)));

                            var p0 = Avx2.Permute2x128(c0, c2, 0x20);
                            var p1 = Avx2.Permute2x128(c0, c2, 0x31);
                            var p2 = Avx2.Permute2x128(c1, c3, 0x20);
                            var p3 = Avx2.Permute2x128(c1, c3, 0x31);

                            var u0 = Avx2.UnpackLow(p0, p1);
                            var u1 = Avx2.UnpackHigh(p0, p1);
                            var u2 = Avx2.UnpackLow(p2, p3);
                            var u3 = Avx2.UnpackHigh(p2, p3);

                            Avx.Store(row00 + z, Avx2.UnpackLow(u0.AsUInt64(), u2.AsUInt64()).AsUInt32());
                            Avx.Store(row10 + z, Avx2.UnpackHigh(u0.AsUInt64(), u2.AsUInt64()).AsUInt32());
                            Avx.Store(row01 + z, Avx2.UnpackLow(u1.AsUInt64(), u3.AsUInt64()).AsUInt32());
                            Avx.Store(row11 + z, Avx2.UnpackHigh(u1.AsUInt64(), u3.AsUInt64()).AsUInt32());
                        }
                    }
                }
            }
            return;
        }
#endif
        for (int xp = xPairStart; xp < xPairEnd; xp++)
        {
            int x = xp << 1;
            int ax = axis[xp];
            int xOff = x * plane;
            for (int y = 0; y < side; y += 2)
            {
                int xy = ax | (axis[y >> 1] << 1);
                int start = xOff + y * side;
                if (toMorton)
                {
                    T* row00 = src + start;
                    T* row10 = row00 + plane;
                    T* row01 = row00 + side;
                    T* row11 = row10 + side;
                    for (int z = 0; z < side; z += 2)
                    {
                        T* cube = dst + (xy | (axis[z >> 1] << 2));
                        cube[0] = row00[z];
                        cube[1] = row10[z];
                        cube[2] = row01[z];
                        cube[3] = row11[z];
                        cube[4] = row00[z + 1];
                        cube[5] = row10[z + 1];
                        cube[6] = row01[z + 1];
                        cube[7] = row11[z + 1];
                    }
                }
                else
                {
                    T* row00 = dst + start;
                    T* row10 = row00 + plane;
                    T* row01 = row00 + side;
                    T* row11 = row10 + side;
                    for (int z = 0; z < side; z += 2)
                    {
                        T* cube = src + (xy | (axis[z >> 1] << 2));
                        row00[z] = cube[0];
                        row10[z] = cube[1];
                        row01[z] = cube[2];
                        row11[z] = cube[3];
                        row00[z + 1] = cube[4];
                        row10[z + 1] = cube[5];
                        row01[z + 1] = cube[6];
                        row11[z + 1] = cube[7];
                    }
                }
            }
        }
    }

    private readonly unsafe struct BrickLinearConvertState<T> where T : unmanaged
    {
        public readonly T* Src;
        public readonly T* Dst;
        public readonly int Side, BrickSide, Plane, Workers;
        public readonly bool ToBrick;

        public BrickLinearConvertState(T* src, T* dst, int side, int brickSide, bool toBrick, int workers)
        {
            Src = src; Dst = dst; Side = side; BrickSide = brickSide; Plane = side * side; ToBrick = toBrick; Workers = workers;
        }
    }

    private static unsafe void BrickLinearConvertWorker<T>(object? _, nint statePtr, int workerIdx) where T : unmanaged
    {
        ref readonly var s = ref Unsafe.AsRef<BrickLinearConvertState<T>>((void*)statePtr);
        int start = (workerIdx * s.BrickSide) / s.Workers;
        int end = ((workerIdx + 1) * s.BrickSide) / s.Workers;
        if (start < end)
            ConvertBrickLinearSlice(s.Src, s.Dst, s.Side, s.BrickSide, s.Plane, s.ToBrick, start, end);
    }

    private static unsafe void ConvertBrickLinearSlice<T>(
        T* src, T* dst, int side, int brickSide, int plane, bool toBrick, int bxStart, int bxEnd) where T : unmanaged
    {
        int brickPlane = brickSide * brickSide;
        for (int bx = bxStart; bx < bxEnd; bx++)
        {
            int xBase = bx << 2;
            int bxOff = bx * brickPlane;
            for (int by = 0; by < brickSide; by++)
            {
                int yBase = by << 2;
                int bxyOff = bxOff + by * brickSide;
                for (int bz = 0; bz < brickSide; bz++)
                {
                    int zBase = bz << 2;
                    T* brick = (toBrick ? dst : src) + ((long)(bxyOff + bz) << 6);
                    T* lin = (toBrick ? src : dst) + (long)(xBase * plane + yBase * side + zBase);
                    if (toBrick)
                    {
                        for (int lx = 0; lx < 4; lx++)
                        {
                            T* linX = lin + lx * plane;
                            T* bX = brick + (lx << 4);
                            for (int ly = 0; ly < 4; ly++)
                            {
                                T* sRow = linX + ly * side;
                                T* dRow = bX + (ly << 2);
                                dRow[0] = sRow[0]; dRow[1] = sRow[1]; dRow[2] = sRow[2]; dRow[3] = sRow[3];
                            }
                        }
                    }
                    else
                    {
                        for (int lx = 0; lx < 4; lx++)
                        {
                            T* linX = lin + lx * plane;
                            T* bX = brick + (lx << 4);
                            for (int ly = 0; ly < 4; ly++)
                            {
                                T* sRow = bX + (ly << 2);
                                T* dRow = linX + ly * side;
                                dRow[0] = sRow[0]; dRow[1] = sRow[1]; dRow[2] = sRow[2]; dRow[3] = sRow[3];
                            }
                        }
                    }
                }
            }
        }
    }

    private static unsafe void ConvertBrick4x4x4Layout<T>(
        ReadOnlySpan<T> source, Span<T> destination, int levels, int side,
        DenseVoxelLayout sourceLayout, DenseVoxelLayout destinationLayout) where T : unmanaged
    {
        bool toBrick = destinationLayout == DenseVoxelLayout.Brick4x4x4;
        DenseVoxelLayout other = toBrick ? sourceLayout : destinationLayout;
        int brickSide = side >> 2;

        if (other == DenseVoxelLayout.Linear)
        {
            fixed (T* srcPtr = source)
            fixed (T* dstPtr = destination)
            {
                int dop = levels >= 6
                    ? VoxelWorkScheduler.ComputeTargetConcurrency(brickSide, VoxelWorkProfile.BandwidthBound)
                    : 1;
                if (dop > 1)
                {
                    var state = new BrickLinearConvertState<T>(srcPtr, dstPtr, side, brickSide, toBrick, dop);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, &BrickLinearConvertWorker<T>, null, (nint)(&state));
#else
                    nint addr = (nint)(&state);
                    VoxelWorkScheduler.Execute(dop, VoxelWorkProfile.BandwidthBound, w => BrickLinearConvertWorker<T>(null, addr, w));
#endif
                    return;
                }
                ConvertBrickLinearSlice(srcPtr, dstPtr, side, brickSide, side * side, toBrick, 0, brickSide);
            }
            return;
        }

        int brickPlane = brickSide * brickSide;
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        ref T dstRef = ref MemoryMarshal.GetReference(destination);
        for (int bx = 0; bx < brickSide; bx++)
        {
            int xBase = bx << 2;
            int bxOff = bx * brickPlane;
            for (int by = 0; by < brickSide; by++)
            {
                int yBase = by << 2;
                int bxyOff = bxOff + by * brickSide;
                for (int bz = 0; bz < brickSide; bz++)
                {
                    int zBase = bz << 2;
                    int brickBase = (bxyOff + bz) << 6;
                    int slot = 0;
                    for (int lx = 0; lx < 4; lx++)
                    for (int ly = 0; ly < 4; ly++)
                    for (int lz = 0; lz < 4; lz++, slot++)
                    {
                        int otherIdx = Index(xBase + lx, yBase + ly, zBase + lz, side, other);
                        if (toBrick)
                            Unsafe.Add(ref dstRef, (nuint)(uint)(brickBase + slot)) = Unsafe.Add(ref srcRef, (nuint)(uint)otherIdx);
                        else
                            Unsafe.Add(ref dstRef, (nuint)(uint)otherIdx) = Unsafe.Add(ref srcRef, (nuint)(uint)(brickBase + slot));
                    }
                }
            }
        }
    }
}
