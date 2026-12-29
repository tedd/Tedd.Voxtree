using System;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>
/// Converts full-density volumes from an <see cref="Octree"/>, <see cref="Octree{T}"/>, or dense voxel span
/// into a word-aligned <see cref="Tree64"/> / <see cref="Tree64{T}"/>, either as an owned snapshot or
/// written directly into a caller-owned byte or 32-bit word buffer (such as a mapped Vulkan storage buffer).
/// </summary>
public static class Tree64FullConverter
{
    /// <summary>Converts a <see cref="uint"/> <see cref="Octree"/> into an owned full-density <see cref="Tree64"/>.</summary>
    public static Tree64 Convert(Octree source) => Tree64.FromOctree(source);

    /// <summary>Converts a <see cref="uint"/> <see cref="OctreeSpan"/> into an owned full-density <see cref="Tree64"/>.</summary>
    public static Tree64 Convert(OctreeSpan source) => Tree64.FromOctree(source);

    /// <summary>Converts a generic <see cref="Octree{T}"/> into an owned full-density <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(Octree<T> source) where T : unmanaged => Tree64<T>.FromOctree(source);

    /// <summary>Converts a generic <see cref="OctreeSpan{T}"/> into an owned full-density <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(OctreeSpan<T> source) where T : unmanaged => Tree64<T>.FromOctree(source);

    /// <summary>Converts a dense voxel span into an owned full-density <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(
        ReadOnlySpan<T> values,
        int levels,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
        where T : unmanaged =>
        new(levels, values, layout, minLeafLevel);

    /// <summary>
    /// Converts a <see cref="uint"/> <see cref="Octree"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert(Octree source, Span<byte> destination, out int bytesWritten) =>
        Tree64.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>
    /// Converts a <see cref="uint"/> <see cref="Octree"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert(Octree source, Span<uint> destinationWords, out int wordsWritten) =>
        Tree64.TryFromOctree(source, destinationWords, out wordsWritten);

    /// <summary>
    /// Converts a <see cref="uint"/> <see cref="OctreeSpan"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert(OctreeSpan source, Span<byte> destination, out int bytesWritten) =>
        Tree64.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>
    /// Converts a <see cref="uint"/> <see cref="OctreeSpan"/> directly into a caller-owned 32-bit word buffer.
    /// </summary>
    public static bool TryConvert(OctreeSpan source, Span<uint> destinationWords, out int wordsWritten) =>
        Tree64.TryFromOctree(source, destinationWords, out wordsWritten);

    /// <summary>
    /// Converts a generic <see cref="Octree{T}"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(Octree<T> source, Span<byte> destination, out int bytesWritten)
        where T : unmanaged =>
        Tree64<T>.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>
    /// Converts a generic <see cref="Octree{T}"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert<T>(Octree<T> source, Span<uint> destinationWords, out int wordsWritten)
        where T : unmanaged =>
        Tree64<T>.TryFromOctree(source, destinationWords, out wordsWritten);

    /// <summary>
    /// Converts a generic <see cref="OctreeSpan{T}"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(OctreeSpan<T> source, Span<byte> destination, out int bytesWritten)
        where T : unmanaged =>
        Tree64<T>.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>
    /// Converts a generic <see cref="OctreeSpan{T}"/> directly into a caller-owned 32-bit word buffer.
    /// </summary>
    public static bool TryConvert<T>(OctreeSpan<T> source, Span<uint> destinationWords, out int wordsWritten)
        where T : unmanaged =>
        Tree64<T>.TryFromOctree(source, destinationWords, out wordsWritten);

    /// <summary>
    /// Converts a dense voxel span directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
        where T : unmanaged =>
        Tree64<T>.TryBuild(values, levels, destination, out bytesWritten, layout, minLeafLevel);

    /// <summary>
    /// Converts a dense voxel span directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
        where T : unmanaged =>
        Tree64<T>.TryBuild(values, levels, destinationWords, out wordsWritten, layout, minLeafLevel);
}

/// <summary>
/// Extracts only the exposed surface shell (zeroing occluded interior voxels) from an <see cref="Octree"/>,
/// <see cref="Octree{T}"/>, or dense voxel span into a word-aligned <see cref="Tree64"/> / <see cref="Tree64{T}"/>,
/// either as an owned snapshot or written directly into a caller-owned byte or 32-bit word buffer (such as a mapped Vulkan storage buffer).
/// </summary>
public static class Tree64ShellConverter
{
    /// <summary>Extracts the exposed shell of a <see cref="uint"/> <see cref="Octree"/> into an owned <see cref="Tree64"/>.</summary>
    public static Tree64 Convert(
        Octree source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.FromOctreeShell(source, connectivity);

    /// <summary>Extracts the exposed shell of a <see cref="uint"/> <see cref="OctreeSpan"/> into an owned <see cref="Tree64"/>.</summary>
    public static Tree64 Convert(
        OctreeSpan source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.FromOctreeShell(source, connectivity);

    /// <summary>Extracts the exposed shell of a generic <see cref="Octree{T}"/> into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(
        Octree<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.FromOctreeShell(source, connectivity);

    /// <summary>Extracts the exposed shell of a generic <see cref="OctreeSpan{T}"/> into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(
        OctreeSpan<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.FromOctreeShell(source, connectivity);

    /// <summary>Extracts the exposed shell of a dense voxel span into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> Convert<T>(
        ReadOnlySpan<T> values,
        int levels,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.FromDenseShell(levels, values, layout, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a <see cref="uint"/> <see cref="Octree"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert(
        Octree source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a <see cref="uint"/> <see cref="Octree"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert(
        Octree source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.TryFromOctreeShell(source, destinationWords, out wordsWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a <see cref="uint"/> <see cref="OctreeSpan"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert(
        OctreeSpan source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a <see cref="uint"/> <see cref="OctreeSpan"/> directly into a caller-owned 32-bit word buffer.
    /// </summary>
    public static bool TryConvert(
        OctreeSpan source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64.TryFromOctreeShell(source, destinationWords, out wordsWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a generic <see cref="Octree{T}"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(
        Octree<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a generic <see cref="Octree{T}"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert<T>(
        Octree<T> source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryFromOctreeShell(source, destinationWords, out wordsWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a generic <see cref="OctreeSpan{T}"/> directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(
        OctreeSpan<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a generic <see cref="OctreeSpan{T}"/> directly into a caller-owned 32-bit word buffer.
    /// </summary>
    public static bool TryConvert<T>(
        OctreeSpan<T> source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryFromOctreeShell(source, destinationWords, out wordsWritten, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a dense voxel span directly into caller-owned bytes without allocating a result array.
    /// </summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryBuildShell(values, levels, destination, out bytesWritten, layout, connectivity);

    /// <summary>
    /// Extracts the exposed shell of a dense voxel span directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged =>
        Tree64<T>.TryBuildShell(values, levels, destinationWords, out wordsWritten, layout, connectivity);
}
