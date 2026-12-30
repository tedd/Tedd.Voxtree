using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

/// <summary>
/// Owns an immutable, 32-bit word-aligned 64-tree (<c>4x4x4</c> branching factor with 64-bit masks)
/// whose exact byte buffer can be stored on disk, queried on CPU, and bound directly as a GPU raytracing storage buffer.
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public sealed class Tree64<T> where T : unmanaged
{
    /// <summary>Maximum supported log2 side length (<c>1 &lt;&lt; 10 == 1024</c> voxels per axis).</summary>
    public const int MaxLevels = Tree64Codec.MaxLevels;

    /// <summary>Current binary format version.</summary>
    public const int FormatVersion = Tree64Codec.FormatVersion;

    private sealed class Snapshot
    {
        internal static readonly Snapshot Unbuilt = new(System.Array.Empty<byte>(), ReadOnlyMemory<byte>.Empty, 0, default, 0u, 0u, 0u, 0u, 0u);

        internal readonly byte[]? BackingArray;
        internal readonly ReadOnlyMemory<byte> Memory;
        internal readonly int Length;
        internal readonly byte FormatVersionByte;
        internal readonly Tree64StorageKind Kind;
        internal readonly uint NodeCount;           // V1: total NodeCount; V2: InternalNodeCount
        internal readonly uint LeafNodeCount;       // V1: 0; V2: LeafNodeCount
        internal readonly uint LeafNodesByteOffset; // V1: 0; V2: LeafNodesByteOffset
        internal readonly uint ValueCount;
        internal readonly uint ValuesByteOffset;

        internal Snapshot(
            byte[]? backingArray, ReadOnlyMemory<byte> memory, byte formatVersionByte, Tree64StorageKind kind,
            uint nodeCount, uint leafNodeCount, uint leafNodesByteOffset, uint valueCount, uint valuesByteOffset)
        {
            BackingArray = backingArray;
            Memory = memory;
            Length = memory.Length;
            FormatVersionByte = formatVersionByte;
            Kind = kind;
            NodeCount = nodeCount;
            LeafNodeCount = leafNodeCount;
            LeafNodesByteOffset = leafNodesByteOffset;
            ValueCount = valueCount;
            ValuesByteOffset = valuesByteOffset;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> GetSpan() =>
            BackingArray is { } arr ? arr : Memory.Span;
    }

    private readonly int _levels;
    private Snapshot _snapshot = Snapshot.Unbuilt;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishEncoded(byte[] encoded)
    {
        Tree64Codec.TryReadHeaderAny(encoded, VoxelType<T>.SizeCode, out byte ver, out _, out var kind,
            out uint nc, out uint lc, out uint lo, out uint vc, out uint vo);
        Volatile.Write(ref _snapshot, new Snapshot(encoded, encoded, ver, kind, nc, lc, lo, vc, vo));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishTrustedSnapshot(
        byte[]? backingArray, ReadOnlyMemory<byte> memory, byte ver, Tree64StorageKind kind,
        uint nc, uint lc, uint lo, uint vc, uint vo) =>
        Volatile.Write(ref _snapshot, new Snapshot(backingArray, memory, ver, kind, nc, lc, lo, vc, vo));

    /// <summary>Creates an unbuilt 64-tree with the specified log2 side length (<c>0..10</c>).</summary>
    public Tree64(int levels)
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        _levels = levels;
    }

    /// <summary>Creates and builds a uniform 64-tree filled with one value (or empty when zero).</summary>
    public Tree64(int levels, T uniformValue) : this(levels) => BuildUniform(uniformValue);

    /// <summary>Creates and builds a 64-tree from a dense buffer.</summary>
    public Tree64(int levels, ReadOnlySpan<T> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0)
        : this(levels) => Build(values, layout, minLeafLevel);

    /// <summary>Validates and wraps an already encoded 64-tree byte packet (such as GPU readback or disk storage).</summary>
    public static Tree64<T> FromEncoded(ReadOnlySpan<byte> encoded)
    {
        VoxelType<T>.Validate();
        if (!Tree64Codec<T>.IsWellFormed(encoded, out int levels, out _))
            throw new FormatException("The encoded Tree64 packet is malformed.");
        var tree = new Tree64<T>(levels);
        tree.PublishEncoded(encoded.ToArray());
        return tree;
    }

    /// <summary>Validates and wraps an already encoded 32-bit word buffer (such as a Vulkan storage buffer).</summary>
    public static Tree64<T> FromEncodedWords(ReadOnlySpan<uint> words) =>
        FromEncoded(MemoryMarshal.AsBytes(words));

    /// <summary>
    /// Wraps a caller-owned, already-verified byte array with zero copy and O(1) header validation only.
    /// Caller must not mutate <paramref name="ownedBuffer"/> after transferring ownership.
    /// </summary>
    public static Tree64<T> FromTrustedBuffer(byte[] ownedBuffer)
    {
        if (ownedBuffer is null) throw new ArgumentNullException(nameof(ownedBuffer));
        VoxelType<T>.Validate();
        if (!Tree64Codec.TryReadTrustedHeaderAny(ownedBuffer, VoxelType<T>.SizeCode, Unsafe.SizeOf<T>(),
                out byte ver, out int levels, out var kind, out uint nc, out uint lc, out uint lo, out uint vc, out uint vo))
            throw new FormatException("The encoded Tree64 header or byte length is malformed.");
        var tree = new Tree64<T>(levels);
        tree.PublishTrustedSnapshot(ownedBuffer, ownedBuffer, ver, kind, nc, lc, lo, vc, vo);
        return tree;
    }

    /// <summary>
    /// Wraps an already-verified <see cref="ReadOnlyMemory{T}"/> buffer (such as a memory-mapped file, pooled slice,
    /// or GPU readback owner) with zero copy and O(1) header validation only.
    /// </summary>
    public static Tree64<T> FromTrustedMemory(ReadOnlyMemory<byte> memory)
    {
        VoxelType<T>.Validate();
        var span = memory.Span;
        if (!Tree64Codec.TryReadTrustedHeaderAny(span, VoxelType<T>.SizeCode, Unsafe.SizeOf<T>(),
                out byte ver, out int levels, out var kind, out uint nc, out uint lc, out uint lo, out uint vc, out uint vo))
            throw new FormatException("The encoded Tree64 header or byte length is malformed.");
        byte[]? exactArray = MemoryMarshal.TryGetArray(memory, out var seg) &&
                             seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array
            : null;
        var tree = new Tree64<T>(levels);
        tree.PublishTrustedSnapshot(exactArray, memory, ver, kind, nc, lc, lo, vc, vo);
        return tree;
    }

    /// <summary>Copies an already-verified byte packet into an owned buffer using O(1) header validation (skipping full topology validation).</summary>
    public static Tree64<T> FromTrustedEncoded(ReadOnlySpan<byte> encoded)
    {
        VoxelType<T>.Validate();
        if (!Tree64Codec.TryReadTrustedHeaderAny(encoded, VoxelType<T>.SizeCode, Unsafe.SizeOf<T>(),
                out byte ver, out int levels, out var kind, out uint nc, out uint lc, out uint lo, out uint vc, out uint vo))
            throw new FormatException("The encoded Tree64 header or byte length is malformed.");
        var copy = encoded.ToArray();
        var tree = new Tree64<T>(levels);
        tree.PublishTrustedSnapshot(copy, copy, ver, kind, nc, lc, lo, vc, vo);
        return tree;
    }

    /// <summary>Copies an already-verified 32-bit word packet into an owned buffer using O(1) header validation.</summary>
    public static Tree64<T> FromTrustedEncodedWords(ReadOnlySpan<uint> words) =>
        FromTrustedEncoded(MemoryMarshal.AsBytes(words));

    /// <summary>Converts an existing 8-way <see cref="Octree{T}"/> sparsely into a word-aligned full-density <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> FromOctree(Octree<T> source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return CreateOwned(source.Levels, Tree64Codec<T>.FromOctreeOwned(source));
    }

    /// <summary>Converts an existing 8-way <see cref="OctreeSpan{T}"/> into a word-aligned full-density <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> FromOctree(OctreeSpan<T> source) =>
        CreateOwned(source.Levels, Tree64Codec<T>.FromOctreeOwned(source));

    /// <summary>Converts an <see cref="Octree{T}"/> directly into caller-owned bytes without allocating a result array.</summary>
    public static bool TryFromOctree(Octree<T> source, Span<byte> destination, out int bytesWritten) =>
        Tree64Codec<T>.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>Converts an <see cref="Octree{T}"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).</summary>
    public static bool TryFromOctree(Octree<T> source, Span<uint> destinationWords, out int wordsWritten)
    {
        bool ok = Tree64Codec<T>.TryFromOctree(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Converts an <see cref="OctreeSpan{T}"/> directly into caller-owned bytes without allocating a result array.</summary>
    public static bool TryFromOctree(OctreeSpan<T> source, Span<byte> destination, out int bytesWritten) =>
        Tree64Codec<T>.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>Converts an <see cref="OctreeSpan{T}"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctree(OctreeSpan<T> source, Span<uint> destinationWords, out int wordsWritten)
    {
        bool ok = Tree64Codec<T>.TryFromOctree(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts only the exposed shell of an <see cref="Octree{T}"/> into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> FromOctreeShell(
        Octree<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return CreateOwned(source.Levels, Tree64Codec<T>.FromOctreeShellOwned(source, connectivity));
    }

    /// <summary>Extracts only the exposed shell of an <see cref="OctreeSpan{T}"/> into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> FromOctreeShell(
        OctreeSpan<T> source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        CreateOwned(source.Levels, Tree64Codec<T>.FromOctreeShellOwned(source, connectivity));

    /// <summary>Extracts the exposed shell of an <see cref="Octree{T}"/> directly into caller-owned bytes.</summary>
    public static bool TryFromOctreeShell(
        Octree<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64Codec<T>.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>Extracts the exposed shell of an <see cref="Octree{T}"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctreeShell(
        Octree<T> source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        bool ok = Tree64Codec<T>.TryFromOctreeShell(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, connectivity);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts the exposed shell of an <see cref="OctreeSpan{T}"/> directly into caller-owned bytes.</summary>
    public static bool TryFromOctreeShell(
        OctreeSpan<T> source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64Codec<T>.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>Extracts the exposed shell of an <see cref="OctreeSpan{T}"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctreeShell(
        OctreeSpan<T> source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        bool ok = Tree64Codec<T>.TryFromOctreeShell(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, connectivity);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts only the exposed shell of a dense voxel span into an owned <see cref="Tree64{T}"/>.</summary>
    public static Tree64<T> FromDenseShell(
        int levels,
        ReadOnlySpan<T> values,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        CreateOwned(levels, Tree64Codec<T>.BuildFromDenseShellOwned(values, levels, layout, connectivity));

    internal static Tree64<T> CreateOwned(int levels, byte[] encoded)
    {
        var tree = new Tree64<T>(levels);
        tree.PublishEncoded(encoded);
        return tree;
    }

    private Tree64(int levels, Snapshot snapshot)
    {
        _levels = levels;
        _snapshot = snapshot;
    }

    /// <summary>
    /// Returns a new immutable <see cref="Tree64{T}"/> with the single voxel at <c>(x, y, z)</c> replaced by
    /// <paramref name="value"/> via O(depth) copy-on-write surgical patching (no full-volume decode or rebuild).
    /// </summary>
    public Tree64<T> WithVoxel(int x, int y, int z, T value)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        byte[]? updated = snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.WithVoxelOwnedV2(
                snap.GetSpan(), _levels, snap.Kind, snap.NodeCount, snap.LeafNodeCount, snap.LeafNodesByteOffset,
                snap.ValueCount, snap.ValuesByteOffset, x, y, z, value, out bool unchanged)
            : Tree64Codec<T>.WithVoxelOwnedV1(
                snap.GetSpan(), _levels, snap.Kind, snap.NodeCount, snap.ValueCount, snap.ValuesByteOffset,
                x, y, z, value, out unchanged);
        return unchanged ? new Tree64<T>(_levels, snap) : CreateOwned(_levels, updated!);
    }

    /// <summary>
    /// Returns a new immutable <see cref="Tree64{T}"/> with the 4x4x4 brick at <c>(brickX, brickY, brickZ)</c>
    /// replaced by the 64 contiguous values in <paramref name="brick64"/> (in <see cref="DenseVoxelLayout.Brick4x4x4"/> order).
    /// </summary>
    public Tree64<T> WithBrick4x4x4(int brickX, int brickY, int brickZ, ReadOnlySpan<T> brick64)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        byte[]? updated = snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.WithBrick4x4x4OwnedV2(
                snap.GetSpan(), _levels, snap.Kind, snap.NodeCount, snap.LeafNodeCount, snap.LeafNodesByteOffset,
                snap.ValueCount, snap.ValuesByteOffset, brickX, brickY, brickZ, brick64, out bool unchanged)
            : Tree64Codec<T>.WithBrick4x4x4OwnedV1(
                snap.GetSpan(), _levels, snap.Kind, snap.NodeCount, snap.ValueCount, snap.ValuesByteOffset,
                brickX, brickY, brickZ, brick64, out unchanged);
        return unchanged ? new Tree64<T>(_levels, snap) : CreateOwned(_levels, updated!);
    }

    /// <summary>Gets whether this instance contains a completed build.</summary>
    public bool IsBuilt => Volatile.Read(ref _snapshot).Length != 0;

    /// <summary>Gets the binary wire format version of the current snapshot (<see cref="Tree64FormatVersion.V1"/> or <see cref="Tree64FormatVersion.V2"/>).</summary>
    public Tree64FormatVersion EncodingVersion =>
        Volatile.Read(ref _snapshot).FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64FormatVersion.V2
            : Tree64FormatVersion.V1;

    /// <summary>Gets the log2 side length (<c>0..10</c>).</summary>
    public int Levels => _levels;

    /// <summary>Gets the voxel count per axis (<c>1 &lt;&lt; Levels</c>).</summary>
    public int SideLength => 1 << _levels;

    /// <summary>Gets the total logical voxel count (<c>SideLength^3</c>) as a 64-bit integer.</summary>
    public long LongCount => 1L << (_levels * 3);

    /// <summary>Gets the encoded byte count, or zero before the first build.</summary>
    public int EncodedLength => Volatile.Read(ref _snapshot).Length;

    /// <summary>Gets the immutable word-aligned encoded bytes.</summary>
    public ReadOnlyMemory<byte> Data => Volatile.Read(ref _snapshot).Memory;

    /// <summary>Returns a trusted zero-allocation span view over the current snapshot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Tree64Span<T> AsSpan()
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        return new Tree64Span<T>(snap.GetSpan(), snap.FormatVersionByte, _levels, snap.Kind,
            snap.NodeCount, snap.LeafNodeCount, snap.LeafNodesByteOffset, snap.ValueCount, snap.ValuesByteOffset, trusted: true);
    }

    /// <summary>Returns the current snapshot as 32-bit words ready for direct GPU upload.</summary>
    public ReadOnlySpan<uint> AsWords() => AsSpan().AsWords();

    /// <summary>Replaces this tree with an empty (<c>default(T)</c>) volume (16 bytes).</summary>
    public void BuildEmpty() => BuildUniform(default);

    /// <summary>Replaces this tree with one uniform value throughout the volume.</summary>
    public void BuildUniform(T value) =>
        PublishEncoded(Tree64Codec<T>.BuildUniformOwned(value, _levels));

    /// <summary>Builds this 64-tree from a dense volume, optionally stopping subdivision at <paramref name="minLeafLevel"/> for coarse LOD.</summary>
    public void Build(ReadOnlySpan<T> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        PublishEncoded(Tree64Codec<T>.BuildFromDenseOwned(values, _levels, layout, minLeafLevel));

    /// <summary>Builds this 64-tree from a dense volume with explicit execution and binary format options.</summary>
    public void Build(ReadOnlySpan<T> values, Tree64BuildOptions options, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0)
    {
        using var fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        PublishEncoded(Tree64Codec<T>.BuildFromDenseOwned(values, _levels, layout, minLeafLevel));
    }

    /// <summary>Builds this 64-tree keeping only the exposed voxel shell of a dense volume.</summary>
    public void BuildShell(
        ReadOnlySpan<T> values,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        PublishEncoded(Tree64Codec<T>.BuildFromDenseShellOwned(values, _levels, layout, connectivity));

    /// <summary>Encodes a dense volume directly into caller-owned bytes with explicit execution and binary format options.</summary>
    public static bool TryBuild(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        Tree64BuildOptions options,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
    {
        using var fmt = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var dop = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return Tree64Codec<T>.TryBuildFromDense(values, levels, destination, out bytesWritten, layout, minLeafLevel);
    }

    /// <summary>Encodes a dense volume directly into caller-owned bytes without allocating a result array.</summary>
    public static bool TryBuild(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0) =>
        Tree64Codec<T>.TryBuildFromDense(values, levels, destination, out bytesWritten, layout, minLeafLevel);

    /// <summary>Encodes a dense volume directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).</summary>
    public static bool TryBuild(
        ReadOnlySpan<T> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0)
    {
        bool ok = Tree64Codec<T>.TryBuildFromDense(values, levels, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, layout, minLeafLevel);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts only the exposed shell of a dense volume directly into caller-owned bytes.</summary>
    public static bool TryBuildShell(
        ReadOnlySpan<T> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64Codec<T>.TryBuildFromDenseShell(values, levels, destination, out bytesWritten, layout, connectivity);

    /// <summary>Extracts only the exposed shell of a dense volume directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildShell(
        ReadOnlySpan<T> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        bool ok = Tree64Codec<T>.TryBuildFromDenseShell(values, levels, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, layout, connectivity);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>
    /// Builds this 64-tree top-down directly from a procedural classifier without allocating or evaluating a dense voxel buffer,
    /// automatically collapsing uniform and empty subtrees bottom-up.
    /// </summary>
    public void BuildTopDown<TSampler>(ref TSampler sampler)
        where TSampler : struct, ITree64Sampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownOwned(_levels, ref sampler));

    /// <summary>
    /// Builds this 64-tree top-down in parallel across active root sub-cubes by giving each worker thread its own copy
    /// of <paramref name="sampler"/>. Use with stateless or value-isolated samplers.
    /// </summary>
    public void BuildTopDownParallel<TSampler>(TSampler sampler)
        where TSampler : struct, ITree64Sampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownParallelOwned(_levels, sampler, factory: null));

    /// <summary>
    /// Builds this 64-tree top-down in parallel across active root sub-cubes, creating an isolated sampler instance per task
    /// via <paramref name="samplerFactory"/>.
    /// </summary>
    public void BuildTopDownParallel<TSampler>(Func<TSampler> samplerFactory)
        where TSampler : struct, ITree64Sampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        PublishEncoded(Tree64Codec<T>.BuildTopDownParallelOwned(_levels, default, samplerFactory));
    }

    /// <summary>
    /// Builds this 64-tree top-down using an <see cref="ITree64FastSampler{T}"/> with O(1) sub-cube pruning
    /// and pre-compacted leaf output.
    /// </summary>
    public void BuildTopDownFast<TSampler>(ref TSampler sampler)
        where TSampler : struct, ITree64FastSampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownFastOwned(_levels, ref sampler));

    /// <summary>
    /// Builds this 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> with O(1) sub-cube pruning
    /// and pre-compacted leaf output.
    /// </summary>
    public void BuildTopDownFastParallel<TSampler>(TSampler sampler)
        where TSampler : struct, ITree64FastSampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownFastParallelOwned(_levels, sampler, factory: null));

    /// <summary>
    /// Builds this 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> created per task via
    /// <paramref name="samplerFactory"/>.
    /// </summary>
    public void BuildTopDownFastParallel<TSampler>(Func<TSampler> samplerFactory)
        where TSampler : struct, ITree64FastSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        PublishEncoded(Tree64Codec<T>.BuildTopDownFastParallelOwned(_levels, default, samplerFactory));
    }

    /// <summary>
    /// Builds this 64-tree top-down using an <see cref="ITree64BatchSampler{T}"/> that evaluates full <c>4x4x4</c>
    /// leaf bricks in contiguous SIMD batches directly into the codec's AVX2 leaf compressor.
    /// </summary>
    public void BuildTopDownBatch<TSampler>(ref TSampler sampler, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownBatchOwned(_levels, ref sampler, options));

    /// <summary>
    /// Builds this 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> with value-isolated
    /// per-worker sampler copies and zero-BFS Format v1/v2 emission.
    /// </summary>
    public void BuildTopDownBatchParallel<TSampler>(TSampler sampler, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T> =>
        PublishEncoded(Tree64Codec<T>.BuildTopDownBatchParallelOwned(_levels, sampler, factory: null, options));

    /// <summary>
    /// Builds this 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> created per task via
    /// <paramref name="samplerFactory"/>.
    /// </summary>
    public void BuildTopDownBatchParallel<TSampler>(Func<TSampler> samplerFactory, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        PublishEncoded(Tree64Codec<T>.BuildTopDownBatchParallelOwned(_levels, default, samplerFactory, options));
    }

    /// <summary>
    /// Encodes a 64-tree top-down directly into caller-owned memory without allocating a result array.
    /// </summary>
    public static bool TryBuildTopDown<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64Sampler<T> =>
        Tree64Codec<T>.TryBuildTopDown(levels, ref sampler, destination, out bytesWritten);

    /// <summary>
    /// Encodes a 64-tree top-down directly into a caller-owned 32-bit word buffer without allocating a result array.
    /// </summary>
    public static bool TryBuildTopDown<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64Sampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDown(levels, ref sampler, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel directly into caller-owned bytes.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64Sampler<T> =>
        Tree64Codec<T>.TryBuildTopDownParallel(levels, sampler, factory: null, destination, out bytesWritten);

    /// <summary>Encodes a 64-tree top-down in parallel directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64Sampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDownParallel(levels, sampler, factory: null, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task sampler instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64Sampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        return Tree64Codec<T>.TryBuildTopDownParallel(levels, default, samplerFactory, destination, out bytesWritten);
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task sampler instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64Sampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        bool ok = Tree64Codec<T>.TryBuildTopDownParallel(levels, default, samplerFactory, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down using an <see cref="ITree64FastSampler{T}"/> directly into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFast<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<T> =>
        Tree64Codec<T>.TryBuildTopDownFast(levels, ref sampler, destination, out bytesWritten);

    /// <summary>Encodes a 64-tree top-down using an <see cref="ITree64FastSampler{T}"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFast<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDownFast(levels, ref sampler, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<T> =>
        Tree64Codec<T>.TryBuildTopDownFastParallel(levels, sampler, factory: null, destination, out bytesWritten);

    /// <summary>Encodes a 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDownFastParallel(levels, sampler, factory: null, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task <see cref="ITree64FastSampler{T}"/> instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        return Tree64Codec<T>.TryBuildTopDownFastParallel(levels, default, samplerFactory, destination, out bytesWritten);
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task <see cref="ITree64FastSampler{T}"/> instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<uint> destinationWords,
        out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        bool ok = Tree64Codec<T>.TryBuildTopDownFastParallel(levels, default, samplerFactory, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down using an <see cref="ITree64BatchSampler{T}"/> directly into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatch<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<byte> destination,
        out int bytesWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T> =>
        Tree64Codec<T>.TryBuildTopDownBatch(levels, ref sampler, destination, out bytesWritten, options);

    /// <summary>Encodes a 64-tree top-down using an <see cref="ITree64BatchSampler{T}"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatch<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDownBatch(levels, ref sampler, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, options);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<byte> destination,
        out int bytesWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T> =>
        Tree64Codec<T>.TryBuildTopDownBatchParallel(levels, sampler, factory: null, destination, out bytesWritten, options);

    /// <summary>Encodes a 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(
        int levels,
        TSampler sampler,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T>
    {
        bool ok = Tree64Codec<T>.TryBuildTopDownBatchParallel(levels, sampler, factory: null, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, options);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task <see cref="ITree64BatchSampler{T}"/> instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<byte> destination,
        out int bytesWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        return Tree64Codec<T>.TryBuildTopDownBatchParallel(levels, default, samplerFactory, destination, out bytesWritten, options);
    }

    /// <summary>Encodes a 64-tree top-down in parallel using per-task <see cref="ITree64BatchSampler{T}"/> instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(
        int levels,
        Func<TSampler> samplerFactory,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<T>
    {
        if (samplerFactory is null) throw new ArgumentNullException(nameof(samplerFactory));
        bool ok = Tree64Codec<T>.TryBuildTopDownBatchParallel(levels, default, samplerFactory, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, options);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Gets the upper-bound byte capacity required for any <see cref="Tree64{T}"/> at the given depth.</summary>
    public static int GetMaximumSize(int levels) => Tree64Codec<T>.GetMaximumSize(levels);

    /// <summary>Gets the upper-bound 32-bit word capacity required for any <see cref="Tree64{T}"/> at the given depth.</summary>
    public static int GetMaximumWordCount(int levels) => Tree64Codec<T>.GetMaximumWordCount(levels);

    /// <summary>Gets the exact byte size of a uniform (or empty) volume.</summary>
    public static int GetUniformSize(T value, int levels) => Tree64Codec<T>.GetUniformSize(in value, levels);

    /// <summary>Encodes a uniform (or empty) volume into caller-owned memory without allocation.</summary>
    public static bool TryBuildUniform(T value, int levels, Span<byte> destination, out int bytesWritten) =>
        Tree64Codec<T>.TryBuildUniform(value, levels, destination, out bytesWritten);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public T this[int x, int y, int z] => Get(x, y, z);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z) => Get(x, y, z, out _);

    /// <summary>Gets the voxel value and leaf LOD level at <c>(x, y, z)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z, out int lodLevel)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        if ((uint)(x | y | z) >= (uint)(1 << _levels))
            Tree64ThrowHelper.ThrowCoordsOutOfRange();
        var arr = snap.BackingArray;
#if NET10_0_OR_GREATER
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetArrayDataReference(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#else
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetReference<byte>(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#endif
        return snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.GetTrustedV2(ref dataRef, _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset, x, y, z, out lodLevel)
            : Tree64Codec<T>.GetTrusted(ref dataRef, _levels, snap.Kind, snap.ValuesByteOffset, x, y, z, out lodLevel);
    }

    /// <summary>Gets the leaf LOD level at <c>(x, y, z)</c> and outputs its value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetLod(int x, int y, int z, out T value)
    {
        value = Get(x, y, z, out int lod);
        return lod;
    }

    /// <summary>Attempts to read a voxel value and leaf LOD level without throwing.</summary>
    public bool TryGet(int x, int y, int z, out T value, out int lodLevel)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0 || (uint)(x | y | z) >= (uint)(1 << _levels))
        {
            value = default;
            lodLevel = 0;
            return false;
        }
        var arr = snap.BackingArray;
#if NET10_0_OR_GREATER
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetArrayDataReference(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#else
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetReference<byte>(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#endif
        value = snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.GetTrustedV2(ref dataRef, _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset, x, y, z, out lodLevel)
            : Tree64Codec<T>.GetTrusted(ref dataRef, _levels, snap.Kind, snap.ValuesByteOffset, x, y, z, out lodLevel);
        return true;
    }

    /// <summary>Expands this 64-tree into a dense buffer (requires <c>Levels &lt;= 9</c>).</summary>
    public void CopyTo(Span<T> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        AsSpan().CopyTo(destination, layout);

    /// <summary>Expands this 64-tree into a dense buffer with explicit execution options (e.g. single-threaded when called inside an outer job system).</summary>
    public void CopyTo(Span<T> destination, DenseVoxelLayout layout, Tree64BuildOptions options)
    {
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        AsSpan().CopyTo(destination, layout);
    }

    /// <summary>Reads a batch of voxel coordinates with hoisted snapshot validation, brick caching, and 4-way interleaved traversal.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<T> destination)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        var arr = snap.BackingArray;
#if NET10_0_OR_GREATER
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetArrayDataReference(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#else
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetReference<byte>(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#endif
        if (snap.FormatVersionByte == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.GetBatchTrustedV2(ref dataRef, _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset,
                xs, ys, zs, destination, Span<int>.Empty, writeLod: false);
        else
            Tree64Codec<T>.GetBatchTrusted(ref dataRef, _levels, snap.Kind, snap.ValuesByteOffset,
                xs, ys, zs, destination, Span<int>.Empty, writeLod: false);
    }

    /// <summary>Reads a batch of voxel coordinates and their stored leaf LOD levels.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<T> destination, Span<int> lodLevels)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        var arr = snap.BackingArray;
#if NET10_0_OR_GREATER
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetArrayDataReference(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#else
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetReference<byte>(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#endif
        if (snap.FormatVersionByte == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.GetBatchTrustedV2(ref dataRef, _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset,
                xs, ys, zs, destination, lodLevels, writeLod: true);
        else
            Tree64Codec<T>.GetBatchTrusted(ref dataRef, _levels, snap.Kind, snap.ValuesByteOffset,
                xs, ys, zs, destination, lodLevels, writeLod: true);
    }

    /// <summary>Extracts an axis-aligned sub-box <c>[minX..minX+sizeX) x [minY..minY+sizeY) x [minZ..minZ+sizeZ)</c> in linear XYZ order directly from sparse nodes.</summary>
    public void CopyRegion(int minX, int minY, int minZ, int sizeX, int sizeY, int sizeZ, Span<T> destination)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        if (snap.FormatVersionByte == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.CopyRegionTrustedV2(snap.GetSpan(), _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset,
                minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
        else
            Tree64Codec<T>.CopyRegionTrusted(snap.GetSpan(), _levels, snap.Kind, snap.ValuesByteOffset,
                minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
    }

    /// <summary>Casts a batch of rays through this 64-tree, returning the number of hits.</summary>
    public int RaycastBatch(
        ReadOnlySpan<Vector3> origins,
        ReadOnlySpan<Vector3> directions,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        return snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastBatchAosTrustedV2(snap.GetSpan(), _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset,
                origins, directions, maxDistance, hits, hitMask)
            : Tree64Codec<T>.RaycastBatchAosTrusted(snap.GetSpan(), _levels, snap.Kind, snap.ValuesByteOffset,
                origins, directions, maxDistance, hits, hitMask);
    }

    /// <summary>Casts a Structure-of-Arrays (SoA) batch of rays with AVX2 8-wide AABB pre-culling and multi-core partitioning, returning the number of hits.</summary>
    public int RaycastBatch(
        ReadOnlySpan<float> originX, ReadOnlySpan<float> originY, ReadOnlySpan<float> originZ,
        ReadOnlySpan<float> dirX, ReadOnlySpan<float> dirY, ReadOnlySpan<float> dirZ,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        return snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastBatchSoaTrustedV2(snap.GetSpan(), _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset,
                originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask)
            : Tree64Codec<T>.RaycastBatchSoaTrusted(snap.GetSpan(), _levels, snap.Kind, snap.ValuesByteOffset,
                originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask);
    }

    /// <summary>Converts this 64-tree into an 8-way <see cref="Octree{T}"/> (requires <c>Levels &lt;= 9</c>).</summary>
    public Octree<T> ToOctree() => ToOctree(Tree64BuildOptions.Default);

    /// <summary>Converts this 64-tree into an 8-way <see cref="Octree{T}"/> with explicit execution options.</summary>
    public Octree<T> ToOctree(Tree64BuildOptions options)
    {
        if (_levels > Octree.MaxLevels)
            throw new NotSupportedException("Octree<T> supports levels up to 9.");
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        byte[] octBytes = snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.ToOctreeV2FromPacketV2(snap.GetSpan(), _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset)
            : Tree64Codec<T>.ToOctreeV2Owned(snap.GetSpan(), _levels, snap.Kind, snap.ValuesByteOffset);
        return Octree<T>.CreateOwned(_levels, octBytes);
    }

    /// <summary>
    /// Converts this 64-tree directly into caller-owned <see cref="Octree{T}"/> v2 bytes without allocating a result array.
    /// Supplying a buffer of at least <c>3 + SideLength^3 * sizeof(T)</c> bytes enables zero-allocation single-pass encoding.
    /// </summary>
    public bool TryToOctree(Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.TryToOctreeV2FromPacketV2(snap.GetSpan(), _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset, destination, out bytesWritten)
            : Tree64Codec<T>.TryToOctreeV2(snap.GetSpan(), _levels, snap.Kind, snap.ValuesByteOffset, destination, out bytesWritten);
    }

    /// <summary>Casts a ray through this sparse 64-tree using hierarchical DDA.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Tree64RayHit<T> hit)
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap.Length == 0)
            Tree64ThrowHelper.ThrowNotBuilt();
        var arr = snap.BackingArray;
#if NET10_0_OR_GREATER
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetArrayDataReference(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#else
        ref byte dataRef = ref (arr is not null
            ? ref MemoryMarshal.GetReference<byte>(arr)
            : ref MemoryMarshal.GetReference(snap.Memory.Span));
#endif
        return snap.FormatVersionByte == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastV2(ref dataRef, _levels, snap.Kind, snap.LeafNodesByteOffset, snap.ValuesByteOffset, origin, direction, maxDistance, out hit)
            : Tree64Codec<T>.Raycast(ref dataRef, _levels, snap.Kind, snap.ValuesByteOffset, origin, direction, maxDistance, out hit);
    }
}

/// <summary>
/// Convenience <see cref="uint"/> specialization of <see cref="Tree64{T}"/>.
/// </summary>
public sealed class Tree64
{
    /// <summary>Maximum supported log2 side length.</summary>
    public const int MaxLevels = Tree64<uint>.MaxLevels;

    private readonly Tree64<uint> _inner;

    /// <summary>Creates an unbuilt <see cref="uint"/> 64-tree.</summary>
    public Tree64(int levels) => _inner = new Tree64<uint>(levels);

    /// <summary>Creates a uniform <see cref="uint"/> 64-tree.</summary>
    public Tree64(int levels, uint uniformValue) => _inner = new Tree64<uint>(levels, uniformValue);

    /// <summary>Creates a <see cref="uint"/> 64-tree from dense values.</summary>
    public Tree64(int levels, ReadOnlySpan<uint> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        _inner = new Tree64<uint>(levels, values, layout, minLeafLevel);

    internal Tree64(Tree64<uint> inner) => _inner = inner;

    /// <summary>Validates and wraps an encoded byte packet.</summary>
    public static Tree64 FromEncoded(ReadOnlySpan<byte> encoded) => new(Tree64<uint>.FromEncoded(encoded));

    /// <summary>Validates and wraps an encoded 32-bit word packet.</summary>
    public static Tree64 FromEncodedWords(ReadOnlySpan<uint> words) => new(Tree64<uint>.FromEncodedWords(words));

    /// <summary>Wraps a caller-owned, already-verified byte array with zero copy and O(1) header checks.</summary>
    public static Tree64 FromTrustedBuffer(byte[] ownedBuffer) => new(Tree64<uint>.FromTrustedBuffer(ownedBuffer));

    /// <summary>Wraps an already-verified <see cref="ReadOnlyMemory{T}"/> buffer with zero copy and O(1) header checks.</summary>
    public static Tree64 FromTrustedMemory(ReadOnlyMemory<byte> memory) => new(Tree64<uint>.FromTrustedMemory(memory));

    /// <summary>Copies an already-verified byte packet into an owned buffer using O(1) header checks.</summary>
    public static Tree64 FromTrustedEncoded(ReadOnlySpan<byte> encoded) => new(Tree64<uint>.FromTrustedEncoded(encoded));

    /// <summary>Copies an already-verified 32-bit word packet into an owned buffer using O(1) header checks.</summary>
    public static Tree64 FromTrustedEncodedWords(ReadOnlySpan<uint> words) => new(Tree64<uint>.FromTrustedEncodedWords(words));

    /// <summary>Converts an 8-way <see cref="Octree"/> into an owned full-density <see cref="Tree64"/>.</summary>
    public static Tree64 FromOctree(Octree source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return new(Tree64<uint>.CreateOwned(source.Levels, Tree64OctreeV1Converters.FromOctreeOwned(source)));
    }

    /// <summary>Converts an 8-way <see cref="OctreeSpan"/> into an owned full-density <see cref="Tree64"/>.</summary>
    public static Tree64 FromOctree(OctreeSpan source) =>
        new(Tree64<uint>.CreateOwned(source.Levels, Tree64OctreeV1Converters.FromOctreeOwned(source)));

    /// <summary>Converts an <see cref="Octree"/> directly into caller-owned bytes without allocating a result array.</summary>
    public static bool TryFromOctree(Octree source, Span<byte> destination, out int bytesWritten) =>
        Tree64OctreeV1Converters.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>Converts an <see cref="Octree"/> directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).</summary>
    public static bool TryFromOctree(Octree source, Span<uint> destinationWords, out int wordsWritten)
    {
        bool ok = Tree64OctreeV1Converters.TryFromOctree(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Converts an <see cref="OctreeSpan"/> directly into caller-owned bytes.</summary>
    public static bool TryFromOctree(OctreeSpan source, Span<byte> destination, out int bytesWritten) =>
        Tree64OctreeV1Converters.TryFromOctree(source, destination, out bytesWritten);

    /// <summary>Converts an <see cref="OctreeSpan"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctree(OctreeSpan source, Span<uint> destinationWords, out int wordsWritten)
    {
        bool ok = Tree64OctreeV1Converters.TryFromOctree(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts only the exposed shell of an <see cref="Octree"/> into an owned <see cref="Tree64"/>.</summary>
    public static Tree64 FromOctreeShell(
        Octree source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return new(Tree64<uint>.CreateOwned(source.Levels, Tree64OctreeV1Converters.FromOctreeShellOwned(source, connectivity)));
    }

    /// <summary>Extracts only the exposed shell of an <see cref="OctreeSpan"/> into an owned <see cref="Tree64"/>.</summary>
    public static Tree64 FromOctreeShell(
        OctreeSpan source,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        new(Tree64<uint>.CreateOwned(source.Levels, Tree64OctreeV1Converters.FromOctreeShellOwned(source, connectivity)));

    /// <summary>Extracts the exposed shell of an <see cref="Octree"/> directly into caller-owned bytes.</summary>
    public static bool TryFromOctreeShell(
        Octree source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64OctreeV1Converters.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>Extracts the exposed shell of an <see cref="Octree"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctreeShell(
        Octree source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        bool ok = Tree64OctreeV1Converters.TryFromOctreeShell(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, connectivity);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts the exposed shell of an <see cref="OctreeSpan"/> directly into caller-owned bytes.</summary>
    public static bool TryFromOctreeShell(
        OctreeSpan source,
        Span<byte> destination,
        out int bytesWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64OctreeV1Converters.TryFromOctreeShell(source, destination, out bytesWritten, connectivity);

    /// <summary>Extracts the exposed shell of an <see cref="OctreeSpan"/> directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryFromOctreeShell(
        OctreeSpan source,
        Span<uint> destinationWords,
        out int wordsWritten,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected)
    {
        bool ok = Tree64OctreeV1Converters.TryFromOctreeShell(source, MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, connectivity);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>Extracts only the exposed shell of a dense <see cref="uint"/> volume into an owned <see cref="Tree64"/>.</summary>
    public static Tree64 FromDenseShell(
        int levels,
        ReadOnlySpan<uint> values,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        new(Tree64<uint>.FromDenseShell(levels, values, layout, connectivity));

    /// <summary>Encodes a dense <see cref="uint"/> volume directly into caller-owned bytes.</summary>
    public static bool TryBuild(
        ReadOnlySpan<uint> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0) =>
        Tree64<uint>.TryBuild(values, levels, destination, out bytesWritten, layout, minLeafLevel);

    /// <summary>Encodes a dense <see cref="uint"/> volume directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuild(
        ReadOnlySpan<uint> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        int minLeafLevel = 0) =>
        Tree64<uint>.TryBuild(values, levels, destinationWords, out wordsWritten, layout, minLeafLevel);

    /// <summary>Extracts the exposed shell of a dense <see cref="uint"/> volume directly into caller-owned bytes.</summary>
    public static bool TryBuildShell(
        ReadOnlySpan<uint> values,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64<uint>.TryBuildShell(values, levels, destination, out bytesWritten, layout, connectivity);

    /// <summary>Extracts the exposed shell of a dense <see cref="uint"/> volume directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildShell(
        ReadOnlySpan<uint> values,
        int levels,
        Span<uint> destinationWords,
        out int wordsWritten,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        Tree64<uint>.TryBuildShell(values, levels, destinationWords, out wordsWritten, layout, connectivity);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down directly into caller-owned bytes.</summary>
    public static bool TryBuildTopDown<TSampler>(int levels, ref TSampler sampler, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDown(levels, ref sampler, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down directly into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDown<TSampler>(int levels, ref TSampler sampler, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDown(levels, ref sampler, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel into caller-owned bytes.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(int levels, TSampler sampler, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDownParallel(levels, sampler, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(int levels, TSampler sampler, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDownParallel(levels, sampler, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task sampler instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDownParallel(levels, samplerFactory, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task sampler instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64Sampler<uint> =>
        Tree64<uint>.TryBuildTopDownParallel(levels, samplerFactory, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down using an <see cref="ITree64FastSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFast<TSampler>(int levels, ref TSampler sampler, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFast(levels, ref sampler, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down using an <see cref="ITree64FastSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFast<TSampler>(int levels, ref TSampler sampler, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFast(levels, ref sampler, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(int levels, TSampler sampler, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFastParallel(levels, sampler, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using an <see cref="ITree64FastSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(int levels, TSampler sampler, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFastParallel(levels, sampler, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task <see cref="ITree64FastSampler{T}"/> instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFastParallel(levels, samplerFactory, destination, out bytesWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task <see cref="ITree64FastSampler{T}"/> instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownFastParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<uint> destinationWords, out int wordsWritten)
        where TSampler : struct, ITree64FastSampler<uint> =>
        Tree64<uint>.TryBuildTopDownFastParallel(levels, samplerFactory, destinationWords, out wordsWritten);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down using an <see cref="ITree64BatchSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatch<TSampler>(int levels, ref TSampler sampler, Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatch(levels, ref sampler, destination, out bytesWritten, options);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down using an <see cref="ITree64BatchSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatch<TSampler>(int levels, ref TSampler sampler, Span<uint> destinationWords, out int wordsWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatch(levels, ref sampler, destinationWords, out wordsWritten, options);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(int levels, TSampler sampler, Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatchParallel(levels, sampler, destination, out bytesWritten, options);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using an <see cref="ITree64BatchSampler{T}"/> into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(int levels, TSampler sampler, Span<uint> destinationWords, out int wordsWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatchParallel(levels, sampler, destinationWords, out wordsWritten, options);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task <see cref="ITree64BatchSampler{T}"/> instances into caller-owned bytes.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatchParallel(levels, samplerFactory, destination, out bytesWritten, options);

    /// <summary>Encodes a <see cref="uint"/> 64-tree top-down in parallel using per-task <see cref="ITree64BatchSampler{T}"/> instances into a caller-owned 32-bit word buffer.</summary>
    public static bool TryBuildTopDownBatchParallel<TSampler>(int levels, Func<TSampler> samplerFactory, Span<uint> destinationWords, out int wordsWritten, Tree64BuildOptions options = default)
        where TSampler : struct, ITree64BatchSampler<uint> =>
        Tree64<uint>.TryBuildTopDownBatchParallel(levels, samplerFactory, destinationWords, out wordsWritten, options);

    /// <summary>Gets the upper-bound byte capacity required for any <see cref="Tree64"/> at the given depth.</summary>
    public static int GetMaximumSize(int levels) => Tree64<uint>.GetMaximumSize(levels);

    /// <summary>Gets the upper-bound 32-bit word capacity required for any <see cref="Tree64"/> at the given depth.</summary>
    public static int GetMaximumWordCount(int levels) => Tree64<uint>.GetMaximumWordCount(levels);

    /// <summary>Gets whether this tree is built.</summary>
    public bool IsBuilt => _inner.IsBuilt;
    /// <summary>Gets the binary wire format version of the current snapshot (<see cref="Tree64FormatVersion.V1"/> or <see cref="Tree64FormatVersion.V2"/>).</summary>
    public Tree64FormatVersion EncodingVersion => _inner.EncodingVersion;
    /// <summary>Gets the log2 side length.</summary>
    public int Levels => _inner.Levels;
    /// <summary>Gets the voxel count per axis.</summary>
    public int SideLength => _inner.SideLength;
    /// <summary>Gets the total logical voxel count.</summary>
    public long LongCount => _inner.LongCount;
    /// <summary>Gets the encoded byte length.</summary>
    public int EncodedLength => _inner.EncodedLength;
    /// <summary>Gets the immutable encoded bytes.</summary>
    public ReadOnlyMemory<byte> Data => _inner.Data;
    /// <summary>Gets the underlying generic <see cref="Tree64{T}"/> instance.</summary>
    public Tree64<uint> AsGeneric() => _inner;
    /// <summary>Gets a zero-allocation span view.</summary>
    public Tree64Span AsSpan() => new(_inner.AsSpan());
    /// <summary>Gets the encoded 32-bit words.</summary>
    public ReadOnlySpan<uint> AsWords() => _inner.AsWords();
    /// <summary>Replaces with an empty volume.</summary>
    public void BuildEmpty() => _inner.BuildEmpty();
    /// <summary>Replaces with a uniform volume.</summary>
    public void BuildUniform(uint value) => _inner.BuildUniform(value);
    /// <summary>Builds from a dense volume.</summary>
    public void Build(ReadOnlySpan<uint> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        _inner.Build(values, layout, minLeafLevel);
    /// <summary>Builds from a dense volume with explicit execution and binary format options.</summary>
    public void Build(ReadOnlySpan<uint> values, Tree64BuildOptions options, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        _inner.Build(values, options, layout, minLeafLevel);
    /// <summary>Encodes a dense volume directly into caller-owned bytes with explicit execution and binary format options.</summary>
    public static bool TryBuild(
        ReadOnlySpan<uint> values, int levels, Span<byte> destination, out int bytesWritten,
        Tree64BuildOptions options, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        Tree64<uint>.TryBuild(values, levels, destination, out bytesWritten, options, layout, minLeafLevel);
    /// <summary>Builds keeping only the exposed voxel shell of a dense volume.</summary>
    public void BuildShell(
        ReadOnlySpan<uint> values,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear,
        Tree64ShellConnectivity connectivity = Tree64ShellConnectivity.SixConnected) =>
        _inner.BuildShell(values, layout, connectivity);
    /// <summary>Builds top-down directly from a procedural classifier.</summary>
    public void BuildTopDown<TSampler>(ref TSampler sampler) where TSampler : struct, ITree64Sampler<uint> =>
        _inner.BuildTopDown(ref sampler);
    /// <summary>Builds top-down in parallel across active root sub-cubes.</summary>
    public void BuildTopDownParallel<TSampler>(TSampler sampler) where TSampler : struct, ITree64Sampler<uint> =>
        _inner.BuildTopDownParallel(sampler);
    /// <summary>Builds top-down in parallel using per-task sampler instances.</summary>
    public void BuildTopDownParallel<TSampler>(Func<TSampler> samplerFactory) where TSampler : struct, ITree64Sampler<uint> =>
        _inner.BuildTopDownParallel(samplerFactory);
    /// <summary>Builds top-down using an <see cref="ITree64FastSampler{T}"/>.</summary>
    public void BuildTopDownFast<TSampler>(ref TSampler sampler) where TSampler : struct, ITree64FastSampler<uint> =>
        _inner.BuildTopDownFast(ref sampler);
    /// <summary>Builds top-down in parallel using an <see cref="ITree64FastSampler{T}"/>.</summary>
    public void BuildTopDownFastParallel<TSampler>(TSampler sampler) where TSampler : struct, ITree64FastSampler<uint> =>
        _inner.BuildTopDownFastParallel(sampler);
    /// <summary>Builds top-down in parallel using per-task <see cref="ITree64FastSampler{T}"/> instances.</summary>
    public void BuildTopDownFastParallel<TSampler>(Func<TSampler> samplerFactory) where TSampler : struct, ITree64FastSampler<uint> =>
        _inner.BuildTopDownFastParallel(samplerFactory);
    /// <summary>Builds top-down using a batched SIMD <see cref="ITree64BatchSampler{T}"/>.</summary>
    public void BuildTopDownBatch<TSampler>(ref TSampler sampler, Tree64BuildOptions options = default) where TSampler : struct, ITree64BatchSampler<uint> =>
        _inner.BuildTopDownBatch(ref sampler, options);
    /// <summary>Builds top-down in parallel using a batched SIMD <see cref="ITree64BatchSampler{T}"/>.</summary>
    public void BuildTopDownBatchParallel<TSampler>(TSampler sampler, Tree64BuildOptions options = default) where TSampler : struct, ITree64BatchSampler<uint> =>
        _inner.BuildTopDownBatchParallel(sampler, options);
    /// <summary>Builds top-down in parallel using per-task <see cref="ITree64BatchSampler{T}"/> instances.</summary>
    public void BuildTopDownBatchParallel<TSampler>(Func<TSampler> samplerFactory, Tree64BuildOptions options = default) where TSampler : struct, ITree64BatchSampler<uint> =>
        _inner.BuildTopDownBatchParallel(samplerFactory, options);
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint this[int x, int y, int z] => _inner[x, y, z];
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z) => _inner.Get(x, y, z);
    /// <summary>Gets the voxel value and leaf LOD level at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z, out int lodLevel) => _inner.Get(x, y, z, out lodLevel);
    /// <summary>Returns a new <see cref="Tree64"/> with one voxel patched via O(depth) copy-on-write.</summary>
    public Tree64 WithVoxel(int x, int y, int z, uint value) => new(_inner.WithVoxel(x, y, z, value));
    /// <summary>Returns a new <see cref="Tree64"/> with one 4x4x4 brick patched via O(depth) copy-on-write.</summary>
    public Tree64 WithBrick4x4x4(int brickX, int brickY, int brickZ, ReadOnlySpan<uint> brick64) =>
        new(_inner.WithBrick4x4x4(brickX, brickY, brickZ, brick64));
    /// <summary>Expands into a dense buffer.</summary>
    public void CopyTo(Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) => _inner.CopyTo(destination, layout);
    /// <summary>Expands into a dense buffer with explicit execution options.</summary>
    public void CopyTo(Span<uint> destination, DenseVoxelLayout layout, Tree64BuildOptions options) => _inner.CopyTo(destination, layout, options);
    /// <summary>Converts this 64-tree into an 8-way <see cref="Octree{T}"/>.</summary>
    public Octree<uint> ToOctree(Tree64BuildOptions options = default) => _inner.ToOctree(options);
    /// <summary>Converts this 64-tree directly into caller-owned <see cref="Octree{T}"/> v2 bytes without allocating a result array.</summary>
    public bool TryToOctree(Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default) =>
        _inner.TryToOctree(destination, out bytesWritten, options);
    /// <summary>Reads a batch of voxel coordinates.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<uint> destination) =>
        _inner.GetBatch(xs, ys, zs, destination);
    /// <summary>Reads a batch of voxel coordinates and their leaf LOD levels.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<uint> destination, Span<int> lodLevels) =>
        _inner.GetBatch(xs, ys, zs, destination, lodLevels);
    /// <summary>Extracts an axis-aligned sub-box in linear XYZ order directly from sparse nodes.</summary>
    public void CopyRegion(int minX, int minY, int minZ, int sizeX, int sizeY, int sizeZ, Span<uint> destination) =>
        _inner.CopyRegion(minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
    /// <summary>Casts a ray through the sparse 64-tree.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Tree64RayHit<uint> hit) =>
        _inner.Raycast(origin, direction, maxDistance, out hit);
    /// <summary>Casts a batch of rays through the sparse 64-tree, returning the number of hits.</summary>
    public int RaycastBatch(
        ReadOnlySpan<Vector3> origins, ReadOnlySpan<Vector3> directions, float maxDistance,
        Span<Tree64RayHit<uint>> hits, Span<bool> hitMask) =>
        _inner.RaycastBatch(origins, directions, maxDistance, hits, hitMask);
    /// <summary>Casts an SoA batch of rays with AVX2 AABB pre-culling and multi-core partitioning.</summary>
    public int RaycastBatch(
        ReadOnlySpan<float> originX, ReadOnlySpan<float> originY, ReadOnlySpan<float> originZ,
        ReadOnlySpan<float> dirX, ReadOnlySpan<float> dirY, ReadOnlySpan<float> dirZ,
        float maxDistance, Span<Tree64RayHit<uint>> hits, Span<bool> hitMask) =>
        _inner.RaycastBatch(originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask);
}
