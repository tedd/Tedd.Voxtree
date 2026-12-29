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

    /// <summary>Converts an <see cref="Octree"/> into an owned <see cref="Tree64"/> with explicit execution options.</summary>
    public static Tree64 Convert(Octree source, Tree64BuildOptions options)
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return Tree64.FromOctree(source);
    }

    /// <summary>Converts a generic <see cref="Octree{T}"/> into an owned <see cref="Tree64{T}"/> with explicit execution options.</summary>
    public static Tree64<T> Convert<T>(Octree<T> source, Tree64BuildOptions options) where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return Tree64<T>.FromOctree(source);
    }

    /// <summary>Converts a dense voxel span into an owned <see cref="Tree64{T}"/> with explicit execution options.</summary>
    public static Tree64<T> Convert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Tree64BuildOptions options,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return new(levels, values, layout, minLeafLevel);
    }

    /// <summary>
    /// Converts a <see cref="uint"/> <see cref="Octree"/> directly into caller-owned bytes using a reusable
    /// <see cref="Tree64ConverterScratch{T}"/> workspace and explicit execution options (zero steady-state pool traffic).
    /// </summary>
    public static bool TryConvert(
        Octree source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<uint>? scratch,
        Tree64BuildOptions options = default)
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<uint>.ScopeScratch(scratch);
        return Tree64.TryFromOctree(source, destination, out bytesWritten);
    }

    /// <summary>
    /// Converts a generic <see cref="Octree{T}"/> directly into caller-owned bytes using a reusable
    /// <see cref="Tree64ConverterScratch{T}"/> workspace and explicit execution options.
    /// </summary>
    public static bool TryConvert<T>(
        Octree<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<T>? scratch,
        Tree64BuildOptions options = default)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<T>.ScopeScratch(scratch);
        return Tree64<T>.TryFromOctree(source, destination, out bytesWritten);
    }

    /// <summary>
    /// Converts a dense voxel span directly into caller-owned bytes using a reusable
    /// <see cref="Tree64ConverterScratch{T}"/> workspace and explicit execution options.
    /// </summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<T>? scratch,
        Tree64BuildOptions options = default,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<T>.ScopeScratch(scratch);
        return Tree64<T>.TryBuild(values, levels, destination, out bytesWritten, layout, minLeafLevel);
    }

    /// <summary>
    /// Converts a batch of <see cref="Octree"/> chunks in a single outer-parallel pass (1 chunk per physical core,
    /// eliminating inner-chunk thread barriers and cross-CCD cache traffic).
    /// </summary>
    public static Tree64[] ConvertBatch(ReadOnlySpan<Octree> sources, Tree64BuildOptions options = default)
    {
        var results = new Tree64[sources.Length];
        ConvertBatch(sources, results, options);
        return results;
    }

    /// <summary>Converts a batch of <see cref="Octree"/> chunks into <paramref name="destination"/> in a single outer-parallel pass.</summary>
    public static void ConvertBatch(ReadOnlySpan<Octree> sources, Span<Tree64> destination, Tree64BuildOptions options = default)
    {
        int n = sources.Length;
        if (destination.Length < n)
            throw new ArgumentException("Destination span is smaller than source count.", nameof(destination));
        if (n == 0) return;

        for (int i = 0; i < n; i++)
            if (sources[i] is null) throw new ArgumentNullException(nameof(sources), $"Source chunk at index {i} is null.");

        var fmt = options.FormatVersion;
        if (n == 1 || options.MaxDegreeOfParallelism == 1)
        {
            using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
            using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
            for (int i = 0; i < n; i++)
                destination[i] = Tree64.FromOctree(sources[i]);
            return;
        }

        var srcArr = System.Buffers.ArrayPool<Octree>.Shared.Rent(n);
        var dstArr = System.Buffers.ArrayPool<Tree64>.Shared.Rent(n);
        try
        {
            sources.CopyTo(srcArr);
            using (VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism))
            {
                VoxelWorkScheduler.Execute(n, VoxelWorkProfile.ComputeHeavy, i =>
                {
                    using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
                    using var _inner = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(1);
                    using var _scr = Tree64Codec<uint>.ScopeScratch(BatchWorkerScratch<uint>.Get());
                    dstArr[i] = Tree64.FromOctree(srcArr[i]);
                });
            }
            dstArr.AsSpan(0, n).CopyTo(destination);
        }
        finally
        {
            Array.Clear(srcArr, 0, n);
            Array.Clear(dstArr, 0, n);
            System.Buffers.ArrayPool<Octree>.Shared.Return(srcArr);
            System.Buffers.ArrayPool<Tree64>.Shared.Return(dstArr);
        }
    }

    /// <summary>
    /// Converts a batch of generic <see cref="Octree{T}"/> chunks in a single outer-parallel pass (1 chunk per physical core,
    /// eliminating inner-chunk thread barriers and cross-CCD cache traffic).
    /// </summary>
    public static Tree64<T>[] ConvertBatch<T>(ReadOnlySpan<Octree<T>> sources, Tree64BuildOptions options = default)
        where T : unmanaged
    {
        var results = new Tree64<T>[sources.Length];
        ConvertBatch(sources, results, options);
        return results;
    }

    /// <summary>Converts a batch of generic <see cref="Octree{T}"/> chunks into <paramref name="destination"/> in a single outer-parallel pass.</summary>
    public static void ConvertBatch<T>(ReadOnlySpan<Octree<T>> sources, Span<Tree64<T>> destination, Tree64BuildOptions options = default)
        where T : unmanaged
    {
        int n = sources.Length;
        if (destination.Length < n)
            throw new ArgumentException("Destination span is smaller than source count.", nameof(destination));
        if (n == 0) return;

        for (int i = 0; i < n; i++)
            if (sources[i] is null) throw new ArgumentNullException(nameof(sources), $"Source chunk at index {i} is null.");

        var fmt = options.FormatVersion;
        if (n == 1 || options.MaxDegreeOfParallelism == 1)
        {
            using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
            using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
            for (int i = 0; i < n; i++)
                destination[i] = Tree64<T>.FromOctree(sources[i]);
            return;
        }

        var srcArr = System.Buffers.ArrayPool<Octree<T>>.Shared.Rent(n);
        var dstArr = System.Buffers.ArrayPool<Tree64<T>>.Shared.Rent(n);
        try
        {
            sources.CopyTo(srcArr);
            using (VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism))
            {
                VoxelWorkScheduler.Execute(n, VoxelWorkProfile.ComputeHeavy, i =>
                {
                    using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
                    using var _inner = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(1);
                    using var _scr = Tree64Codec<T>.ScopeScratch(BatchWorkerScratch<T>.Get());
                    dstArr[i] = Tree64<T>.FromOctree(srcArr[i]);
                });
            }
            dstArr.AsSpan(0, n).CopyTo(destination);
        }
        finally
        {
            Array.Clear(srcArr, 0, n);
            Array.Clear(dstArr, 0, n);
            System.Buffers.ArrayPool<Octree<T>>.Shared.Return(srcArr);
            System.Buffers.ArrayPool<Tree64<T>>.Shared.Return(dstArr);
        }
    }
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

    /// <summary>Extracts the exposed shell of an <see cref="Octree"/> using explicit execution options.</summary>
    public static Tree64 Convert(
        Octree source,
        Tree64BuildOptions options,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return Tree64.FromOctreeShell(source, connectivity);
    }

    /// <summary>Extracts the exposed shell of a generic <see cref="Octree{T}"/> using explicit execution options.</summary>
    public static Tree64<T> Convert<T>(
        Octree<T> source,
        Tree64BuildOptions options,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return Tree64<T>.FromOctreeShell(source, connectivity);
    }

    /// <summary>Extracts the exposed shell of an <see cref="Octree"/> into caller-owned bytes using a reusable scratch workspace.</summary>
    public static bool TryConvert(
        Octree source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<uint>? scratch,
        Tree64BuildOptions options = default,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<uint>.ScopeScratch(scratch);
        return Tree64.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);
    }

    /// <summary>Extracts the exposed shell of a generic <see cref="Octree{T}"/> into caller-owned bytes using a reusable scratch workspace.</summary>
    public static bool TryConvert<T>(
        Octree<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<T>? scratch,
        Tree64BuildOptions options = default,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<T>.ScopeScratch(scratch);
        return Tree64<T>.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);
    }

    /// <summary>Extracts the exposed shell of a dense voxel span into caller-owned bytes using a reusable scratch workspace.</summary>
    public static bool TryConvert<T>(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ConverterScratch<T>? scratch,
        Tree64BuildOptions options = default,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
        where T : unmanaged
    {
        using var _fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        using var _scr = Tree64Codec<T>.ScopeScratch(scratch);
        return Tree64<T>.TryBuildShell(values, levels, destination, out bytesWritten, layout, connectivity);
    }

    /// <summary>Extracts exposed shells for a batch of <see cref="Octree"/> chunks in a single outer-parallel pass (1 chunk per core).</summary>
    public static Tree64[] ConvertBatch(
        ReadOnlySpan<Octree> sources,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected,
        Tree64BuildOptions options = default)
    {
        var results = new Tree64[sources.Length];
        ConvertBatch(sources, results, connectivity, options);
        return results;
    }

    /// <summary>Extracts exposed shells for a batch of <see cref="Octree"/> chunks into <paramref name="destination"/> in a single outer-parallel pass.</summary>
    public static void ConvertBatch(
        ReadOnlySpan<Octree> sources,
        Span<Tree64> destination,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected,
        Tree64BuildOptions options = default)
    {
        int n = sources.Length;
        if (destination.Length < n)
            throw new ArgumentException("Destination span is smaller than source count.", nameof(destination));
        if (n == 0) return;

        for (int i = 0; i < n; i++)
            if (sources[i] is null) throw new ArgumentNullException(nameof(sources), $"Source chunk at index {i} is null.");

        var fmt = options.FormatVersion;
        if (n == 1 || options.MaxDegreeOfParallelism == 1)
        {
            using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
            using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
            for (int i = 0; i < n; i++)
                destination[i] = Tree64.FromOctreeShell(sources[i], connectivity);
            return;
        }

        var srcArr = System.Buffers.ArrayPool<Octree>.Shared.Rent(n);
        var dstArr = System.Buffers.ArrayPool<Tree64>.Shared.Rent(n);
        try
        {
            sources.CopyTo(srcArr);
            using (VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism))
            {
                VoxelWorkScheduler.Execute(n, VoxelWorkProfile.ComputeHeavy, i =>
                {
                    using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
                    using var _inner = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(1);
                    using var _scr = Tree64Codec<uint>.ScopeScratch(BatchWorkerScratch<uint>.Get());
                    dstArr[i] = Tree64.FromOctreeShell(srcArr[i], connectivity);
                });
            }
            dstArr.AsSpan(0, n).CopyTo(destination);
        }
        finally
        {
            Array.Clear(srcArr, 0, n);
            Array.Clear(dstArr, 0, n);
            System.Buffers.ArrayPool<Octree>.Shared.Return(srcArr);
            System.Buffers.ArrayPool<Tree64>.Shared.Return(dstArr);
        }
    }

    /// <summary>Extracts exposed shells for a batch of generic <see cref="Octree{T}"/> chunks in a single outer-parallel pass (1 chunk per core).</summary>
    public static Tree64<T>[] ConvertBatch<T>(
        ReadOnlySpan<Octree<T>> sources,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected,
        Tree64BuildOptions options = default)
        where T : unmanaged
    {
        var results = new Tree64<T>[sources.Length];
        ConvertBatch(sources, results, connectivity, options);
        return results;
    }

    /// <summary>Extracts exposed shells for a batch of generic <see cref="Octree{T}"/> chunks into <paramref name="destination"/> in a single outer-parallel pass.</summary>
    public static void ConvertBatch<T>(
        ReadOnlySpan<Octree<T>> sources,
        Span<Tree64<T>> destination,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected,
        Tree64BuildOptions options = default)
        where T : unmanaged
    {
        int n = sources.Length;
        if (destination.Length < n)
            throw new ArgumentException("Destination span is smaller than source count.", nameof(destination));
        if (n == 0) return;

        for (int i = 0; i < n; i++)
            if (sources[i] is null) throw new ArgumentNullException(nameof(sources), $"Source chunk at index {i} is null.");

        var fmt = options.FormatVersion;
        if (n == 1 || options.MaxDegreeOfParallelism == 1)
        {
            using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
            using var _dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
            for (int i = 0; i < n; i++)
                destination[i] = Tree64<T>.FromOctreeShell(sources[i], connectivity);
            return;
        }

        var srcArr = System.Buffers.ArrayPool<Octree<T>>.Shared.Rent(n);
        var dstArr = System.Buffers.ArrayPool<Tree64<T>>.Shared.Rent(n);
        try
        {
            sources.CopyTo(srcArr);
            using (VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism))
            {
                VoxelWorkScheduler.Execute(n, VoxelWorkProfile.ComputeHeavy, i =>
                {
                    using var _fmt = Tree64Codec.ScopeFormatVersion(fmt);
                    using var _inner = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(1);
                    using var _scr = Tree64Codec<T>.ScopeScratch(BatchWorkerScratch<T>.Get());
                    dstArr[i] = Tree64<T>.FromOctreeShell(srcArr[i], connectivity);
                });
            }
            dstArr.AsSpan(0, n).CopyTo(destination);
        }
        finally
        {
            Array.Clear(srcArr, 0, n);
            Array.Clear(dstArr, 0, n);
            System.Buffers.ArrayPool<Octree<T>>.Shared.Return(srcArr);
            System.Buffers.ArrayPool<Tree64<T>>.Shared.Return(dstArr);
        }
    }
}

internal static class BatchWorkerScratch<T> where T : unmanaged
{
    [ThreadStatic]
    private static Tree64ConverterScratch<T>? t_scratch;

    internal static Tree64ConverterScratch<T> Get() => t_scratch ??= new Tree64ConverterScratch<T>(6);
}
