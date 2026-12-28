using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tedd.Voxtree;

/// <summary>Workload execution profile hint for <see cref="VoxelWorkScheduler"/> dynamic hardware adaptation.</summary>
internal enum VoxelWorkProfile
{
    /// <summary>Coherence-sensitive / moderate work: confine to last L3 domain while capacity fits.</summary>
    CoherenceSensitive = 0,
    /// <summary>Heavy compute-bound work (encoding, decoding, compression): scale across all physical cores / L3 domains.</summary>
    ComputeHeavy = 1,
    /// <summary>Memory-bandwidth-bound sweeps (dense conversion, bulk copies): scale up to physical core / bandwidth sweet spot.</summary>
    BandwidthBound = 2
}

/// <summary>Global runtime configuration for Voxtree's L3-aware adaptive multi-threaded scheduler.</summary>
public static class VoxelParallelOptions
{
    private static volatile int s_placementMode = (int)VoxelThreadPlacementMode.Adaptive;
    private static volatile int s_maxDegreeOfParallelism;
    private static volatile bool s_dynamicLoadAdaptation = true;

    /// <summary>Gets or sets the thread placement policy across discovered L3 cache domains.</summary>
    public static VoxelThreadPlacementMode PlacementMode
    {
        get => (VoxelThreadPlacementMode)s_placementMode;
        set
        {
            if (value < VoxelThreadPlacementMode.Adaptive || value > VoxelThreadPlacementMode.Unpinned)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (Interlocked.Exchange(ref s_placementMode, (int)value) != (int)value)
                VoxelWorkScheduler.RequestAffinityRefresh();
        }
    }

    /// <summary>
    /// Gets or sets the maximum worker concurrency (0 = automatic hardware-adapted default).
    /// Setting to 1 forces strictly single-threaded inline execution.
    /// </summary>
    public static int MaxDegreeOfParallelism
    {
        get => s_maxDegreeOfParallelism;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            s_maxDegreeOfParallelism = value;
        }
    }

    /// <summary>
    /// Gets or sets whether the scheduler dynamically adapts concurrency and widens L3 affinity
    /// when external host CPU load or concurrent caller contention is detected.
    /// </summary>
    public static bool DynamicLoadAdaptation
    {
        get => s_dynamicLoadAdaptation;
        set => s_dynamicLoadAdaptation = value;
    }

    /// <summary>Gets whether the scheduler is currently widened across L3 domains due to detected host contention.</summary>
    public static bool IsDynamicallyWidened => VoxelWorkScheduler.IsWidenedForLoad;
}

/// <summary>
/// Zero-allocation steady-state, L3-cache-domain-aware persistent shard worker pool with dynamic
/// adaptation to hardware topology, workload size, nested/concurrent callers, and external host load.
/// </summary>
internal static unsafe class VoxelWorkScheduler
{
    [ThreadStatic]
    private static bool t_isPoolWorker;

    private static readonly VoxelHardwareTopology s_topology = VoxelHardwareTopology.Current;
    private static readonly int s_physicalCores = s_topology.PhysicalCoreCount;
    private static readonly int s_logicalCores = s_topology.LogicalProcessorCount;
    private static readonly int s_lastL3Logical = s_topology.LastL3DomainIndex >= 0
        ? s_topology.DomainsArray[s_topology.LastL3DomainIndex].LogicalThreadCount
        : s_logicalCores;
    private static readonly int s_lastL3Physical = s_topology.LastL3DomainIndex >= 0
        ? s_topology.DomainsArray[s_topology.LastL3DomainIndex].PhysicalCoreCount
        : s_physicalCores;

    // Dedicated background shard helpers = min(logicalCores - 1, 63); caller participates as well.
    private static readonly int s_maxWorkers = Math.Max(0, Math.Min(s_logicalCores - 1, 63));
    private static readonly int s_lastL3WorkerBoundary = Math.Min(s_maxWorkers, Math.Max(1, s_lastL3Physical));

    private static readonly object s_initGate = new();
    private static volatile bool s_initialized;
    private static WorkerSlot[]? s_workers;
    private static object[]? s_workerGates;
    private static (ushort Group, ulong Mask)[]? s_affinities;

    private static JobState? s_activeJob;
    private static int s_activeCallers;
    private static int s_dispatchEpoch;
    private static int s_affinityGeneration;

    // Dynamic load adaptation telemetry with hysteresis.
    private static volatile int s_widenedForLoad; // 0 = confined, 1 = widened under external host load
    private static int s_highLatencyStreak;
    private static int s_lowLatencyStreak;
    private static readonly long s_highWakeThresholdTicks = Math.Max(1, Stopwatch.Frequency / 2000); // ~0.5 ms stall
    private static readonly long s_lowWakeThresholdTicks = Math.Max(1, Stopwatch.Frequency / 8000); // ~0.125 ms clean wake

    // Fixed ring of pre-allocated JobState instances (zero steady-state allocation, immune to reuse races).
    private static readonly JobState[] s_jobRing = [new(), new(), new(), new()];

    internal static bool IsWidenedForLoad => s_widenedForLoad != 0;

    internal static void RequestAffinityRefresh()
    {
        if (!s_initialized) return;
        s_affinities = s_topology.BuildWorkerAffinities(s_maxWorkers, VoxelParallelOptions.PlacementMode);
        Interlocked.Increment(ref s_affinityGeneration);
        var workers = s_workers;
        var gates = s_workerGates;
        if (workers is null || gates is null) return;
        for (int i = 0; i < workers.Length; i++)
        {
            if (Volatile.Read(ref workers[i].IsParked) != 0)
            {
                lock (gates[i]) Monitor.Pulse(gates[i]);
            }
        }
    }

    /// <summary>
    /// Computes optimal concurrency (including caller) based on item count, workload profile,
    /// discovered L3/core topology, active concurrent callers, and dynamic load state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ComputeTargetConcurrency(int itemCount, VoxelWorkProfile profile)
    {
        if (itemCount <= 1 || s_maxWorkers == 0 || t_isPoolWorker)
            return 1;

        int configuredMax = VoxelParallelOptions.MaxDegreeOfParallelism;
        if (configuredMax == 1)
            return 1;

        int maxByProfile = profile switch
        {
            // Coherence-sensitive work prefers staying inside the last L3 domain while shard count fits.
            VoxelWorkProfile.CoherenceSensitive => itemCount <= s_lastL3Logical
                ? Math.Min(itemCount, s_lastL3Physical)
                : Math.Min(itemCount, s_physicalCores),
            // Bandwidth-bound sweeps peak near physical core count without SMT contention.
            VoxelWorkProfile.BandwidthBound => Math.Min(itemCount, s_physicalCores),
            // Compute-heavy work (varint codecs, Zstd, octrees) scales across all physical cores (and SMT if abundant work).
            _ => itemCount >= s_logicalCores * 2
                ? Math.Min(itemCount, s_logicalCores)
                : Math.Min(itemCount, s_physicalCores)
        };

        if (configuredMax > 0 && maxByProfile > configuredMax)
            maxByProfile = configuredMax;

        if (VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.LastL3Confined)
            maxByProfile = Math.Min(maxByProfile, Math.Max(1, s_lastL3Logical));

        if (VoxelParallelOptions.DynamicLoadAdaptation)
        {
            int callers = Volatile.Read(ref s_activeCallers);
            if (callers > 1)
                maxByProfile = Math.Max(1, maxByProfile / callers);
        }

        return Math.Max(1, Math.Min(itemCount, maxByProfile));
    }

    /// <summary>Executes managed work items <c>0 .. itemCount - 1</c> in parallel on the L3-aware shard pool.</summary>
    internal static void Execute(int itemCount, VoxelWorkProfile profile, Action<int> body)
    {
        if (itemCount <= 0) return;

        int concurrency = ComputeTargetConcurrency(itemCount, profile);
        if (concurrency <= 1)
        {
            for (int i = 0; i < itemCount; i++) body(i);
            return;
        }

        ExecuteCore(itemCount, concurrency, body, fnPtr: null, managedState: null, state: IntPtr.Zero);
    }

#if NET10_0_OR_GREATER
    /// <summary>
    /// Zero-allocation function-pointer dispatch over unmanaged caller state and an optional GC-tracked object.
    /// Guarantees every worker exits before returning so <c>fixed</c> span pointers remain valid.
    /// </summary>
    internal static void Execute(int itemCount, VoxelWorkProfile profile,
        delegate*<object?, nint, int, void> fnPtr, object? managedState, nint nativeState)
    {
        if (itemCount <= 0) return;

        int concurrency = ComputeTargetConcurrency(itemCount, profile);
        if (concurrency <= 1)
        {
            for (int i = 0; i < itemCount; i++) fnPtr(managedState, nativeState, i);
            return;
        }

        ExecuteCore(itemCount, concurrency, body: null, fnPtr: fnPtr, managedState: managedState, state: nativeState);
    }
#endif

    private static void ExecuteCore(int itemCount, int concurrency,
        Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        void* fnPtr,
#endif
        object? managedState,
        IntPtr state)
    {
        int callers = Interlocked.Increment(ref s_activeCallers);
        try
        {
            if (VoxelParallelOptions.DynamicLoadAdaptation && callers > 1)
            {
                concurrency = Math.Max(1, concurrency / callers);
                if (concurrency <= 1)
                {
                    RunInline(itemCount, body, fnPtr, managedState, state);
                    return;
                }
            }

            EnsureInitialized();

            int epoch = Interlocked.Increment(ref s_dispatchEpoch);
            var job = s_jobRing[epoch & 3];
            if (Volatile.Read(ref job.ActiveHelpers) != 0)
                SpinWaitNoSleep1(ref job.ActiveHelpers);

            int helperCount = Math.Min(concurrency - 1, s_maxWorkers);
            if (Interlocked.CompareExchange(ref s_activeJob, job, null) == null)
            {
                job.Reset(epoch, itemCount, helperCount, body, fnPtr, managedState, state);
                Interlocked.MemoryBarrier();
                try
                {
                    PublishToWorkers(helperCount, epoch);

                    // Caller participates directly on the shared work-stealing counter.
                    RunWorkerLoop(job, isHelper: false);
                }
                finally
                {
                    // Strict Dekker shutdown handshake: mark finished + full barrier BEFORE checking ActiveHelpers.
                    Volatile.Write(ref job.Finished, 1);
                    Volatile.Write(ref s_activeJob, null);
                    Interlocked.MemoryBarrier();

                    if (Volatile.Read(ref job.ActiveHelpers) > 0)
                        SpinWaitNoSleep1(ref job.ActiveHelpers);

                    long elapsedTicks = Stopwatch.GetTimestamp() - job.DispatchTimestamp;
                    long maxJoinDelay = Volatile.Read(ref job.MaxJoinDelayTicks);
                    int helpersJoined = Volatile.Read(ref job.HelpersJoined);
                    var ex = job.Exception;
                    job.ClearReferences();

                    if (VoxelParallelOptions.DynamicLoadAdaptation && helperCount > 0)
                        UpdateLoadAdaptation(maxJoinDelay, elapsedTicks, helpersJoined);

                    if (ex is not null)
                        ExceptionDispatchInfo.Capture(ex).Throw();
                }
                return;
            }

            ExecuteConcurrentFallback(itemCount, concurrency, body, fnPtr, managedState, state);
        }
        finally
        {
            Interlocked.Decrement(ref s_activeCallers);
        }
    }

    // Never invokes Thread.Sleep(1) (which causes 15.6ms stalls on Windows default timer resolution!).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SpinWaitNoSleep1(ref int activeHelpers)
    {
        int spins = 0;
        while (Volatile.Read(ref activeHelpers) > 0)
        {
            if (spins < 64)
            {
                Thread.SpinWait(16);
                spins++;
            }
            else
            {
                Thread.Yield();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunInline(int itemCount, Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        void* fnPtr,
#endif
        object? managedState,
        IntPtr state)
    {
#if NET10_0_OR_GREATER
        if (fnPtr != null)
        {
            for (int i = 0; i < itemCount; i++) fnPtr(managedState, state, i);
            return;
        }
#endif
        for (int i = 0; i < itemCount; i++) body!(i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PublishToWorkers(int helperCount, int epoch)
    {
        var workers = s_workers!;
        var gates = s_workerGates!;
        // First publish all epochs with zero locks so already-spinning workers launch immediately in parallel!
        for (int i = 0; i < helperCount; i++)
            Volatile.Write(ref workers[i].TargetEpoch, epoch);

        Interlocked.MemoryBarrier();

        // Only pulse individual worker gates for workers that were actually parked (zero shared-gate convoy!).
        for (int i = 0; i < helperCount; i++)
        {
            if (Volatile.Read(ref workers[i].IsParked) != 0)
            {
                var gate = gates[i];
                lock (gate)
                {
                    Monitor.Pulse(gate);
                }
            }
        }
    }

    private static void UpdateLoadAdaptation(long maxJoinDelayTicks, long jobElapsedTicks, int helpersJoined)
    {
        if (VoxelParallelOptions.PlacementMode != VoxelThreadPlacementMode.Adaptive)
            return;

        // Detect external contention on the confined L3 domain either via slow helper wakeups
        // or complete helper starvation on a non-trivial job.
        bool stalled = maxJoinDelayTicks > s_highWakeThresholdTicks ||
                       (helpersJoined == 0 && jobElapsedTicks > s_highWakeThresholdTicks);

        if (stalled)
        {
            s_lowLatencyStreak = 0;
            if (Interlocked.Increment(ref s_highLatencyStreak) >= 3 && s_widenedForLoad == 0)
            {
                s_widenedForLoad = 1;
                SignalAffinityRefresh();
            }
        }
        else if (helpersJoined > 0 && maxJoinDelayTicks < s_lowWakeThresholdTicks)
        {
            s_highLatencyStreak = 0;
            if (s_widenedForLoad != 0 && Interlocked.Increment(ref s_lowLatencyStreak) >= 12)
            {
                s_widenedForLoad = 0;
                SignalAffinityRefresh();
            }
        }
    }

    private static void SignalAffinityRefresh()
    {
        Interlocked.Increment(ref s_affinityGeneration);
        var workers = s_workers;
        var gates = s_workerGates;
        if (workers is null || gates is null) return;
        for (int i = 0; i < workers.Length; i++)
        {
            if (Volatile.Read(ref workers[i].IsParked) != 0)
            {
                lock (gates[i]) Monitor.Pulse(gates[i]);
            }
        }
    }

    private static void RunWorkerLoop(JobState job, bool isHelper)
    {
        if (isHelper)
        {
            Interlocked.Increment(ref job.HelpersJoined);
            long delay = Stopwatch.GetTimestamp() - job.DispatchTimestamp;
            if (delay > Volatile.Read(ref job.MaxJoinDelayTicks))
                Volatile.Write(ref job.MaxJoinDelayTicks, delay);
        }

        int count = job.ItemCount;
        var body = job.Body;
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr = job.FnPtr;
        object? managedState = job.ManagedState;
        nint state = job.State;
#endif
        try
        {
            while (true)
            {
                if (Volatile.Read(ref job.Aborted) != 0)
                    return;
                int index = Interlocked.Increment(ref job.NextIndex) - 1;
                if (index >= count)
                    return;
#if NET10_0_OR_GREATER
                if (fnPtr != null) fnPtr(managedState, state, index);
                else body!(index);
#else
                body!(index);
#endif
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref job.Exception, ex, null);
            Volatile.Write(ref job.Aborted, 1);
        }
    }

    private static void ExecuteConcurrentFallback(int itemCount, int concurrency, Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        void* fnPtr,
#endif
        object? managedState,
        IntPtr state)
    {
        int workers = Math.Min(concurrency, itemCount);
        using var done = new CountdownEvent(workers - 1);
        var shared = new FallbackState(itemCount, body, fnPtr, managedState, state, done);
        for (int w = 1; w < workers; w++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static obj =>
            {
                var s = (FallbackState)obj!;
                try
                {
                    while (Volatile.Read(ref s.Error) is null)
                    {
                        int i = Interlocked.Increment(ref s.Next) - 1;
                        if (i >= s.Count) break;
                        s.Invoke(i);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref s.Error, ex, null);
                }
                finally
                {
                    s.Done.Signal();
                }
            }, shared);
        }

        try
        {
            while (Volatile.Read(ref shared.Error) is null)
            {
                int i = Interlocked.Increment(ref shared.Next) - 1;
                if (i >= itemCount) break;
                shared.Invoke(i);
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref shared.Error, ex, null);
        }
        finally
        {
            done.Wait();
        }

        if (shared.Error is not null)
            ExceptionDispatchInfo.Capture(shared.Error).Throw();
    }

    private sealed class FallbackState
    {
        public readonly int Count;
        private readonly Action<int>? _body;
#if NET10_0_OR_GREATER
        private readonly delegate*<object?, nint, int, void> _fnPtr;
        private readonly object? _managedState;
        private readonly nint _state;
#endif
        public readonly CountdownEvent Done;
        public int Next;
        public Exception? Error;

        public FallbackState(int count, Action<int>? body,
#if NET10_0_OR_GREATER
            delegate*<object?, nint, int, void> fnPtr,
#else
            void* fnPtr,
#endif
            object? managedState,
            IntPtr state, CountdownEvent done)
        {
            Count = count;
            _body = body;
#if NET10_0_OR_GREATER
            _fnPtr = fnPtr;
            _managedState = managedState;
            _state = state;
#endif
            Done = done;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(int index)
        {
#if NET10_0_OR_GREATER
            if (_fnPtr != null) _fnPtr(_managedState, _state, index);
            else _body!(index);
#else
            _body!(index);
#endif
        }
    }

    private static void EnsureInitialized()
    {
        if (s_initialized) return;
        lock (s_initGate)
        {
            if (s_initialized) return;
            s_affinities = s_topology.BuildWorkerAffinities(s_maxWorkers, VoxelParallelOptions.PlacementMode);
            var workers = new WorkerSlot[s_maxWorkers];
            var gates = new object[s_maxWorkers];
            for (int i = 0; i < s_maxWorkers; i++) gates[i] = new object();
            s_workers = workers;
            s_workerGates = gates;
            for (int i = 0; i < s_maxWorkers; i++)
            {
                int workerId = i;
                var thread = new Thread(() => WorkerMain(workerId))
                {
                    IsBackground = true,
                    Name = i < s_lastL3WorkerBoundary
                        ? $"Voxtree-L3Shard-{workerId}"
                        : $"Voxtree-SpillShard-{workerId}"
                };
                thread.Start();
            }
            s_initialized = true;
        }
    }

    private static void WorkerMain(int workerId)
    {
        t_isPoolWorker = true;
        var workers = s_workers!;
        var gate = s_workerGates![workerId];
        int appliedGen = -1;
        int lastHandledEpoch = 0;

        while (true)
        {
            int gen = Volatile.Read(ref s_affinityGeneration);
            if (gen != appliedGen)
            {
                ApplyWorkerAffinity(workerId);
                appliedGen = gen;
            }

            int targetEpoch = Volatile.Read(ref workers[workerId].TargetEpoch);
            if (targetEpoch != lastHandledEpoch)
            {
                lastHandledEpoch = targetEpoch;
                var job = Volatile.Read(ref s_activeJob);
                if (job is not null && workerId < job.HelperCount)
                {
                    Interlocked.Increment(ref job.ActiveHelpers);
                    try
                    {
                        if (job.Epoch == targetEpoch)
                        {
                            long wakeDelay = Stopwatch.GetTimestamp() - job.DispatchTimestamp;
                            if (wakeDelay > Volatile.Read(ref job.MaxJoinDelayTicks))
                                Volatile.Write(ref job.MaxJoinDelayTicks, wakeDelay);
                            if (Volatile.Read(ref job.Finished) == 0)
                                RunWorkerLoop(job, isHelper: true);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref job.ActiveHelpers);
                    }
                }
                continue;
            }

            // Pure PAUSE spin (~50 us) with ZERO Thread.Sleep(1), then park cleanly at 0% idle CPU.
            bool woke = false;
            for (int s = 0; s < 256; s++)
            {
                Thread.SpinWait(16);
                if (Volatile.Read(ref workers[workerId].TargetEpoch) != lastHandledEpoch)
                {
                    woke = true;
                    break;
                }
            }
            if (woke) continue;

            // Per-worker private gate: ZERO wake convoy across workers and ZERO missed wakeups!
            lock (gate)
            {
                Volatile.Write(ref workers[workerId].IsParked, 1);
                Interlocked.MemoryBarrier();
                try
                {
                    while (Volatile.Read(ref workers[workerId].TargetEpoch) == lastHandledEpoch &&
                           Volatile.Read(ref s_affinityGeneration) == appliedGen)
                    {
                        Monitor.Wait(gate);
                    }
                }
                finally
                {
                    Volatile.Write(ref workers[workerId].IsParked, 0);
                }
            }
        }
    }

    private static void ApplyWorkerAffinity(int workerId)
    {
        if (s_widenedForLoad != 0 || VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Unpinned)
        {
            VoxelHardwareTopology.TryClearCurrentThreadAffinity(s_topology.ProcessAffinityMask);
            return;
        }

        var affinities = s_affinities;
        if (affinities is not null && (uint)workerId < (uint)affinities.Length)
        {
            var (group, mask) = affinities[workerId];
            if (mask != 0)
                VoxelHardwareTopology.TrySetCurrentThreadAffinity(group, mask, out _);
            else
                VoxelHardwareTopology.TryClearCurrentThreadAffinity(s_topology.ProcessAffinityMask);
        }
    }

    // 128-byte cache-line-padded per-worker slot eliminates false sharing across sibling cores/CCDs (PAR-01).
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct WorkerSlot
    {
        [FieldOffset(0)] public int TargetEpoch;
        [FieldOffset(64)] public int IsParked;
    }

    private sealed class JobState
    {
        public int Epoch;
        public int ItemCount;
        public int HelperCount;
        public Action<int>? Body;
#if NET10_0_OR_GREATER
        public delegate*<object?, nint, int, void> FnPtr;
        public object? ManagedState;
        public nint State;
#endif
        public long DispatchTimestamp;
        public int NextIndex;
        public int ActiveHelpers;
        public int HelpersJoined;
        public int Finished;
        public int Aborted;
        public long MaxJoinDelayTicks;
        public Exception? Exception;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset(int epoch, int itemCount, int helperCount, Action<int>? body,
#if NET10_0_OR_GREATER
            delegate*<object?, nint, int, void> fnPtr,
#else
            void* fnPtr,
#endif
            object? managedState,
            IntPtr state)
        {
            Epoch = epoch;
            ItemCount = itemCount;
            HelperCount = helperCount;
            Body = body;
#if NET10_0_OR_GREATER
            FnPtr = fnPtr;
            ManagedState = managedState;
            State = state;
#endif
            DispatchTimestamp = Stopwatch.GetTimestamp();
            NextIndex = 0;
            HelpersJoined = 0;
            Finished = 0;
            Aborted = 0;
            MaxJoinDelayTicks = 0;
            Exception = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearReferences()
        {
            Body = null;
            Exception = null;
#if NET10_0_OR_GREATER
            FnPtr = null;
            ManagedState = null;
            State = 0;
#endif
        }
    }
}
