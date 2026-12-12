using System;
using System.Runtime.CompilerServices;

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
    LinearZYX = 6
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
    internal static void Validate(DenseVoxelLayout layout)
    {
        if ((uint)layout > (uint)DenseVoxelLayout.LinearZYX)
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
    internal static void ConvertLayout<T>(ReadOnlySpan<T> source, Span<T> destination, int levels,
        DenseVoxelLayout sourceLayout, DenseVoxelLayout destinationLayout) where T : unmanaged
    {
        if (levels == 0)
        {
            destination[0] = source[0];
            return;
        }

        var side = 1 << levels;
        if (sourceLayout != DenseVoxelLayout.Morton && destinationLayout != DenseVoxelLayout.Morton)
        {
            // Walk the output in physical order. Permute the input strides once per block.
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
            var output = 0;
            for (var p = 0; p < side; p++)
            for (var row = 0; row < side; row++)
            {
                var start = p * planeStep + row * rowStep;
                if (step == 1)
                    source.Slice(start, side).CopyTo(destination.Slice(output, side));
                else
                    for (var i = 0; i < side; i++)
                        destination[output + i] = source[start + i * step];
                output += side;
            }
            return;
        }

        var plane = side * side;
        // The eight voxels of an aligned 2x2x2 cube are consecutive in Morton order.
        // Interleave only its origin. Its low three bits select X, Y and Z respectively.
        Span<int> axis = stackalloc int[side / 2];
        for (var i = 0; i < axis.Length; i++)
            axis[i] = (int)global::Tedd.MortonEncoding.Encode((uint)(2 * i), 0u, 0u);

        var toMorton = destinationLayout == DenseVoxelLayout.Morton;
        var linear = toMorton ? sourceLayout : destinationLayout;
        if (linear != DenseVoxelLayout.Linear)
        {
            var strides = new LinearStrides(linear, side);
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            {
                var start = strides.Index(x, y, 0);
                var xy = axis[x >> 1] | (x & 1) | (axis[y >> 1] << 1) | ((y & 1) << 1);
                if (toMorton)
                {
                    for (var z = 0; z < side; z += 2)
                    {
                        var m = xy | (axis[z >> 1] << 2);
                        var i = start + z * strides.Z;
                        destination[m] = source[i];
                        destination[m + 4] = source[i + strides.Z];
                    }
                }
                else
                {
                    for (var z = 0; z < side; z += 2)
                    {
                        var m = xy | (axis[z >> 1] << 2);
                        var i = start + z * strides.Z;
                        destination[i] = source[m];
                        destination[i + strides.Z] = source[m + 4];
                    }
                }
            }
            return;
        }

        for (var x = 0; x < side; x += 2)
        for (var y = 0; y < side; y += 2)
        {
            var xy = axis[x >> 1] | (axis[y >> 1] << 1);
            var start = x * plane + y * side;
            if (sourceLayout == DenseVoxelLayout.Linear)
            {
                var row00 = source.Slice(start, side);
                var row10 = source.Slice(start + plane, side);
                var row01 = source.Slice(start + side, side);
                var row11 = source.Slice(start + plane + side, side);
                for (var z = 0; z < side; z += 2)
                {
                    var cube = destination.Slice(xy | (axis[z >> 1] << 2), 8);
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
                var row00 = destination.Slice(start, side);
                var row10 = destination.Slice(start + plane, side);
                var row01 = destination.Slice(start + side, side);
                var row11 = destination.Slice(start + plane + side, side);
                for (var z = 0; z < side; z += 2)
                {
                    var cube = source.Slice(xy | (axis[z >> 1] << 2), 8);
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
