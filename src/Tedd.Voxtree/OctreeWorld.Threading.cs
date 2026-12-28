using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Tedd.Voxtree;

public sealed partial class OctreeWorld : IDisposable
{
    private readonly ScalableWorldLock _lock = new();

    /// <summary>Holds a shared lock across multiple calls on this world.</summary>
    /// <remarks>
    /// Use a synchronous using scope. Other readers may run concurrently; writers wait.
    /// Writes inside a read batch throw <see cref="LockRecursionException"/>.
    /// </remarks>
    public Batch BeginReadBatch()
    {
        _lock.EnterReadLock();
        return new Batch(_lock, write: false);
    }

    /// <summary>Holds an exclusive lock across multiple reads and writes on this world.</summary>
    /// <remarks>
    /// Changes become visible to other threads when the outermost batch ends. This is
    /// mutual exclusion, not rollback: failures leave preceding successful operations applied.
    /// Build chunk snapshots before entering the batch to minimize time blocking readers.
    /// </remarks>
    /// <exception cref="LockRecursionException">The thread holds only a read batch.</exception>
    public Batch BeginWriteBatch()
    {
        _lock.EnterWriteLock();
        return new Batch(_lock, write: true);
    }

    /// <summary>A stack-only, thread-affine world lock scope.</summary>
    /// <remarks>
    /// Dispose on the creating thread in reverse acquisition order. Do not copy scopes
    /// or hold them across await. Compatible batches may nest; read-to-write upgrades
    /// are not supported. A default or already-disposed scope does nothing on disposal.
    /// </remarks>
    public ref struct Batch
    {
        private ScalableWorldLock? _owner;
        private readonly bool _write;
        private readonly int _threadId, _readDepth, _writeDepth;

        internal Batch(ScalableWorldLock owner, bool write)
        {
            _owner = owner;
            _write = write;
            _threadId = Environment.CurrentManagedThreadId;
            _readDepth = owner.GetRecursiveReadCount();
            _writeDepth = owner.GetRecursiveWriteCount();
        }

        /// <summary>Releases this batch's lock on the creating thread.</summary>
        public void Dispose()
        {
            var owner = _owner;
            if (owner is null) return;
            if (Environment.CurrentManagedThreadId != _threadId ||
                owner.GetRecursiveReadCount() != _readDepth || owner.GetRecursiveWriteCount() != _writeDepth)
                throw new SynchronizationLockException("Dispose batches on their creating thread in reverse acquisition order; do not copy them.");
            if (_write) owner.ExitWriteLock();
            else owner.ExitReadLock();
            _owner = null;
        }
    }

    // Ordinary calls borrow an enclosing batch's lock or acquire a cache-line-padded reader slot.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OperationLock ReadLock()
    {
        int slot = _lock.EnterOperationRead();
        return slot >= 0 ? new OperationLock(_lock, slot) : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private OperationLock WriteLock()
    {
        if (_lock.IsWriteLockHeldByCurrentThread()) return default;
        _lock.EnterWriteLock(); // Rejects attempts to upgrade an ordinary read batch.
        return new OperationLock(_lock, slot: -2);
    }

    private readonly struct OperationLock : IDisposable
    {
        private readonly ScalableWorldLock? _owner;
        // >= 0: acquired reader slot; -2: acquired write lock.
        private readonly int _slot;

        internal OperationLock(ScalableWorldLock owner, int slot)
        {
            _owner = owner;
            _slot = slot;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_owner is null) return;
            if (_slot == -2) _owner.ExitWriteLock();
            else _owner.ExitOperationRead(_slot);
        }
    }

    /// <summary>Releases synchronization resources after all users of this world have stopped.</summary>
    /// <remarks>Do not dispose concurrently with operations or while any batch is active.</remarks>
    public void Dispose() => _lock.Dispose();
}
