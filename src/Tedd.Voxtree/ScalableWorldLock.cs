using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

/// <summary>
/// Scalable cache-line-padded sharded reader-writer lock with optimistic lock-free SeqLock reads.
/// Eliminates single-cache-line reader-count bouncing across cores/CCDs (PAR-01, PAR-02, PAR-03)
/// while preserving exact <see cref="ReaderWriterLockSlim"/> recursion, exclusion, and zero-allocation semantics.
/// </summary>
internal sealed class ScalableWorldLock : IDisposable
{
    private static readonly int s_slotCount = ComputeSlotCount();
    private static readonly int s_slotMask = s_slotCount - 1;
    private static int s_nextThreadSlot = -1;

    [ThreadStatic]
    private static int t_slotPlusOne;

    [ThreadStatic]
    private static ThreadLockState? t_state;

    // Reader slots: each slot occupies 128 bytes (2 cache lines) to defeat both cache-line false sharing
    // and hardware spatial L2 adjacent-line prefetcher contention across CCDs.
    private readonly PaddedReaderSlot[] _slots = new PaddedReaderSlot[s_slotCount];

    // Writer state isolated onto its own cache line(s), separate from reader slots.
    private readonly WriterState _writer = new();

    // Expose WriterState directly for single-hop SeqLock loads in OctreeWorld hot paths.
    internal WriterState State => _writer;

    private static int ComputeSlotCount()
    {
        int target = Math.Max(8, Math.Min(128, VoxelHardwareTopology.Current.LogicalProcessorCount * 2));
        // Round up to power of two.
        int p = 1;
        while (p < target) p <<= 1;
        return p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetThreadSlot()
    {
        int slot = t_slotPlusOne - 1;
        if (slot >= 0) return slot;
        return AssignThreadSlot();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AssignThreadSlot()
    {
        int slot = Interlocked.Increment(ref s_nextThreadSlot) & s_slotMask;
        t_slotPlusOne = slot + 1;
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ThreadLockState GetThreadState() => t_state ?? CreateThreadState();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ThreadLockState CreateThreadState() => t_state = new ThreadLockState();

    /// <summary>
    /// Attempts to begin an optimistic lock-free read (single load, zero atomic writes, zero cache-line bouncing).
    /// Returns false when a writer is active or the lock is disposed (bit 0 of WriteSeq is set).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryBeginOptimisticRead(out long sequence)
    {
        sequence = Volatile.Read(ref _writer.WriteSeq);
        return (sequence & 1L) == 0;
    }

    /// <summary>
    /// Validates that no write or disposal began since <paramref name="sequence"/> was captured.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ValidateOptimisticRead(long sequence)
    {
        // On x86/x64 TSO, loads are never reordered with loads in hardware, and Volatile.Read prevents
        // RyuJIT from reordering loads across Volatile.Read boundaries. On weak-order architectures
        // (ARM64), emit a full barrier to guarantee prior speculative loads complete before re-reading WriteSeq.
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.X86))
            Interlocked.MemoryBarrier();
        return Volatile.Read(ref _writer.WriteSeq) == sequence;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsReadLockHeldByCurrentThread()
    {
        var state = t_state;
        return state is not null && state.GetReadDepth(this) > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsWriteLockHeldByCurrentThread() =>
        _writer.WriterThreadId == Environment.CurrentManagedThreadId;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetRecursiveReadCount()
    {
        var state = t_state;
        return state is null ? 0 : state.GetReadDepth(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetRecursiveWriteCount() =>
        _writer.WriterThreadId == Environment.CurrentManagedThreadId ? _writer.WriterRecursion : 0;

    internal void EnterReadLock()
    {
        var w = _writer;
        if (w.Disposed != 0) ThrowDisposed();

        int tid = Environment.CurrentManagedThreadId;
        var state = GetThreadState();

        // Fast re-entry: current thread already holds write lock or an enclosing read batch.
        if (w.WriterThreadId == tid)
        {
            state.IncrementRead(this, slot: -1);
            return;
        }

        if (state.TryIncrementExistingRead(this))
            return;

        int slot = GetThreadSlot();
        ref int slotCount = ref _slots[slot].Count;

        while (true)
        {
            if (w.Disposed != 0) ThrowDisposed();
            if (Volatile.Read(ref w.WritersWaiting) == 0)
            {
                // Full barrier via Interlocked.Increment forms Dekker pair with writer's WritersWaiting increment.
                Interlocked.Increment(ref slotCount);
                if (Volatile.Read(ref w.WritersWaiting) == 0)
                {
                    state.SetFirstRead(this, slot);
                    return;
                }
                Interlocked.Decrement(ref slotCount);
            }
            WaitForWriterDrain(w);
        }
    }

    internal void ExitReadLock()
    {
        var state = t_state;
        int slotToRelease = -1;
        if (state is null || !state.DecrementRead(this, out slotToRelease))
            ThrowSynchronizationLock();

        if (slotToRelease >= 0)
            Interlocked.Decrement(ref _slots[slotToRelease].Count);
    }

    /// <summary>
    /// Lightweight single-operation read entry that avoids ThreadLockState updates when not already in a batch.
    /// Returns the acquired reader slot index (&gt;= 0) to release in <see cref="ExitOperationRead"/>, or -1 if borrowed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int EnterOperationRead()
    {
        var w = _writer;
        if (w.Disposed != 0) ThrowDisposed();

        if (w.WriterThreadId == Environment.CurrentManagedThreadId)
            return -1;

        var state = t_state;
        if (state is not null && state.GetReadDepth(this) > 0)
            return -1;

        int slot = GetThreadSlot();
        if (Volatile.Read(ref w.WritersWaiting) == 0)
        {
            Interlocked.Increment(ref _slots[slot].Count);
            if (Volatile.Read(ref w.WritersWaiting) == 0)
                return slot;
            Interlocked.Decrement(ref _slots[slot].Count);
        }
        return EnterOperationReadSlow(w, slot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int EnterOperationReadSlow(WriterState w, int slot)
    {
        ref int slotCount = ref _slots[slot].Count;
        while (true)
        {
            if (w.Disposed != 0) ThrowDisposed();
            if (Volatile.Read(ref w.WritersWaiting) == 0)
            {
                Interlocked.Increment(ref slotCount);
                if (Volatile.Read(ref w.WritersWaiting) == 0)
                    return slot;
                Interlocked.Decrement(ref slotCount);
            }
            WaitForWriterDrain(w);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitOperationRead(int slot)
    {
        if (slot >= 0)
            Interlocked.Decrement(ref _slots[slot].Count);
    }

    internal void EnterWriteLock()
    {
        var w = _writer;
        if (w.Disposed != 0) ThrowDisposed();

        int tid = Environment.CurrentManagedThreadId;
        if (w.WriterThreadId == tid)
        {
            w.WriterRecursion++;
            return;
        }

        // Reject read-to-write upgrade while holding a read batch on this thread.
        var state = t_state;
        if (state is not null && state.GetReadDepth(this) > 0)
            ThrowReadToWriteRecursion();

        Monitor.Enter(w.Gate);
        bool acquired = false;
        try
        {
            if (w.Disposed != 0) ThrowDisposed();

            // Announce writer presence with full barrier (Dekker pair with reader slot increments).
            Interlocked.Increment(ref w.WritersWaiting);
            try
            {
                var slots = _slots;
                int activeSlots = Math.Min(slots.Length, Volatile.Read(ref s_nextThreadSlot) + 1);
                var spin = new SpinWait();
                for (int i = 0; i < activeSlots; i++)
                {
                    while (Volatile.Read(ref slots[i].Count) != 0)
                        spin.SpinOnce();
                }

                // Mark sequence ODD before any mutation begins so optimistic readers fall back and wait.
                Interlocked.Increment(ref w.WriteSeq);
                w.WriterThreadId = tid;
                w.WriterRecursion = 1;
                acquired = true;
            }
            catch
            {
                Interlocked.Decrement(ref w.WritersWaiting);
                Monitor.PulseAll(w.Gate);
                throw;
            }
        }
        finally
        {
            if (!acquired)
                Monitor.Exit(w.Gate);
        }
    }

    internal void ExitWriteLock()
    {
        var w = _writer;
        if (w.WriterThreadId != Environment.CurrentManagedThreadId)
            ThrowSynchronizationLock();

        if (--w.WriterRecursion > 0)
            return;

        w.WriterThreadId = 0;
        // Mark sequence EVEN: all mutations are now atomically visible to optimistic readers.
        Interlocked.Increment(ref w.WriteSeq);
        Interlocked.Decrement(ref w.WritersWaiting);
        if (Volatile.Read(ref w.ParkedReaders) > 0)
            Monitor.PulseAll(w.Gate);
        Monitor.Exit(w.Gate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WaitForWriterDrain(WriterState w)
    {
        var spin = new SpinWait();
        for (int s = 0; s < 16; s++)
        {
            if (Volatile.Read(ref w.WritersWaiting) == 0 || w.Disposed != 0)
                return;
            spin.SpinOnce();
        }
        lock (w.Gate)
        {
            Interlocked.Increment(ref w.ParkedReaders);
            try
            {
                while (Volatile.Read(ref w.WritersWaiting) != 0 && w.Disposed == 0)
                    Monitor.Wait(w.Gate);
            }
            finally
            {
                Interlocked.Decrement(ref w.ParkedReaders);
            }
        }
    }

    public void Dispose()
    {
        var w = _writer;
        if (Interlocked.Exchange(ref w.Disposed, 1) != 0)
            return;
        // Permanently set odd + sign bit in WriteSeq so optimistic readers detect disposal in 1 load.
        const long disposedBits = unchecked((long)0x80000000_00000001UL);
#if NET10_0_OR_GREATER
        Interlocked.Or(ref w.WriteSeq, disposedBits);
#else
        long prev;
        do
        {
            prev = Volatile.Read(ref w.WriteSeq);
        } while (Interlocked.CompareExchange(ref w.WriteSeq, prev | disposedBits, prev) != prev);
#endif
        lock (w.Gate)
        {
            Monitor.PulseAll(w.Gate);
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowDisposed() => throw new ObjectDisposedException(nameof(OctreeWorld));

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowReadToWriteRecursion() =>
        throw new LockRecursionException("Write lock may not be acquired with read lock held.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowSynchronizationLock() =>
        throw new SynchronizationLockException("Lock is not held by the current thread.");

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedReaderSlot
    {
        [FieldOffset(0)] public int Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal sealed class WriterState
    {
        // Pad ahead of hot WriteSeq to avoid sharing with object header or neighboring heap allocations.
        private long _pad0, _pad1, _pad2, _pad3, _pad4, _pad5, _pad6, _pad7;
        public long WriteSeq;
        public volatile int WriterThreadId;
        public int WriterRecursion;
        public int WritersWaiting;
        public int ParkedReaders;
        public volatile int Disposed;
        public readonly object Gate = new();
        private long _pad8, _pad9, _pad10, _pad11, _pad12, _pad13, _pad14, _pad15;
    }

    /// <summary>
    /// Zero-allocation per-thread recursion tracker for up to 4 simultaneously held worlds
    /// (with overflow dictionary only for rare &gt;4 nested simultaneous worlds).
    /// </summary>
    private sealed class ThreadLockState
    {
        private Entry _e0, _e1, _e2, _e3;
        private Dictionary<ScalableWorldLock, Entry>? _overflow;

        private struct Entry
        {
            public ScalableWorldLock? Lock;
            public int ReadDepth;
            public int Slot;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetReadDepth(ScalableWorldLock target)
        {
            if (ReferenceEquals(_e0.Lock, target)) return _e0.ReadDepth;
            if (ReferenceEquals(_e1.Lock, target)) return _e1.ReadDepth;
            if (ReferenceEquals(_e2.Lock, target)) return _e2.ReadDepth;
            if (ReferenceEquals(_e3.Lock, target)) return _e3.ReadDepth;
            return _overflow is not null && _overflow.TryGetValue(target, out var entry) ? entry.ReadDepth : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryIncrementExistingRead(ScalableWorldLock target)
        {
            if (ReferenceEquals(_e0.Lock, target)) { _e0.ReadDepth++; return true; }
            if (ReferenceEquals(_e1.Lock, target)) { _e1.ReadDepth++; return true; }
            if (ReferenceEquals(_e2.Lock, target)) { _e2.ReadDepth++; return true; }
            if (ReferenceEquals(_e3.Lock, target)) { _e3.ReadDepth++; return true; }
            if (_overflow is not null && _overflow.TryGetValue(target, out var entry))
            {
                entry.ReadDepth++;
                _overflow[target] = entry;
                return true;
            }
            return false;
        }

        public void IncrementRead(ScalableWorldLock target, int slot)
        {
            if (TryIncrementExistingRead(target)) return;
            SetFirstRead(target, slot);
        }

        public void SetFirstRead(ScalableWorldLock target, int slot)
        {
            var entry = new Entry { Lock = target, ReadDepth = 1, Slot = slot };
            if (_e0.Lock is null) { _e0 = entry; return; }
            if (_e1.Lock is null) { _e1 = entry; return; }
            if (_e2.Lock is null) { _e2 = entry; return; }
            if (_e3.Lock is null) { _e3 = entry; return; }
            (_overflow ??= new Dictionary<ScalableWorldLock, Entry>())[target] = entry;
        }

        public bool DecrementRead(ScalableWorldLock target, out int slotToRelease)
        {
            slotToRelease = -1;
            if (ReferenceEquals(_e0.Lock, target))
            {
                if (--_e0.ReadDepth == 0) { slotToRelease = _e0.Slot; _e0 = default; }
                return true;
            }
            if (ReferenceEquals(_e1.Lock, target))
            {
                if (--_e1.ReadDepth == 0) { slotToRelease = _e1.Slot; _e1 = default; }
                return true;
            }
            if (ReferenceEquals(_e2.Lock, target))
            {
                if (--_e2.ReadDepth == 0) { slotToRelease = _e2.Slot; _e2 = default; }
                return true;
            }
            if (ReferenceEquals(_e3.Lock, target))
            {
                if (--_e3.ReadDepth == 0) { slotToRelease = _e3.Slot; _e3 = default; }
                return true;
            }
            if (_overflow is not null && _overflow.TryGetValue(target, out var entry))
            {
                if (--entry.ReadDepth == 0) { slotToRelease = entry.Slot; _overflow.Remove(target); }
                else _overflow[target] = entry;
                return true;
            }
            return false;
        }
    }
}
