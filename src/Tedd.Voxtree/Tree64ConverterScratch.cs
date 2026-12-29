using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

/// <summary>
/// Caller-owned reusable scratch workspace for zero-allocation, zero-pool-contention <see cref="Tree64{T}"/>
/// builds and conversions on dedicated streaming or worker threads.
/// </summary>
/// <remarks>
/// A single instance is not thread-safe for concurrent use; give each worker thread its own instance and
/// dispose it when the worker shuts down to release pooled backing arrays.
/// </remarks>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public sealed class Tree64ConverterScratch<T> : IDisposable where T : unmanaged
{
    private Tree64Node[]? _nodes;
    private T[]? _values;
    private ulong[]? _occ;
    private ulong[]? _shell;
    private bool _disposed;

    /// <summary>Creates a reusable scratch workspace optionally pre-sized for chunks of depth <paramref name="initialLevels"/>.</summary>
    public Tree64ConverterScratch(int initialLevels = 6)
    {
        VoxelType<T>.Validate();
        if (initialLevels < 0 || initialLevels > Tree64Codec.MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(initialLevels));

        if (initialLevels >= 4)
        {
            int initNodes = initialLevels <= 5 ? 512 : (initialLevels == 6 ? 4096 : 16384);
            int initVals = initialLevels <= 5 ? 16384 : (initialLevels == 6 ? 131072 : 262144);
            _nodes = ArrayPool<Tree64Node>.Shared.Rent(initNodes);
            _values = ArrayPool<T>.Shared.Rent(initVals);
        }
    }

    internal Tree64Node[] EnsureNodes(int minCapacity)
    {
        ThrowIfDisposed();
        var arr = _nodes;
        if (arr is null || arr.Length < minCapacity)
        {
            if (arr is not null) ArrayPool<Tree64Node>.Shared.Return(arr);
            arr = ArrayPool<Tree64Node>.Shared.Rent(Math.Max(16, minCapacity));
            _nodes = arr;
        }
        return arr;
    }

    internal T[] EnsureValues(int minCapacity)
    {
        ThrowIfDisposed();
        var arr = _values;
        if (arr is null || arr.Length < minCapacity)
        {
            if (arr is not null) ArrayPool<T>.Shared.Return(arr);
            arr = ArrayPool<T>.Shared.Rent(Math.Max(64, minCapacity));
            _values = arr;
        }
        return arr;
    }

    internal void AdoptNodes(Tree64Node[] grown)
    {
        if (!ReferenceEquals(_nodes, grown))
        {
            if (_nodes is not null) ArrayPool<Tree64Node>.Shared.Return(_nodes);
            _nodes = grown;
        }
    }

    internal void AdoptValues(T[] grown)
    {
        if (!ReferenceEquals(_values, grown))
        {
            if (_values is not null) ArrayPool<T>.Shared.Return(_values);
            _values = grown;
        }
    }

    internal void EnsureOccupancyBitmaps(int totalWords, out ulong[] occ, out ulong[] shell)
    {
        ThrowIfDisposed();
        if (_occ is null || _occ.Length < totalWords)
        {
            if (_occ is not null) ArrayPool<ulong>.Shared.Return(_occ);
            _occ = ArrayPool<ulong>.Shared.Rent(totalWords);
        }
        if (_shell is null || _shell.Length < totalWords)
        {
            if (_shell is not null) ArrayPool<ulong>.Shared.Return(_shell);
            _shell = ArrayPool<ulong>.Shared.Rent(totalWords);
        }
        occ = _occ;
        shell = _shell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed)
            ThrowObjectDisposed();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowObjectDisposed() =>
        throw new ObjectDisposedException(nameof(Tree64ConverterScratch<T>));

    /// <summary>Returns all backing buffers to <see cref="ArrayPool{T}.Shared"/>.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_nodes is not null) { ArrayPool<Tree64Node>.Shared.Return(_nodes); _nodes = null; }
        if (_values is not null) { ArrayPool<T>.Shared.Return(_values); _values = null; }
        if (_occ is not null) { ArrayPool<ulong>.Shared.Return(_occ); _occ = null; }
        if (_shell is not null) { ArrayPool<ulong>.Shared.Return(_shell); _shell = null; }
    }
}
