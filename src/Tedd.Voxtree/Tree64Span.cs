using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>
/// A stack-only, allocation-free view over a serialized word-aligned 64-tree (<see cref="Tree64{T}"/>),
/// transparently supporting both Binary Format v1 (24-byte uniform nodes) and Binary Format v2
/// (32-byte cache-line-aligned internal nodes + 16-byte cache-line-aligned leaf nodes).
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type occupying 1, 2, 4, 8, or 16 bytes.</typeparam>
public readonly ref struct Tree64Span<T> where T : unmanaged
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly int _levels;
    private readonly byte _formatVersion;
    private readonly Tree64StorageKind _kind;
    private readonly uint _nodeCount;           // V1: total NodeCount; V2: InternalNodeCount
    private readonly uint _leafNodeCount;       // V1: 0; V2: LeafNodeCount
    private readonly uint _leafNodesByteOffset; // V1: 0; V2: LeafNodesByteOffset
    private readonly uint _valueCount;
    private readonly uint _valuesByteOffset;
    private readonly bool _trusted;

    /// <summary>Creates a view over an exact serialized 64-tree slice (Format v1 or v2), validating its header.</summary>
    /// <exception cref="FormatException">The header is malformed or uses a different value width.</exception>
    public Tree64Span(ReadOnlySpan<byte> data)
    {
        VoxelType<T>.Validate();
        if (!Tree64Codec.TryReadHeaderAny(data, VoxelType<T>.SizeCode, out _formatVersion, out _levels, out _kind,
                out _nodeCount, out _leafNodeCount, out _leafNodesByteOffset, out _valueCount, out _valuesByteOffset))
            throw new FormatException("The Tree64 header is malformed or incompatible with the requested type.");

        _data = data;
        _trusted = false;
    }

    /// <summary>Creates a view over a 32-bit word buffer (such as a GPU storage buffer).</summary>
    public Tree64Span(ReadOnlySpan<uint> words)
        : this(MemoryMarshal.AsBytes(words)) { }

    internal Tree64Span(
        ReadOnlySpan<byte> data,
        byte formatVersion,
        int levels,
        Tree64StorageKind kind,
        uint nodeCount,
        uint leafNodeCount,
        uint leafNodesByteOffset,
        uint valueCount,
        uint valuesByteOffset,
        bool trusted)
    {
        _data = data;
        _formatVersion = formatVersion;
        _levels = levels;
        _kind = kind;
        _nodeCount = nodeCount;
        _leafNodeCount = leafNodeCount;
        _leafNodesByteOffset = leafNodesByteOffset;
        _valueCount = valueCount;
        _valuesByteOffset = valuesByteOffset;
        _trusted = trusted;
    }

    /// <summary>Attempts to create a fully validated view without throwing on malformed input.</summary>
    public static bool TryCreate(ReadOnlySpan<byte> data, out Tree64Span<T> view)
    {
        VoxelType<T>.Validate();
        if (Tree64Codec<T>.IsWellFormed(data, out int levels, out var kind))
        {
            Tree64Codec.TryReadHeaderAny(data, VoxelType<T>.SizeCode, out byte ver, out _, out _,
                out uint nodeCount, out uint leafCount, out uint leafOffset, out uint valueCount, out uint valuesOffset);
            view = new Tree64Span<T>(data, ver, levels, kind, nodeCount, leafCount, leafOffset, valueCount, valuesOffset, trusted: true);
            return true;
        }
        view = default;
        return false;
    }

    /// <summary>
    /// Creates a trusted view over an already-verified byte buffer (Format v1 or v2) using O(1) header and length checks,
    /// bypassing the O(nodes + values) full topology walk on construction and subsequent queries.
    /// </summary>
    /// <exception cref="FormatException">The header or top-level byte bounds are invalid.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Tree64Span<T> CreateTrusted(ReadOnlySpan<byte> data)
    {
        VoxelType<T>.Validate();
        if (!Tree64Codec.TryReadTrustedHeaderAny(data, VoxelType<T>.SizeCode, Unsafe.SizeOf<T>(),
                out byte ver, out int levels, out var kind,
                out uint nodeCount, out uint leafCount, out uint leafOffset, out uint valueCount, out uint valuesOffset))
            Tree64ThrowHelper.ThrowMalformed();
        return new Tree64Span<T>(data, ver, levels, kind, nodeCount, leafCount, leafOffset, valueCount, valuesOffset, trusted: true);
    }

    /// <summary>Creates a trusted view over an already-verified 32-bit word buffer (e.g. a mapped GPU SSBO) using O(1) header checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Tree64Span<T> CreateTrusted(ReadOnlySpan<uint> words) =>
        CreateTrusted(MemoryMarshal.AsBytes(words));

    /// <summary>Attempts to create a trusted view over an already-verified byte buffer using O(1) header and length checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreateTrusted(ReadOnlySpan<byte> data, out Tree64Span<T> view)
    {
        VoxelType<T>.Validate();
        if (Tree64Codec.TryReadTrustedHeaderAny(data, VoxelType<T>.SizeCode, Unsafe.SizeOf<T>(),
                out byte ver, out int levels, out var kind,
                out uint nodeCount, out uint leafCount, out uint leafOffset, out uint valueCount, out uint valuesOffset))
        {
            view = new Tree64Span<T>(data, ver, levels, kind, nodeCount, leafCount, leafOffset, valueCount, valuesOffset, trusted: true);
            return true;
        }
        view = default;
        return false;
    }

    /// <summary>Attempts to create a trusted view over an already-verified 32-bit word buffer using O(1) header checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreateTrusted(ReadOnlySpan<uint> words, out Tree64Span<T> view) =>
        TryCreateTrusted(MemoryMarshal.AsBytes(words), out view);

    /// <summary>Gets whether this view wraps a valid header.</summary>
    public bool IsValid => !_data.IsEmpty;

    /// <summary>Gets the binary wire format version of the underlying packet (<see cref="Tree64FormatVersion.V1"/> or <see cref="Tree64FormatVersion.V2"/>).</summary>
    public Tree64FormatVersion EncodingVersion => _formatVersion == Tree64Codec.FormatVersionV2 ? Tree64FormatVersion.V2 : Tree64FormatVersion.V1;

    /// <summary>Gets the log2 side length (<c>0..10</c>, where <c>SideLength == 1 &lt;&lt; Levels</c>).</summary>
    public int Levels => _levels;

    /// <summary>Gets the voxel count along one axis (<c>1 &lt;&lt; Levels</c>).</summary>
    public int SideLength => 1 << _levels;

    /// <summary>Gets the total logical voxel count (<c>SideLength^3</c>) as a 64-bit integer.</summary>
    public long LongCount => 1L << (_levels * 3);

    /// <summary>Gets the top-level storage kind.</summary>
    public Tree64StorageKind StorageKind => _kind;

    /// <summary>Gets the total number of tree nodes (for v2: <see cref="InternalNodeCount"/> + <see cref="LeafNodeCount"/>).</summary>
    public int NodeCount => (int)(_nodeCount + _leafNodeCount);

    /// <summary>Gets the number of 32-byte internal nodes in Format v2 (or total nodes in Format v1).</summary>
    public int InternalNodeCount => (int)_nodeCount;

    /// <summary>Gets the number of 16-byte leaf nodes in Format v2 (or 0 in Format v1).</summary>
    public int LeafNodeCount => (int)_leafNodeCount;

    internal uint LeafNodesByteOffsetInternal => _leafNodesByteOffset;

    /// <summary>Gets the number of stored <typeparamref name="T"/> values in the value table.</summary>
    public int ValueCount => (int)_valueCount;

    /// <summary>Gets the byte offset to the start of the <typeparamref name="T"/> value table.</summary>
    public int ValuesByteOffset => (int)_valuesByteOffset;

    /// <summary>Gets the exact encoded byte length (always a multiple of 4).</summary>
    public int EncodedLength => _data.Length;

    /// <summary>Gets the raw encoded bytes without copying.</summary>
    public ReadOnlySpan<byte> Data => _data;

    /// <summary>Reinterprets the encoded buffer as 32-bit unsigned words for direct GPU storage-buffer upload.</summary>
    public ReadOnlySpan<uint> AsWords() => MemoryMarshal.Cast<byte, uint>(_data);

    /// <summary>Validates the complete tree topology, bitmasks, and payload bounds.</summary>
    public bool IsWellFormed() => IsValid && (_trusted || Tree64Codec<T>.IsWellFormed(_data, out _, out _));

    /// <summary>Returns whether <c>(x, y, z)</c> lies inside <c>[0, SideLength)^3</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int x, int y, int z) => (uint)(x | y | z) < (uint)(1 << _levels);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public T this[int x, int y, int z] => Get(x, y, z);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z) => Get(x, y, z, out _);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c> and the log2 side length of the leaf containing it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z, out int lodLevel)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if ((uint)(x | y | z) >= (uint)(1 << _levels))
            Tree64ThrowHelper.ThrowCoordsOutOfRange();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();

        return _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.GetTrustedV2(ref MemoryMarshal.GetReference(_data), _levels, _kind, _leafNodesByteOffset, _valuesByteOffset, x, y, z, out lodLevel)
            : Tree64Codec<T>.GetTrusted(ref MemoryMarshal.GetReference(_data), _levels, _kind, _valuesByteOffset, x, y, z, out lodLevel);
    }

    /// <summary>Gets the stored leaf LOD level at <c>(x, y, z)</c> and outputs its value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetLod(int x, int y, int z, out T value)
    {
        value = Get(x, y, z, out int lod);
        return lod;
    }

    /// <summary>Attempts to read a voxel value and its leaf LOD level without throwing.</summary>
    public bool TryGet(int x, int y, int z, out T value, out int lodLevel)
    {
        value = default;
        lodLevel = 0;
        if (!IsValid || !Contains(x, y, z))
            return false;
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            return false;
        value = _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.GetTrustedV2(ref MemoryMarshal.GetReference(_data), _levels, _kind, _leafNodesByteOffset, _valuesByteOffset, x, y, z, out lodLevel)
            : Tree64Codec<T>.GetTrusted(_data, _levels, _kind, _valuesByteOffset, x, y, z, out lodLevel);
        return true;
    }

    /// <summary>Expands the tree into a dense buffer in the requested axis, Brick4x4x4, or Morton layout (requires <c>Levels &lt;= 9</c>).</summary>
    public void CopyTo(Span<T> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        if (_formatVersion == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.CopyToFastV2(_data, _levels, _kind, _leafNodesByteOffset, _valuesByteOffset, destination, layout);
        else
            Tree64Codec<T>.CopyTo(_data, _levels, _kind, _valuesByteOffset, destination, layout);
    }

    /// <summary>Expands the tree into a dense buffer with explicit execution options.</summary>
    public void CopyTo(Span<T> destination, DenseVoxelLayout layout, Tree64BuildOptions options)
    {
        using var _ = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        CopyTo(destination, layout);
    }

    /// <summary>Converts this 64-tree directly into caller-owned <see cref="Octree{T}"/> v2 bytes without allocating a result array.</summary>
    public bool TryToOctree(Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        using var dopScope = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.TryToOctreeV2FromPacketV2(_data, _levels, _kind, _leafNodesByteOffset, _valuesByteOffset, destination, out bytesWritten)
            : Tree64Codec<T>.TryToOctreeV2(_data, _levels, _kind, _valuesByteOffset, destination, out bytesWritten);
    }

    /// <summary>Reads a batch of voxel coordinates with a single validation pass, brick caching, and 4-way interleaved traversal.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<T> destination)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        if (_formatVersion == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.GetBatchTrustedV2(ref MemoryMarshal.GetReference(_data), _levels, _kind, _leafNodesByteOffset, _valuesByteOffset,
                xs, ys, zs, destination, Span<int>.Empty, writeLod: false);
        else
            Tree64Codec<T>.GetBatchTrusted(ref MemoryMarshal.GetReference(_data), _levels, _kind, _valuesByteOffset,
                xs, ys, zs, destination, Span<int>.Empty, writeLod: false);
    }

    /// <summary>Reads a batch of voxel coordinates and their stored leaf LOD levels.</summary>
    public void GetBatch(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, ReadOnlySpan<int> zs, Span<T> destination, Span<int> lodLevels)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        if (_formatVersion == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.GetBatchTrustedV2(ref MemoryMarshal.GetReference(_data), _levels, _kind, _leafNodesByteOffset, _valuesByteOffset,
                xs, ys, zs, destination, lodLevels, writeLod: true);
        else
            Tree64Codec<T>.GetBatchTrusted(ref MemoryMarshal.GetReference(_data), _levels, _kind, _valuesByteOffset,
                xs, ys, zs, destination, lodLevels, writeLod: true);
    }

    /// <summary>Extracts an axis-aligned sub-box in linear XYZ order directly from sparse nodes.</summary>
    public void CopyRegion(int minX, int minY, int minZ, int sizeX, int sizeY, int sizeZ, Span<T> destination)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        if (_formatVersion == Tree64Codec.FormatVersionV2)
            Tree64Codec<T>.CopyRegionTrustedV2(_data, _levels, _kind, _leafNodesByteOffset, _valuesByteOffset,
                minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
        else
            Tree64Codec<T>.CopyRegionTrusted(_data, _levels, _kind, _valuesByteOffset,
                minX, minY, minZ, sizeX, sizeY, sizeZ, destination);
    }

    /// <summary>
    /// Casts a ray in voxel coordinates (<c>[0, SideLength)^3</c>) through the sparse 64-tree using hierarchical DDA,
    /// skipping empty <c>4^k</c> regions in O(1) and stopping at the first non-zero fine or coarse-LOD leaf.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Tree64RayHit<T> hit)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        return _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastV2(ref MemoryMarshal.GetReference(_data), _levels, _kind, _leafNodesByteOffset, _valuesByteOffset, origin, direction, maxDistance, out hit)
            : Tree64Codec<T>.Raycast(ref MemoryMarshal.GetReference(_data), _levels, _kind, _valuesByteOffset, origin, direction, maxDistance, out hit);
    }

    /// <summary>Casts a batch of rays through this 64-tree, returning the number of hits.</summary>
    public int RaycastBatch(
        ReadOnlySpan<Vector3> origins,
        ReadOnlySpan<Vector3> directions,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        return _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastBatchAosTrustedV2(_data, _levels, _kind, _leafNodesByteOffset, _valuesByteOffset,
                origins, directions, maxDistance, hits, hitMask)
            : Tree64Codec<T>.RaycastBatchAosTrusted(_data, _levels, _kind, _valuesByteOffset,
                origins, directions, maxDistance, hits, hitMask);
    }

    /// <summary>Casts an SoA batch of rays with AVX2 8-wide AABB pre-culling and multi-core partitioning, returning the number of hits.</summary>
    public int RaycastBatch(
        ReadOnlySpan<float> originX, ReadOnlySpan<float> originY, ReadOnlySpan<float> originZ,
        ReadOnlySpan<float> dirX, ReadOnlySpan<float> dirY, ReadOnlySpan<float> dirZ,
        float maxDistance,
        Span<Tree64RayHit<T>> hits,
        Span<bool> hitMask)
    {
        if (_data.IsEmpty)
            Tree64ThrowHelper.ThrowSpanUninitialized();
        if (!_trusted && !Tree64Codec<T>.IsWellFormed(_data, out _, out _))
            Tree64ThrowHelper.ThrowMalformed();
        return _formatVersion == Tree64Codec.FormatVersionV2
            ? Tree64Codec<T>.RaycastBatchSoaTrustedV2(_data, _levels, _kind, _leafNodesByteOffset, _valuesByteOffset,
                originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask)
            : Tree64Codec<T>.RaycastBatchSoaTrusted(_data, _levels, _kind, _valuesByteOffset,
                originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask);
    }
}

/// <summary>
/// Convenience <see cref="uint"/> specialization of <see cref="Tree64Span{T}"/>.
/// </summary>
public readonly ref struct Tree64Span
{
    private readonly Tree64Span<uint> _inner;

    /// <summary>Creates a validated <see cref="uint"/> 64-tree view over encoded bytes.</summary>
    public Tree64Span(ReadOnlySpan<byte> data) => _inner = new Tree64Span<uint>(data);

    /// <summary>Creates a validated <see cref="uint"/> 64-tree view over 32-bit words.</summary>
    public Tree64Span(ReadOnlySpan<uint> words) => _inner = new Tree64Span<uint>(words);

    internal Tree64Span(Tree64Span<uint> inner) => _inner = inner;

    /// <summary>Creates a trusted <see cref="uint"/> 64-tree view using O(1) header and length checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Tree64Span CreateTrusted(ReadOnlySpan<byte> data) => new(Tree64Span<uint>.CreateTrusted(data));

    /// <summary>Creates a trusted <see cref="uint"/> 64-tree view over 32-bit words using O(1) header checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Tree64Span CreateTrusted(ReadOnlySpan<uint> words) => new(Tree64Span<uint>.CreateTrusted(words));

    /// <summary>Attempts to create a trusted <see cref="uint"/> 64-tree view using O(1) header and length checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreateTrusted(ReadOnlySpan<byte> data, out Tree64Span view)
    {
        if (Tree64Span<uint>.TryCreateTrusted(data, out var inner))
        {
            view = new Tree64Span(inner);
            return true;
        }
        view = default;
        return false;
    }

    /// <summary>Attempts to create a trusted <see cref="uint"/> 64-tree view over 32-bit words using O(1) header checks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreateTrusted(ReadOnlySpan<uint> words, out Tree64Span view) =>
        TryCreateTrusted(MemoryMarshal.AsBytes(words), out view);

    /// <summary>Gets whether this view is initialized.</summary>
    public bool IsValid => _inner.IsValid;
    /// <summary>Gets the binary wire format version (<see cref="Tree64FormatVersion.V1"/> or <see cref="Tree64FormatVersion.V2"/>).</summary>
    public Tree64FormatVersion EncodingVersion => _inner.EncodingVersion;
    /// <summary>Gets the log2 side length.</summary>
    public int Levels => _inner.Levels;
    /// <summary>Gets the voxel count per axis.</summary>
    public int SideLength => _inner.SideLength;
    /// <summary>Gets the total logical voxel count.</summary>
    public long LongCount => _inner.LongCount;
    /// <summary>Gets the storage kind.</summary>
    public Tree64StorageKind StorageKind => _inner.StorageKind;
    /// <summary>Gets the total node count.</summary>
    public int NodeCount => _inner.NodeCount;
    /// <summary>Gets the Format v2 internal node count (or total nodes in v1).</summary>
    public int InternalNodeCount => _inner.InternalNodeCount;
    /// <summary>Gets the Format v2 leaf node count (or 0 in v1).</summary>
    public int LeafNodeCount => _inner.LeafNodeCount;
    /// <summary>Gets the stored value count.</summary>
    public int ValueCount => _inner.ValueCount;
    /// <summary>Gets the exact encoded byte length.</summary>
    public int EncodedLength => _inner.EncodedLength;
    /// <summary>Gets the raw encoded bytes.</summary>
    public ReadOnlySpan<byte> Data => _inner.Data;
    /// <summary>Gets the encoded 32-bit words.</summary>
    public ReadOnlySpan<uint> AsWords() => _inner.AsWords();
    /// <summary>Gets the underlying generic view.</summary>
    public Tree64Span<uint> AsGeneric() => _inner;
    /// <summary>Validates the complete tree structure.</summary>
    public bool IsWellFormed() => _inner.IsWellFormed();
    /// <summary>Returns whether coordinates lie inside the volume.</summary>
    public bool Contains(int x, int y, int z) => _inner.Contains(x, y, z);
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint this[int x, int y, int z] => _inner[x, y, z];
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z) => _inner.Get(x, y, z);
    /// <summary>Gets the voxel value and leaf LOD level at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z, out int lodLevel) => _inner.Get(x, y, z, out lodLevel);
    /// <summary>Gets the leaf LOD level and outputs the voxel value.</summary>
    public int GetLod(int x, int y, int z, out uint value) => _inner.GetLod(x, y, z, out value);
    /// <summary>Expands into a dense buffer.</summary>
    public void CopyTo(Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) => _inner.CopyTo(destination, layout);
    /// <summary>Expands into a dense buffer with explicit execution options.</summary>
    public void CopyTo(Span<uint> destination, DenseVoxelLayout layout, Tree64BuildOptions options) => _inner.CopyTo(destination, layout, options);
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
    /// <summary>Casts a batch of rays through the sparse 64-tree.</summary>
    public int RaycastBatch(
        ReadOnlySpan<Vector3> origins, ReadOnlySpan<Vector3> directions, float maxDistance,
        Span<Tree64RayHit<uint>> hits, Span<bool> hitMask) =>
        _inner.RaycastBatch(origins, directions, maxDistance, hits, hitMask);
    /// <summary>Casts an SoA batch of rays through the sparse 64-tree.</summary>
    public int RaycastBatch(
        ReadOnlySpan<float> originX, ReadOnlySpan<float> originY, ReadOnlySpan<float> originZ,
        ReadOnlySpan<float> dirX, ReadOnlySpan<float> dirY, ReadOnlySpan<float> dirZ,
        float maxDistance, Span<Tree64RayHit<uint>> hits, Span<bool> hitMask) =>
        _inner.RaycastBatch(originX, originY, originZ, dirX, dirY, dirZ, maxDistance, hits, hitMask);
}
