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

    private readonly int _levels;
    private byte[] _data = Array.Empty<byte>();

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
        Volatile.Write(ref tree._data, encoded.ToArray());
        return tree;
    }

    /// <summary>Validates and wraps an already encoded 32-bit word buffer (such as a Vulkan storage buffer).</summary>
    public static Tree64<T> FromEncodedWords(ReadOnlySpan<uint> words) =>
        FromEncoded(MemoryMarshal.AsBytes(words));

    /// <summary>Converts an existing 8-way <see cref="Octree{T}"/> sparsely into a word-aligned <see cref="Tree64{T}"/> without dense expansion.</summary>
    public static Tree64<T> FromOctree(Octree<T> source)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        var tree = new Tree64<T>(source.Levels);
        Volatile.Write(ref tree._data, Tree64Codec<T>.FromOctreeOwned(source));
        return tree;
    }

    /// <summary>Gets whether this instance contains a completed build.</summary>
    public bool IsBuilt => Volatile.Read(ref _data).Length != 0;

    /// <summary>Gets the log2 side length (<c>0..10</c>).</summary>
    public int Levels => _levels;

    /// <summary>Gets the voxel count per axis (<c>1 &lt;&lt; Levels</c>).</summary>
    public int SideLength => 1 << _levels;

    /// <summary>Gets the total logical voxel count (<c>SideLength^3</c>) as a 64-bit integer.</summary>
    public long LongCount => 1L << (_levels * 3);

    /// <summary>Gets the encoded byte count, or zero before the first build.</summary>
    public int EncodedLength => Volatile.Read(ref _data).Length;

    /// <summary>Gets the immutable word-aligned encoded bytes.</summary>
    public ReadOnlyMemory<byte> Data => Volatile.Read(ref _data);

    /// <summary>Returns a trusted zero-allocation span view over the current snapshot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Tree64Span<T> AsSpan()
    {
        var encoded = Volatile.Read(ref _data);
        if (encoded.Length == 0)
            throw new InvalidOperationException("The Tree64 instance has not been built.");
        Tree64Codec.TryReadHeader(encoded, VoxelType<T>.SizeCode, out int lv, out var kind,
            out uint nc, out uint vc, out uint vo);
        return new Tree64Span<T>(encoded, lv, kind, nc, vc, vo, trusted: true);
    }

    /// <summary>Returns the current snapshot as 32-bit words ready for direct GPU upload.</summary>
    public ReadOnlySpan<uint> AsWords() => AsSpan().AsWords();

    /// <summary>Replaces this tree with an empty (<c>default(T)</c>) volume (16 bytes).</summary>
    public void BuildEmpty() => BuildUniform(default);

    /// <summary>Replaces this tree with one uniform value throughout the volume.</summary>
    public void BuildUniform(T value) =>
        Volatile.Write(ref _data, Tree64Codec<T>.BuildUniformOwned(value, _levels));

    /// <summary>Builds this 64-tree from a dense volume, optionally stopping subdivision at <paramref name="minLeafLevel"/> for coarse LOD.</summary>
    public void Build(ReadOnlySpan<T> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear, int minLeafLevel = 0) =>
        Volatile.Write(ref _data, Tree64Codec<T>.BuildFromDenseOwned(values, _levels, layout, minLeafLevel));

    /// <summary>
    /// Builds this 64-tree top-down directly from a procedural classifier without allocating or evaluating a dense voxel buffer,
    /// automatically collapsing uniform and empty subtrees bottom-up.
    /// </summary>
    public void BuildTopDown<TSampler>(ref TSampler sampler)
        where TSampler : struct, ITree64Sampler<T> =>
        Volatile.Write(ref _data, Tree64Codec<T>.BuildTopDownOwned(_levels, ref sampler));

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

    /// <summary>Gets the upper-bound byte capacity required for any <see cref="Tree64{T}"/> at the given depth.</summary>
    public static int GetMaximumSize(int levels) => Tree64Codec<T>.GetMaximumSize(levels);

    /// <summary>Gets the exact byte size of a uniform (or empty) volume.</summary>
    public static int GetUniformSize(T value, int levels) => Tree64Codec<T>.GetUniformSize(in value, levels);

    /// <summary>Encodes a uniform (or empty) volume into caller-owned memory without allocation.</summary>
    public static bool TryBuildUniform(T value, int levels, Span<byte> destination, out int bytesWritten) =>
        Tree64Codec<T>.TryBuildUniform(value, levels, destination, out bytesWritten);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public T this[int x, int y, int z] => Get(x, y, z);

    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z) => AsSpan().Get(x, y, z, out _);

    /// <summary>Gets the voxel value and leaf LOD level at <c>(x, y, z)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z, out int lodLevel) => AsSpan().Get(x, y, z, out lodLevel);

    /// <summary>Gets the leaf LOD level at <c>(x, y, z)</c> and outputs its value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetLod(int x, int y, int z, out T value) => AsSpan().GetLod(x, y, z, out value);

    /// <summary>Attempts to read a voxel value and leaf LOD level without throwing.</summary>
    public bool TryGet(int x, int y, int z, out T value, out int lodLevel)
    {
        var encoded = Volatile.Read(ref _data);
        if (encoded.Length == 0)
        {
            value = default;
            lodLevel = 0;
            return false;
        }
        return AsSpan().TryGet(x, y, z, out value, out lodLevel);
    }

    /// <summary>Expands this 64-tree into a dense buffer (requires <c>Levels &lt;= 9</c>).</summary>
    public void CopyTo(Span<T> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        AsSpan().CopyTo(destination, layout);

    /// <summary>Converts this 64-tree into an 8-way <see cref="Octree{T}"/> (requires <c>Levels &lt;= 9</c>).</summary>
    public Octree<T> ToOctree()
    {
        if (_levels > Octree.MaxLevels)
            throw new NotSupportedException("Octree<T> supports levels up to 9.");
        var span = AsSpan();
        if (span.StorageKind == Tree64StorageKind.Empty)
            return new Octree<T>(_levels, default(T));
        if (span.StorageKind == Tree64StorageKind.Uniform)
            return new Octree<T>(_levels, span.Get(0, 0, 0));

        int count = 1 << (_levels * 3);
        var dense = System.Buffers.ArrayPool<T>.Shared.Rent(count);
        try
        {
            span.CopyTo(dense.AsSpan(0, count), DenseVoxelLayout.Morton);
            return new Octree<T>(_levels, dense.AsSpan(0, count), DenseVoxelLayout.Morton);
        }
        finally
        {
            System.Buffers.ArrayPool<T>.Shared.Return(dense);
        }
    }

    /// <summary>Casts a ray through this sparse 64-tree using hierarchical DDA.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Tree64RayHit<T> hit) =>
        AsSpan().Raycast(origin, direction, maxDistance, out hit);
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

    private Tree64(Tree64<uint> inner) => _inner = inner;

    /// <summary>Validates and wraps an encoded byte packet.</summary>
    public static Tree64 FromEncoded(ReadOnlySpan<byte> encoded) => new(Tree64<uint>.FromEncoded(encoded));

    /// <summary>Validates and wraps an encoded 32-bit word packet.</summary>
    public static Tree64 FromEncodedWords(ReadOnlySpan<uint> words) => new(Tree64<uint>.FromEncodedWords(words));

    /// <summary>Gets whether this tree is built.</summary>
    public bool IsBuilt => _inner.IsBuilt;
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
    /// <summary>Builds top-down directly from a procedural classifier.</summary>
    public void BuildTopDown<TSampler>(ref TSampler sampler) where TSampler : struct, ITree64Sampler<uint> =>
        _inner.BuildTopDown(ref sampler);
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint this[int x, int y, int z] => _inner[x, y, z];
    /// <summary>Gets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z) => _inner.Get(x, y, z);
    /// <summary>Gets the voxel value and leaf LOD level at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z, out int lodLevel) => _inner.Get(x, y, z, out lodLevel);
    /// <summary>Expands into a dense buffer.</summary>
    public void CopyTo(Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) => _inner.CopyTo(destination, layout);
    /// <summary>Casts a ray through the sparse 64-tree.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out Tree64RayHit<uint> hit) =>
        _inner.Raycast(origin, direction, maxDistance, out hit);
}
