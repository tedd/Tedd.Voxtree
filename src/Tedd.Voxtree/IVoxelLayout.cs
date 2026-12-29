using System;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

/// <summary>Maps valid block coordinates to a dense index. The default struct must be usable without initialization.</summary>
public interface IVoxelLayout
{
    /// <summary>Returns the unchecked index for coordinates in [0, side), where side is the block side length.</summary>
    int Index(int x, int y, int z, int side);
}

/// <summary>Linear XYZ order, Z fastest.</summary>
public readonly struct LinearXYZ : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (x * side + y) * side + z;
}

/// <summary>Linear XZY order, Y fastest.</summary>
public readonly struct LinearXZY : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (x * side + z) * side + y;
}

/// <summary>Linear YXZ order, Z fastest.</summary>
public readonly struct LinearYXZ : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (y * side + x) * side + z;
}

/// <summary>Linear YZX order, X fastest.</summary>
public readonly struct LinearYZX : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (y * side + z) * side + x;
}

/// <summary>Linear ZXY order, Y fastest.</summary>
public readonly struct LinearZXY : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (z * side + x) * side + y;
}

/// <summary>Linear ZYX order, X fastest.</summary>
public readonly struct LinearZYX : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (z * side + y) * side + x;
}

/// <summary>Morton order with X in the least significant bit.</summary>
public readonly struct MortonLayout : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side) => (int)global::Tedd.MortonEncoding.Encode((uint)x, (uint)y, (uint)z);
}

/// <summary>
/// Brick-tiled 4x4x4 layout matching <see cref="Tree64Node"/> child-slot order:
/// bricks are ordered X/Y/Z-major and each 4x4x4 brick stores 64 contiguous voxels in <c>((lx &lt;&lt; 4) | (ly &lt;&lt; 2) | lz)</c> order.
/// For <c>side &lt; 4</c> (<c>levels &lt;= 1</c>), falls back to linear XYZ order.
/// </summary>
public readonly struct Brick4x4x4Layout : IVoxelLayout
{
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Index(int x, int y, int z, int side)
    {
        if (side < 4)
            return (x * side + y) * side + z;
        int brickSide = side >> 2;
        int brickIdx = ((x >> 2) * brickSide + (y >> 2)) * brickSide + (z >> 2);
        return (brickIdx << 6) | ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
    }
}

// Resolve the layout once for recursive traversal and strided copies.
internal readonly struct LinearStrides
{
    internal readonly int X, Y, Z;

    internal LinearStrides(DenseVoxelLayout layout, int side)
    {
        var plane = side * side;
        (X, Y, Z) = layout switch
        {
            DenseVoxelLayout.LinearXYZ => (plane, side, 1),
            DenseVoxelLayout.LinearXZY => (plane, 1, side),
            DenseVoxelLayout.LinearYXZ => (side, plane, 1),
            DenseVoxelLayout.LinearYZX => (1, plane, side),
            DenseVoxelLayout.LinearZXY => (side, 1, plane),
            DenseVoxelLayout.LinearZYX => (1, side, plane),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Index(int x, int y, int z) => x * X + y * Y + z * Z;

    // Serialized children always use X/Y/Z bits 2/1/0, regardless of buffer order.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ChildOffset(int child, int half) =>
        Index(child >> 2, (child >> 1) & 1, child & 1) * half;
}
