using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

/// <summary>Owns deferred chunk edits and tracks chunks awaiting repackaging.</summary>
/// <remarks>
/// All operations are synchronized across hardware-adapted lock-striped shards. Point reads include
/// pending edits. Snapshot reads apply pending edits and return immutable chunks suitable for
/// serialization or publication into a world. Multi-chunk repackaging runs in parallel across shards
/// without stalling unrelated chunks. Existing worlds retain their published snapshots until the
/// caller replaces them explicitly.
/// </remarks>
public sealed class DeferredChunkStore : IDisposable
{
    private static readonly int s_defaultShardCount = ComputeShardCount();

    private readonly Shard[] _shards;
    private readonly int _shardMask;
    private volatile int _disposed;

    /// <summary>Creates a store with optional sparse point writes before dense promotion.</summary>
    /// <param name="capacity">Maximum sparse positions, 1..1,048,576, capped at each chunk's voxel count.</param>
    /// <param name="deferredWritesEnabled">Whether point writes use sparse storage before dense promotion.</param>
    public DeferredChunkStore(int capacity = 256, bool deferredWritesEnabled = true)
    {
        if (capacity < 1 || capacity > 1_048_576) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        DeferredWritesEnabled = deferredWritesEnabled;
        int shardCount = s_defaultShardCount;
        _shardMask = shardCount - 1;
        var shards = new Shard[shardCount];
        for (int i = 0; i < shardCount; i++) shards[i] = new Shard();
        _shards = shards;
    }

    private static int ComputeShardCount()
    {
        int target = Math.Max(32, Math.Min(256, VoxelHardwareTopology.Current.LogicalProcessorCount * 4));
        int p = 1;
        while (p < target) p <<= 1;
        return p;
    }

    /// <summary>The sparse position capacity used by newly installed chunks.</summary>
    public int Capacity { get; }
    /// <summary>Whether point writes use sparse storage before dense promotion.</summary>
    public bool DeferredWritesEnabled { get; }

    /// <summary>The number of chunks with edits or dense storage awaiting repackaging.</summary>
    public int PendingRepackageCount
    {
        get
        {
            ThrowIfDisposed();
            int total = 0;
            var shards = _shards;
            for (int i = 0; i < shards.Length; i++)
                total += Volatile.Read(ref shards[i].PendingCount);
            return total;
        }
    }

    /// <summary>Installs a snapshot, discarding pending edits at the same address.</summary>
    public void SetChunk(ChunkAddress address, OctreeChunk chunk)
    {
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            ThrowIfDisposed();
            var replacement = new DeferredOctreeChunk(chunk, Capacity, DeferredWritesEnabled);
            var chunks = shard.Chunks ??= new Dictionary<ChunkAddress, DeferredOctreeChunk>();
            if (chunks.TryGetValue(address, out var previous)) previous.Dispose();
            chunks[address] = replacement;
            shard.LastAddress = address;
            shard.LastChunk = replacement;
            if (shard.Pending is not null && shard.Pending.Remove(address))
                Volatile.Write(ref shard.PendingCount, shard.Pending.Count);
        }
    }

    /// <summary>Reads a channel value using chunk-local coordinates, including pending edits.</summary>
    public uint Get(ChunkAddress address, int channel, int x, int y, int z)
    {
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            return Find(shard, address)[channel, x, y, z];
        }
    }

    /// <summary>Writes a channel value using chunk-local coordinates and schedules its chunk for repackaging.</summary>
    public void Set(ChunkAddress address, int channel, int x, int y, int z, uint value)
    {
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            var chunk = Find(shard, address);
            if (chunk.IsDirty)
            {
                chunk[channel, x, y, z] = value;
                return;
            }
            var pending = shard.Pending ??= new HashSet<ChunkAddress>();
            // Reserve queue membership before mutating, so allocation failure cannot lose work.
            bool added = pending.Add(address);
            if (added) Volatile.Write(ref shard.PendingCount, pending.Count);
            try { chunk[channel, x, y, z] = value; }
            finally
            {
                if (!chunk.IsDirty && pending.Remove(address))
                    Volatile.Write(ref shard.PendingCount, pending.Count);
            }
        }
    }

    /// <summary>Promotes a chunk to private dense storage for subsequent point writes.</summary>
    public void MakeHot(ChunkAddress address)
    {
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            var chunk = Find(shard, address);
            var pending = shard.Pending ??= new HashSet<ChunkAddress>();
            bool added = pending.Add(address);
            if (added) Volatile.Write(ref shard.PendingCount, pending.Count);
            try { chunk.MakeHot(); }
            finally
            {
                if (!chunk.IsDirty && pending.Remove(address))
                    Volatile.Write(ref shard.PendingCount, pending.Count);
            }
        }
    }

    /// <summary>Applies pending edits and returns the current immutable snapshot.</summary>
    public OctreeChunk GetChunk(ChunkAddress address)
    {
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            var snapshot = Find(shard, address).Repackage();
            if (shard.Pending is not null && shard.Pending.Remove(address))
                Volatile.Write(ref shard.PendingCount, shard.Pending.Count);
            return snapshot;
        }
    }

    /// <summary>Copies the current chunk packet after applying pending edits.</summary>
    public int CopyEncodedTo(ChunkAddress address, Span<byte> destination) =>
        GetChunk(address).CopyEncodedTo(destination);

    /// <summary>Copies a dense block from the current snapshot after applying pending edits.</summary>
    public void CopyBlockTo(ChunkAddress address, int x, int y, int z, int levels,
        Span<uint> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        GetChunk(address).CopyBlockTo(x, y, z, levels, destination, layout);

    /// <summary>Returns a stable copy of addresses awaiting repackaging, in unspecified order.</summary>
    /// <remarks>The copy is advisory: chunks may be changed, repackaged, replaced, or removed afterward.</remarks>
    public ChunkAddress[] GetPendingRepackageChunks()
    {
        ThrowIfDisposed();
        List<ChunkAddress>? collected = null;
        var shards = _shards;
        for (int i = 0; i < shards.Length; i++)
        {
            var shard = shards[i];
            if (Volatile.Read(ref shard.PendingCount) == 0) continue;
            lock (shard.Gate)
            {
                ThrowIfDisposed();
                if (shard.Pending is { Count: > 0 } pending)
                {
                    collected ??= new List<ChunkAddress>(pending.Count);
                    foreach (var addr in pending) collected.Add(addr);
                }
            }
        }
        return collected is null ? Array.Empty<ChunkAddress>() : collected.ToArray();
    }

    /// <summary>Repackages up to the specified number of pending chunks and returns the number processed.</summary>
    public int Repackage(int maxChunks = int.MaxValue)
    {
        if (maxChunks < 0) throw new ArgumentOutOfRangeException(nameof(maxChunks));
        ThrowIfDisposed();
        if (maxChunks == 0) return 0;

        var shards = _shards;
        var dirtyIndices = ArrayPool<int>.Shared.Rent(shards.Length);
        int dirtyCount = 0;
        try
        {
            for (int i = 0; i < shards.Length; i++)
            {
                if (Volatile.Read(ref shards[i].PendingCount) > 0)
                    dirtyIndices[dirtyCount++] = i;
            }
            if (dirtyCount == 0) return 0;

            if (dirtyCount == 1 || maxChunks == 1 ||
                VoxelWorkScheduler.ComputeTargetConcurrency(dirtyCount, VoxelWorkProfile.ComputeHeavy) <= 1)
            {
                int processed = 0;
                for (int d = 0; d < dirtyCount && processed < maxChunks; d++)
                    processed += RepackageShard(shards[dirtyIndices[d]], maxChunks - processed);
                return processed;
            }

            // Distribute maxChunks budget across dirty shards and repackage in parallel across L3-aware workers.
            int totalProcessed = 0;
            int remainingBudget = maxChunks;
            var localDirty = dirtyIndices;
            VoxelWorkScheduler.Execute(dirtyCount, VoxelWorkProfile.ComputeHeavy, workIdx =>
            {
                if (Volatile.Read(ref remainingBudget) <= 0) return;
                int done = RepackageShardWithBudget(shards[localDirty[workIdx]], ref remainingBudget);
                if (done != 0) Interlocked.Add(ref totalProcessed, done);
            });
            return totalProcessed;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(dirtyIndices);
        }
    }

    private int RepackageShard(Shard shard, int budget)
    {
        if (budget <= 0) return 0;
        lock (shard.Gate)
        {
            ThrowIfDisposed();
            var pending = shard.Pending;
            if (pending is null || pending.Count == 0) return 0;
            int count = Math.Min(budget, pending.Count);
            var rented = ArrayPool<ChunkAddress>.Shared.Rent(count);
            try
            {
                int index = 0;
                foreach (var address in pending)
                {
                    rented[index++] = address;
                    if (index == count) break;
                }
                var chunks = shard.Chunks!;
                for (int i = 0; i < index; i++)
                {
                    var address = rented[i];
                    chunks[address].Repackage();
                    pending.Remove(address);
                }
                Volatile.Write(ref shard.PendingCount, pending.Count);
                return index;
            }
            finally
            {
                ArrayPool<ChunkAddress>.Shared.Return(rented);
            }
        }
    }

    private int RepackageShardWithBudget(Shard shard, ref int sharedBudget)
    {
        lock (shard.Gate)
        {
            ThrowIfDisposed();
            var pending = shard.Pending;
            if (pending is null || pending.Count == 0) return 0;

            int claim = ClaimBudget(ref sharedBudget, pending.Count);
            if (claim <= 0) return 0;

            var rented = ArrayPool<ChunkAddress>.Shared.Rent(claim);
            try
            {
                int index = 0;
                foreach (var address in pending)
                {
                    rented[index++] = address;
                    if (index == claim) break;
                }
                var chunks = shard.Chunks!;
                for (int i = 0; i < index; i++)
                {
                    var address = rented[i];
                    chunks[address].Repackage();
                    pending.Remove(address);
                }
                Volatile.Write(ref shard.PendingCount, pending.Count);
                return index;
            }
            finally
            {
                ArrayPool<ChunkAddress>.Shared.Return(rented);
            }
        }
    }

    private static int ClaimBudget(ref int sharedBudget, int desired)
    {
        while (true)
        {
            int current = Volatile.Read(ref sharedBudget);
            if (current <= 0) return 0;
            int take = Math.Min(current, desired);
            if (Interlocked.CompareExchange(ref sharedBudget, current - take, current) == current)
                return take;
        }
    }

    /// <summary>Removes a chunk and discards its pending edits, releasing its pooled storage.</summary>
    public bool Remove(ChunkAddress address)
    {
        var shard = GetShard(address);
        lock (shard.Gate)
        {
            ThrowIfDisposed();
            if (shard.Chunks is null || !shard.Chunks.TryGetValue(address, out var chunk)) return false;
            chunk.Dispose();
            shard.Chunks.Remove(address);
            if (shard.LastChunk is not null && shard.LastAddress == address)
                shard.LastChunk = null;
            if (shard.Pending is not null && shard.Pending.Remove(address))
                Volatile.Write(ref shard.PendingCount, shard.Pending.Count);
            return true;
        }
    }

    /// <summary>Discards all pending edits and releases storage owned by this store.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Strict ascending shard order prevents any possible deadlock.
        var shards = _shards;
        for (int i = 0; i < shards.Length; i++)
        {
            var shard = shards[i];
            lock (shard.Gate)
            {
                if (shard.Chunks is not null)
                {
                    foreach (var chunk in shard.Chunks.Values) chunk.Dispose();
                    shard.Chunks.Clear();
                }
                shard.Pending?.Clear();
                shard.LastChunk = null;
                Volatile.Write(ref shard.PendingCount, 0);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Shard GetShard(ChunkAddress address)
    {
        ulong h = unchecked(
            (ulong)address.X * 0x9E3779B97F4A7C15UL ^
            (ulong)address.Y * 0xBF58476D1CE4E5B9UL ^
            (ulong)address.Z * 0x94D049BB133111EBUL ^
            ((ulong)(uint)address.LodLevel * 0x517CC1B727220A95UL));
        h ^= h >> 30;
        return _shards[(int)h & _shardMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DeferredOctreeChunk Find(Shard shard, ChunkAddress address)
    {
        ThrowIfDisposed();
        if (shard.LastChunk is { } cached && shard.LastAddress == address)
            return cached;
        return FindSlow(shard, address);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DeferredOctreeChunk FindSlow(Shard shard, ChunkAddress address)
    {
        if (shard.Chunks is not null && shard.Chunks.TryGetValue(address, out var chunk))
        {
            shard.LastAddress = address;
            shard.LastChunk = chunk;
            return chunk;
        }
        return ThrowChunkNotFound(address);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed != 0) ThrowDisposed();
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(DeferredChunkStore));

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DeferredOctreeChunk ThrowChunkNotFound(ChunkAddress address) =>
        throw new KeyNotFoundException($"The given key '{address}' was not present in the dictionary.");

    // Padded per-shard state prevents false sharing between concurrent shards across cores/CCDs (PAR-01).
    [StructLayout(LayoutKind.Sequential)]
    private sealed class Shard
    {
        private long _pad0, _pad1, _pad2, _pad3, _pad4, _pad5, _pad6, _pad7;
#if NET10_0_OR_GREATER
        public readonly Lock Gate = new();
#else
        public readonly object Gate = new();
#endif
        public Dictionary<ChunkAddress, DeferredOctreeChunk>? Chunks;
        public HashSet<ChunkAddress>? Pending;
        public DeferredOctreeChunk? LastChunk;
        public ChunkAddress LastAddress;
        public int PendingCount;
        private long _pad8, _pad9, _pad10, _pad11, _pad12, _pad13, _pad14, _pad15;
    }
}
