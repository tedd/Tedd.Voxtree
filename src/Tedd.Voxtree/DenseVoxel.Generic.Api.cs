using System;

namespace Tedd.Voxtree;

/// <summary>Allocation-free indexing and conversion of dense cubic <typeparamref name="T"/> buffers.</summary>
public static class DenseVoxel<T> where T : unmanaged
{
    /// <summary>Calculates a checked dense-block index. The default order is XYZ, with Z fastest.</summary>
    public static int GetIndex(int x, int y, int z, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        DenseVoxel.GetIndex(x, y, z, levels, layout);

    /// <summary>Calculates a checked dense-block index using a statically selected layout.</summary>
    public static int GetIndex<TLayout>(int x, int y, int z, int levels) where TLayout : struct, IVoxelLayout =>
        DenseVoxel.GetIndex<TLayout>(x, y, z, levels);

    /// <summary>Converts one channel between dense layouts into caller storage.</summary>
    public static void Convert(ReadOnlySpan<T> source, Span<T> destination, int levels,
        DenseVoxelLayout sourceLayout, DenseVoxelLayout destinationLayout) =>
        DenseVoxelGenericExtensions.Convert(source, destination, levels, sourceLayout, destinationLayout);
}
