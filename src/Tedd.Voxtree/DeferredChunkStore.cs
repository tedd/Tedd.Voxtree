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
/// All operations synchronize per-chunk via lock-free open-addressed lookup and 128-byte-padded
/// per-chunk locks, eliminating cross-chunk shard hash collisions across cores and CCDs (PAR-01, PAR-02).
/// Point reads include pending edits. Snapshot reads apply pending edits and return immutable chunks
/// suitable for serialization or publication into a world. Multi-chunk repackaging runs in parallel
/// across L3-aware workers without stalling unrelated chunks. Existing worlds retain their published
/// snapshots until the caller replaces them explicitly.
/// </remarks>
public sealed class DeferredChunkStore : IDisposable
{
    private const int InitialTableSize = 64;
    private static long s_nextStoreId;

    [ThreadStatic]
    private static ChunkSlot? t_lastSlot;

    private readonly long _storeId = Interlocked.Increment(ref s_nextStoreId);
#if NET10_0_OR_GREATER
    private readonly Lock _structureGate = new();
#else
    private readonly object _structureGate = new();
#endif
    private volatile ChunkTable _table = new(InitialTableSize);
    private int _count;
    private int _tombstones;
    private PaddedCounter _pendingCount;
    private volatile int _disposed;

    /// <summary>Creates a store with optional sparse point writes before dense promotion.</summary>
    /// <param name="capacity">Maximum sparse positions, 1..1,048,576, capped at each chunk's voxel count.</param>
    /// <param name="deferredWritesEnabled">Whether point writes use sparse storage before dense promotion.</param>
    public DeferredChunkStore(int capacity = 256, bool deferredWritesEnabled = true)
    {
        if (capacity < 1 || capacity > 1_048_576) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        DeferredWritesEnabled = deferredWritesEnabled;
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
            return Volatile.Read(ref _pendingCount.Value);
        }
    }

    /// <summary>Installs a snapshot, discarding pending edits at the same address.</summary>
    public void SetChunk(ChunkAddress address, OctreeChunk chunk)
    {
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        ThrowIfDisposed();

        // Fast path: replace an existing active chunk in-place without acquiring _structureGate or reallocating wrapper.
        var existing = TryFindFast(address);
        if (existing is not null)
        {
            lock (existing.Gate)
            {
                ThrowIfDisposed();
                if (existing.State == 0)
                {
                    ReplaceInSlot(existing, chunk);
                    return;
                }
            }
        }

        SetChunkSlow(address, chunk);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetChunkSlow(ChunkAddress address, OctreeChunk chunk)
    {
        lock (_structureGate)
        {
            ThrowIfDisposed();
            var table = _table;
            var existing = TryLookup(table, address);
            if (existing is not null)
            {
                lock (existing.Gate)
                {
                    if (existing.State == 0)
                    {
                        ReplaceInSlot(existing, chunk);
                        return;
                    }
                }
            }

            if ((_count + _tombstones + 1) * 2 >= table.Slots.Length)
            {
                table = RebuildTable(table, _count * 2 >= table.Slots.Length ? table.Slots.Length * 2 : table.Slots.Length);
                _table = table;
            }

            var created = new ChunkSlot(this, _storeId, address, new DeferredOctreeChunk(chunk, Capacity, DeferredWritesEnabled));
            InsertIntoTable(table, created);
            t_lastSlot = created;
            _count++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReplaceInSlot(ChunkSlot slot, OctreeChunk chunk)
    {
        if (slot.Chunk.Levels == chunk.Levels && slot.Chunk.ChannelCount == chunk.ChannelCount)
        {
            slot.Chunk.ResetSnapshot(chunk);
        }
        else
        {
            slot.Chunk.Dispose();
            slot.Chunk = new DeferredOctreeChunk(chunk, Capacity, DeferredWritesEnabled);
        }

        if (slot.IsPending != 0)
        {
            Volatile.Write(ref slot.IsPending, 0);
            Interlocked.Decrement(ref _pendingCount.Value);
        }
    }

    /// <summary>Reads a channel value using chunk-local coordinates, including pending edits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Get(ChunkAddress address, int channel, int x, int y, int z)
    {
        var slot = TryFindFast(address);
        if (slot is not null)
        {
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State == 0)
                    return slot.Chunk[channel, x, y, z];
            }
        }
        return GetSlow(address, channel, x, y, z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint GetSlow(ChunkAddress address, int channel, int x, int y, int z)
    {
        while (true)
        {
            ThrowIfDisposed();
            var slot = TryLookup(_table, address);
            if (slot is null) ThrowChunkNotFound(address);
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State == 0)
                    return slot.Chunk[channel, x, y, z];
            }
        }
    }

    /// <summary>Writes a channel value using chunk-local coordinates and schedules its chunk for repackaging.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(ChunkAddress address, int channel, int x, int y, int z, uint value)
    {
        var slot = TryFindFast(address);
        if (slot is not null)
        {
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State == 0)
                {
                    if (slot.IsPending != 0)
                    {
                        slot.Chunk[channel, x, y, z] = value;
                        return;
                    }
                    SetFirstDirty(slot, channel, x, y, z, value);
                    return;
                }
            }
        }
        SetSlow(address, channel, x, y, z, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetFirstDirty(ChunkSlot slot, int channel, int x, int y, int z, uint value)
    {
        try
        {
            slot.Chunk[channel, x, y, z] = value;
        }
        finally
        {
            if (slot.Chunk.IsDirty && slot.IsPending == 0)
            {
                Volatile.Write(ref slot.IsPending, 1);
                Interlocked.Increment(ref _pendingCount.Value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetSlow(ChunkAddress address, int channel, int x, int y, int z, uint value)
    {
        while (true)
        {
            ThrowIfDisposed();
            var slot = TryLookup(_table, address);
            if (slot is null) ThrowChunkNotFound(address);
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State == 0)
                {
                    if (slot.IsPending != 0) slot.Chunk[channel, x, y, z] = value;
                    else SetFirstDirty(slot, channel, x, y, z, value);
                    return;
                }
            }
        }
    }

    /// <summary>Promotes a chunk to private dense storage for subsequent point writes.</summary>
    public void MakeHot(ChunkAddress address)
    {
        while (true)
        {
            ThrowIfDisposed();
            var slot = TryLookup(_table, address);
            if (slot is null) ThrowChunkNotFound(address);
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State != 0) continue;
                try
                {
                    slot.Chunk.MakeHot();
                }
                finally
                {
                    if (slot.Chunk.IsDirty && slot.IsPending == 0)
                    {
                        Volatile.Write(ref slot.IsPending, 1);
                        Interlocked.Increment(ref _pendingCount.Value);
                    }
                }
                return;
            }
        }
    }

    /// <summary>Applies pending edits and returns the current immutable snapshot.</summary>
    public OctreeChunk GetChunk(ChunkAddress address)
    {
        while (true)
        {
            ThrowIfDisposed();
            var slot = TryLookup(_table, address);
            if (slot is null) ThrowChunkNotFound(address);
            lock (slot.Gate)
            {
                ThrowIfDisposed();
                if (slot.State != 0) continue;
                var snapshot = slot.Chunk.Repackage();
                if (slot.IsPending != 0)
                {
                    Volatile.Write(ref slot.IsPending, 0);
                    Interlocked.Decrement(ref _pendingCount.Value);
                }
                return snapshot;
            }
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
        if (Volatile.Read(ref _pendingCount.Value) == 0)
            return Array.Empty<ChunkAddress>();

        var slots = _table.Slots;
        List<ChunkAddress>? collected = null;
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = Volatile.Read(ref slots[i]);
            if (slot is null || ReferenceEquals(slot, ChunkSlot.Tombstone)) continue;
            if (Volatile.Read(ref slot.IsPending) == 0 || Volatile.Read(ref slot.State) != 0) continue;
            collected ??= new List<ChunkAddress>(Math.Max(4, Volatile.Read(ref _pendingCount.Value)));
            collected.Add(slot.Address);
        }
        return collected is null ? Array.Empty<ChunkAddress>() : collected.ToArray();
    }

    /// <summary>Repackages up to the specified number of pending chunks and returns the number processed.</summary>
    public unsafe int Repackage(int maxChunks = int.MaxValue)
    {
        if (maxChunks < 0) throw new ArgumentOutOfRangeException(nameof(maxChunks));
        ThrowIfDisposed();
        if (maxChunks == 0 || Volatile.Read(ref _pendingCount.Value) == 0) return 0;

        var slots = _table.Slots;
        int maxCollect = Math.Min(slots.Length, maxChunks);
        var dirty = ArrayPool<ChunkSlot?>.Shared.Rent(maxCollect);
        int dirtyCount = 0;
        try
        {
            for (int i = 0; i < slots.Length && dirtyCount < maxCollect; i++)
            {
                var slot = Volatile.Read(ref slots[i]);
                if (slot is null || ReferenceEquals(slot, ChunkSlot.Tombstone)) continue;
                if (Volatile.Read(ref slot.IsPending) != 0 && Volatile.Read(ref slot.State) == 0)
                    dirty[dirtyCount++] = slot;
            }
            if (dirtyCount == 0) return 0;

            if (dirtyCount == 1 ||
                VoxelWorkScheduler.ComputeTargetConcurrency(dirtyCount, VoxelWorkProfile.ComputeHeavy) <= 1)
            {
                int processed = 0;
                for (int i = 0; i < dirtyCount; i++)
                    processed += RepackageSlot(dirty[i]!);
                return processed;
            }

            // Every dirty chunk executes independently on its own per-chunk lock with zero shard collisions.
            byte[]? rentedFlags = null;
            Span<byte> doneFlags = dirtyCount <= 256
                ? stackalloc byte[dirtyCount]
                : (rentedFlags = ArrayPool<byte>.Shared.Rent(dirtyCount)).AsSpan(0, dirtyCount);
            doneFlags.Clear();
            try
            {
                fixed (byte* flagsPtr = doneFlags)
                {
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(dirtyCount, VoxelWorkProfile.ComputeHeavy,
                        &RepackageParallelWorker, dirty, (nint)flagsPtr);
#else
                    var localDirty = dirty;
                    var pFlags = flagsPtr;
                    VoxelWorkScheduler.Execute(dirtyCount, VoxelWorkProfile.ComputeHeavy, idx =>
                    {
                        if (RepackageSlot(localDirty[idx]!) != 0)
                            pFlags[idx] = 1;
                    });
#endif
                }
                int total = 0;
                for (int i = 0; i < dirtyCount; i++)
                    total += doneFlags[i];
                return total;
            }
            finally
            {
                if (rentedFlags is not null) ArrayPool<byte>.Shared.Return(rentedFlags);
            }
        }
        finally
        {
            Array.Clear(dirty, 0, dirtyCount);
            ArrayPool<ChunkSlot?>.Shared.Return(dirty);
        }
    }

#if NET10_0_OR_GREATER
    private static unsafe void RepackageParallelWorker(object? dirtyObj, nint flagsPtr, int idx)
    {
        var dirty = (ChunkSlot?[])dirtyObj!;
        var slot = dirty[idx]!;
        var owner = Volatile.Read(ref slot.Owner);
        if (owner is not null && owner.RepackageSlot(slot) != 0)
            ((byte*)flagsPtr)[idx] = 1;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RepackageSlot(ChunkSlot slot)
    {
        lock (slot.Gate)
        {
            ThrowIfDisposed();
            if (slot.State != 0 || slot.IsPending == 0) return 0;
            slot.Chunk.Repackage();
            Volatile.Write(ref slot.IsPending, 0);
            Interlocked.Decrement(ref _pendingCount.Value);
            return 1;
        }
    }

    /// <summary>Removes a chunk and discards its pending edits, releasing its pooled storage.</summary>
    public bool Remove(ChunkAddress address)
    {
        lock (_structureGate)
        {
            ThrowIfDisposed();
            var table = _table;
            var slots = table.Slots;
            int mask = table.Mask;
            int idx = HashAddress(address) & mask;
            while (true)
            {
                var slot = slots[idx];
                if (slot is null) return false;
                if (!ReferenceEquals(slot, ChunkSlot.Tombstone) && slot.Address == address)
                {
                    lock (slot.Gate)
                    {
                        Volatile.Write(ref slot.State, 1);
                        if (slot.IsPending != 0)
                        {
                            Volatile.Write(ref slot.IsPending, 0);
                            Interlocked.Decrement(ref _pendingCount.Value);
                        }
                        slot.Chunk.Dispose();
                        slot.Chunk = null!;
                        slot.Owner = null!;
                    }
                    Volatile.Write(ref slots[idx], ChunkSlot.Tombstone);
                    _count--;
                    _tombstones++;
                    return true;
                }
                idx = (idx + 1) & mask;
            }
        }
    }

    /// <summary>Discards all pending edits and releases storage owned by this store.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_structureGate)
        {
            var slots = _table.Slots;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot is null || ReferenceEquals(slot, ChunkSlot.Tombstone)) continue;
                lock (slot.Gate)
                {
                    Volatile.Write(ref slot.State, 1);
                    if (slot.IsPending != 0)
                    {
                        Volatile.Write(ref slot.IsPending, 0);
                    }
                    slot.Chunk.Dispose();
                    slot.Chunk = null!;
                    slot.Owner = null!;
                }
            }
            _table = new ChunkTable(InitialTableSize);
            _count = 0;
            _tombstones = 0;
            Volatile.Write(ref _pendingCount.Value, 0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashAddress(ChunkAddress address)
    {
        ulong h = unchecked(
            (ulong)address.X * 0x9E3779B97F4A7C15UL ^
            (ulong)address.Y * 0xBF58476D1CE4E5B9UL ^
            (ulong)address.Z * 0x94D049BB133111EBUL ^
            ((ulong)(uint)address.LodLevel * 0x517CC1B727220A95UL));
        h ^= h >> 30;
        return (int)h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ChunkSlot? TryFindFast(ChunkAddress address)
    {
        var last = t_lastSlot;
        if (last is not null && last.StoreId == _storeId && last.Address == address && last.State == 0)
            return last;
        var found = TryLookup(_table, address);
        if (found is not null) t_lastSlot = found;
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ChunkSlot? TryLookup(ChunkTable table, ChunkAddress address)
    {
        var slots = table.Slots;
        int mask = table.Mask;
        int idx = HashAddress(address) & mask;
        while (true)
        {
            var slot = Volatile.Read(ref slots[idx]);
            if (slot is null) return null;
            if (!ReferenceEquals(slot, ChunkSlot.Tombstone) && slot.Address == address)
                return slot;
            idx = (idx + 1) & mask;
        }
    }

    private void InsertIntoTable(ChunkTable table, ChunkSlot created)
    {
        var slots = table.Slots;
        int mask = table.Mask;
        int idx = HashAddress(created.Address) & mask;
        int firstTombstone = -1;
        while (true)
        {
            var cur = slots[idx];
            if (cur is null)
            {
                if (firstTombstone >= 0)
                {
                    Volatile.Write(ref slots[firstTombstone], created);
                    _tombstones--;
                }
                else
                {
                    Volatile.Write(ref slots[idx], created);
                }
                return;
            }
            if (firstTombstone < 0 && ReferenceEquals(cur, ChunkSlot.Tombstone))
                firstTombstone = idx;
            idx = (idx + 1) & mask;
        }
    }

    private ChunkTable RebuildTable(ChunkTable oldTable, int newCapacity)
    {
        var next = new ChunkTable(newCapacity);
        var oldSlots = oldTable.Slots;
        var newSlots = next.Slots;
        int mask = next.Mask;
        for (int i = 0; i < oldSlots.Length; i++)
        {
            var slot = oldSlots[i];
            if (slot is null || ReferenceEquals(slot, ChunkSlot.Tombstone)) continue;
            int idx = HashAddress(slot.Address) & mask;
            while (newSlots[idx] is not null) idx = (idx + 1) & mask;
            newSlots[idx] = slot;
        }
        _tombstones = 0;
        return next;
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
    private static void ThrowChunkNotFound(ChunkAddress address) =>
        throw new KeyNotFoundException($"The given key '{address}' was not present in the dictionary.");

    private sealed class ChunkTable
    {
        public readonly ChunkSlot?[] Slots;
        public readonly int Mask;
        public ChunkTable(int size)
        {
            Slots = new ChunkSlot?[size];
            Mask = size - 1;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedCounter
    {
        [FieldOffset(64)] public int Value;
    }

    // 128-byte-padded per-chunk lock entry eliminates both cross-chunk lock collisions and false sharing (PAR-01, PAR-02).
    [StructLayout(LayoutKind.Sequential)]
    private sealed class ChunkSlot
    {
        internal static readonly ChunkSlot Tombstone = new();

        private long _pad0, _pad1, _pad2, _pad3, _pad4, _pad5, _pad6, _pad7;
        public DeferredChunkStore Owner = null!;
        public readonly long StoreId;
        public readonly ChunkAddress Address;
#if NET10_0_OR_GREATER
        public readonly Lock Gate = new();
#else
        public readonly object Gate = new();
#endif
        public DeferredOctreeChunk Chunk = null!;
        public int State;     // 0 = active, 1 = removed
        public int IsPending; // 0 = clean, 1 = pending repackage
        private long _pad8, _pad9, _pad10, _pad11, _pad12, _pad13, _pad14, _pad15;

        private ChunkSlot() { }

        public ChunkSlot(DeferredChunkStore owner, long storeId, ChunkAddress address, DeferredOctreeChunk chunk)
        {
            Owner = owner;
            StoreId = storeId;
            Address = address;
            Chunk = chunk;
        }
    }
}
