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
    BandwidthBound = 2,
    /// <summary>L3-resident working set (&lt;= a few MiB): strictly confine to last L3 physical cores while quiet to avoid cross-CCD coherence bouncing and Core 0 DPCs; widen only under load.</summary>
    LastL3 = 3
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
/// Uses per-worker 128B-padded monotonic slot handshakes for zero-RMW completion combined with
/// cache-line-padded dynamic work stealing so uneven items and preempted workers never stall (PAR-01, PAR-05, PAR-05b).
/// </summary>
internal static unsafe class VoxelWorkScheduler
{
    private const long StateActive = 1L;
    private const long StatePhase1Done = 2L;
    private const long StateDone = 3L;
    private const long StateCancelled = 4L;
    private const int Phase2Go = 1;
    private const int Phase2Skip = 2;

    [ThreadStatic]
    private static bool t_isPoolWorker;

    [ThreadStatic]
    private static int t_maxDopOverride;

    internal readonly struct MaxDopScope : IDisposable
    {
        private readonly int _previous;
        private readonly bool _active;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal MaxDopScope(int maxDop)
        {
            if (maxDop > 0)
            {
                _previous = t_maxDopOverride;
                t_maxDopOverride = maxDop;
                _active = true;
            }
            else
            {
                _previous = 0;
                _active = false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_active)
                t_maxDopOverride = _previous;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static MaxDopScope ScopeMaxDegreeOfParallelism(int maxDop) => new(maxDop);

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
    private static readonly int[] s_physicalFirstOrder = s_topology.BuildPhysicalFirstWorkerOrder(s_maxWorkers);
    private static readonly bool s_hasMultiDomainBanks;
    private static readonly byte[] s_cpuToDomain;
    private static readonly int[] s_domainWorkerStart;
    private static readonly int[] s_domainWorkerCount;

    static VoxelWorkScheduler()
    {
        s_hasMultiDomainBanks = s_topology.TryBuildCallerLocalL3Maps(
            s_maxWorkers, out s_cpuToDomain, out s_domainWorkerStart, out s_domainWorkerCount);
    }

    private static readonly object s_initGate = new();
    private static volatile bool s_initialized;
    private static WorkerSlot[]? s_workers;
    private static object[]? s_workerGates;
    private static (ushort Group, ulong Mask)[]? s_affinities;

    private static readonly JobState s_primaryJob = new();
    private static int s_primaryBusy;
    private static int s_activeCallers;
    private static long s_dispatchEpoch;
    private static int s_affinityGeneration;

    // Dynamic load adaptation telemetry with hysteresis.
    private static volatile int s_widenedForLoad; // 0 = confined, 1 = widened under external host load
    private static int s_highLatencyStreak;
    private static int s_lowLatencyStreak;
    private static readonly long s_highWakeThresholdTicks = Math.Max(1, Stopwatch.Frequency / 2000); // ~0.5 ms stall
    private static readonly long s_lowWakeThresholdTicks = Math.Max(1, Stopwatch.Frequency / 4000); // ~0.25 ms clean wake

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

        int scopeMax = t_maxDopOverride;
        if (scopeMax == 1)
            return 1;

        int configuredMax = VoxelParallelOptions.MaxDegreeOfParallelism;
        if (configuredMax == 1)
            return 1;
        if (scopeMax > 0 && (configuredMax == 0 || scopeMax < configuredMax))
            configuredMax = scopeMax;

        int maxByProfile = profile switch
        {
            // Strict last-L3 physical confinement for L3-resident chunks (PAR-05b): avoids cross-CCD Infinity Fabric bouncing.
            VoxelWorkProfile.LastL3 => s_widenedForLoad == 0
                ? Math.Min(itemCount, s_lastL3Physical)
                : Math.Min(itemCount, s_physicalCores),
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

        ExecuteCore(itemCount, concurrency, profile, body, fnPtr: null, managedState: null, state: IntPtr.Zero);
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

        ExecuteCore(itemCount, concurrency, profile, body: null, fnPtr: fnPtr, managedState: managedState, state: nativeState);
    }
#else
    /// <summary>
    /// Zero-allocation cached-delegate dispatch over unmanaged caller state and an optional GC-tracked object on netstandard2.1.
    /// </summary>
    internal static void Execute(int itemCount, VoxelWorkProfile profile,
        Action<object?, nint, int> statefulBody, object? managedState, nint nativeState)
    {
        if (itemCount <= 0) return;

        int concurrency = ComputeTargetConcurrency(itemCount, profile);
        if (concurrency <= 1)
        {
            for (int i = 0; i < itemCount; i++) statefulBody(managedState, nativeState, i);
            return;
        }

        ExecuteCore(itemCount, concurrency, profile, body: null, fnPtr: statefulBody, managedState: managedState, state: nativeState);
    }
#endif

#if NET10_0_OR_GREATER
    /// <summary>
    /// Single-barrier 2-phase parallel execution on the L3-aware shard pool (ALG-07, MEM-11, PAR-05b).
    /// Phase 1 runs work-stealing tasks with per-thread <c>workerLane</c> (<c>0 .. concurrency-1</c>) so each core
    /// writes contiguously into its own L2-resident private slab. After Phase 1 drains, the caller runs
    /// <paramref name="midPhaseFn"/> (prefix sums / header) while active helpers spin hot on a padded gate,
    /// then releases all joined helpers in ~20 ns to stream their own L2-hot slabs directly into destination in Phase 2.
    /// </summary>
    internal static void ExecuteTwoPhase(
        int itemCount,
        VoxelWorkProfile profile,
        delegate*<object?, nint, int, int, void> phase1Fn,
        delegate*<object?, nint, int, bool> midPhaseFn,
        delegate*<object?, nint, int, void> phase2Fn,
        object? managedState,
        nint nativeState)
    {
        if (itemCount <= 0) return;

        int concurrency = ComputeTargetConcurrency(itemCount, profile);
        if (concurrency <= 1)
        {
            for (int i = 0; i < itemCount; i++) phase1Fn(managedState, nativeState, 0, i);
            if (midPhaseFn(managedState, nativeState, 1))
                phase2Fn(managedState, nativeState, 0);
            return;
        }

        ExecuteTwoPhaseCore(itemCount, concurrency, profile, phase1Fn, midPhaseFn, phase2Fn, managedState, nativeState);
    }

    private static void ExecuteTwoPhaseCore(
        int itemCount,
        int concurrency,
        VoxelWorkProfile profile,
        delegate*<object?, nint, int, int, void> phase1Fn,
        delegate*<object?, nint, int, bool> midPhaseFn,
        delegate*<object?, nint, int, void> phase2Fn,
        object? managedState,
        IntPtr state)
#else
    internal static void ExecuteTwoPhase(
        int itemCount,
        VoxelWorkProfile profile,
        Action<object?, nint, int, int> phase1Fn,
        Func<object?, nint, int, bool> midPhaseFn,
        Action<object?, nint, int> phase2Fn,
        object? managedState,
        nint nativeState)
    {
        if (itemCount <= 0) return;

        int concurrency = ComputeTargetConcurrency(itemCount, profile);
        if (concurrency <= 1)
        {
            for (int i = 0; i < itemCount; i++) phase1Fn(managedState, nativeState, 0, i);
            if (midPhaseFn(managedState, nativeState, 1))
                phase2Fn(managedState, nativeState, 0);
            return;
        }

        ExecuteTwoPhaseCore(itemCount, concurrency, profile, phase1Fn, midPhaseFn, phase2Fn, managedState, nativeState);
    }

    private static void ExecuteTwoPhaseCore(
        int itemCount,
        int concurrency,
        VoxelWorkProfile profile,
        Action<object?, nint, int, int> phase1Fn,
        Func<object?, nint, int, bool> midPhaseFn,
        Action<object?, nint, int> phase2Fn,
        object? managedState,
        IntPtr state)
#endif
    {
        int callers = Interlocked.Increment(ref s_activeCallers);
        try
        {
            if (VoxelParallelOptions.DynamicLoadAdaptation && callers > 1)
            {
                concurrency = Math.Max(1, concurrency / callers);
                if (concurrency <= 1)
                {
                    for (int i = 0; i < itemCount; i++) phase1Fn(managedState, state, 0, i);
                    if (midPhaseFn(managedState, state, 1))
                        phase2Fn(managedState, state, 0);
                    return;
                }
            }

            EnsureInitialized();

            if (Interlocked.CompareExchange(ref s_primaryBusy, 1, 0) == 0)
            {
                long epoch = ++s_dispatchEpoch;
                var job = s_primaryJob;
                int helperCount = Math.Min(concurrency - 1, s_maxWorkers);
                bool usePhysicalFirst = profile == VoxelWorkProfile.ComputeHeavy &&
                                        VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Adaptive &&
                                        helperCount > s_lastL3Physical;
                int workerStart = ResolveCallerL3WorkerStart(helperCount, usePhysicalFirst);
                bool trackWakeStats = VoxelParallelOptions.DynamicLoadAdaptation &&
                                      VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Adaptive &&
                                      helperCount > 0;

                job.ResetTwoPhase(epoch, itemCount, helperCount, trackWakeStats, phase1Fn, phase2Fn, managedState, state);
                bool phase1Drained = false;
                bool phase2Released = false;
                ulong joinedMask = 0UL;
                long maxJoinDelay = 0;
                int helpersJoined = 0;

                try
                {
                    PublishToWorkersTwoPhase(workerStart, helperCount, epoch, usePhysicalFirst);

                    // Caller executes Phase 1 on lane 0 in parallel with helpers (lanes 1..helperCount).
                    ExecuteTwoPhaseStealLoop(job, lane: 0);

                    joinedMask = DrainPhase1(workerStart, helperCount, epoch, usePhysicalFirst, trackWakeStats,
                        out maxJoinDelay, out helpersJoined);
                    phase1Drained = true;

                    bool runPhase2 = false;
                    if (job.Exception is null)
                    {
                        try
                        {
                            runPhase2 = midPhaseFn(managedState, state, helperCount + 1);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref job.Exception, ex, null);
                        }
                    }

                    Volatile.Write(ref job.Phase2Gate.Value, runPhase2 ? Phase2Go : Phase2Skip);
                    phase2Released = true;

                    if (runPhase2)
                    {
                        try
                        {
                            phase2Fn(managedState, state, 0);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref job.Exception, ex, null);
                        }
                    }
                }
                finally
                {
                    if (!phase1Drained)
                    {
                        Volatile.Write(ref job.Aborted.Value, 1);
                        Volatile.Write(ref job.Phase2Gate.Value, Phase2Skip);
                        phase2Released = true;
                        joinedMask = DrainPhase1(workerStart, helperCount, epoch, usePhysicalFirst, trackWakeStats,
                            out maxJoinDelay, out helpersJoined);
                    }
                    else if (!phase2Released)
                    {
                        Volatile.Write(ref job.Phase2Gate.Value, Phase2Skip);
                    }

                    DrainPhase2(workerStart, joinedMask, epoch, usePhysicalFirst);

                    long elapsedTicks = trackWakeStats ? Stopwatch.GetTimestamp() - job.DispatchTimestamp : 0;
                    var ex = job.Exception;
                    job.ClearReferences();
                    Volatile.Write(ref s_primaryBusy, 0);

                    if (trackWakeStats)
                        UpdateLoadAdaptation(maxJoinDelay, elapsedTicks, helpersJoined, helperCount);

                    if (ex is not null)
                        ExceptionDispatchInfo.Capture(ex).Throw();
                }
                return;
            }

            // Concurrent caller fallback: run inline on caller's own L2-hot lane 0 (zero oversubscription, zero alloc).
            for (int i = 0; i < itemCount; i++) phase1Fn(managedState, state, 0, i);
            if (midPhaseFn(managedState, state, 1))
                phase2Fn(managedState, state, 0);
        }
        finally
        {
            Interlocked.Decrement(ref s_activeCallers);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PulseParkedWorker(object gate)
    {
        lock (gate) Monitor.Pulse(gate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void YieldThread() => Thread.Yield();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PublishToWorkersTwoPhase(int workerStart, int helperCount, long epoch, bool usePhysicalFirst)
    {
        var workers = s_workers!;
        var gates = s_workerGates!;
        if (!usePhysicalFirst)
        {
            for (int k = 0; k < helperCount; k++)
            {
                int wid = workerStart + k;
                workers[wid].AssignedLane = k + 1;
                Volatile.Write(ref workers[wid].TargetEpoch, epoch);
            }

            Interlocked.MemoryBarrier();

            int end = workerStart + helperCount;
            for (int wid = workerStart; wid < end; wid++)
            {
                if (Volatile.Read(ref workers[wid].IsParked) != 0)
                    PulseParkedWorker(gates[wid]);
            }
            return;
        }

        var order = s_physicalFirstOrder;
        for (int k = 0; k < helperCount; k++)
        {
            int wid = order[k];
            workers[wid].AssignedLane = k + 1;
            Volatile.Write(ref workers[wid].TargetEpoch, epoch);
        }

        Interlocked.MemoryBarrier();

        for (int k = 0; k < helperCount; k++)
        {
            int wid = order[k];
            if (Volatile.Read(ref workers[wid].IsParked) != 0)
                PulseParkedWorker(gates[wid]);
        }
    }

    private static ulong DrainPhase1(int workerStart, int helperCount, long epoch,
        bool usePhysicalFirst, bool trackWakeStats, out long maxJoinDelay, out int helpersJoined)
    {
        var workers = s_workers!;
        var order = s_physicalFirstOrder;
        long baseThreshold = epoch << 3;
        long activeState = baseThreshold | StateActive;
        long phase1DoneState = baseThreshold | StatePhase1Done;
        long doneState = baseThreshold | StateDone;
        long cancelledState = baseThreshold | StateCancelled;

        maxJoinDelay = 0;
        helpersJoined = 0;
        ulong joinedMask = 0UL;
        ulong activeMask = 0UL;

        for (int k = 0; k < helperCount; k++)
        {
            int wid = usePhysicalFirst ? order[k] : (workerStart + k);
            long s = Volatile.Read(ref workers[wid].SlotState);
            if (s == phase1DoneState)
            {
                joinedMask |= 1UL << k;
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
                continue;
            }
            if (s == doneState)
            {
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
                continue;
            }
            if (s < baseThreshold)
            {
                long prev = Interlocked.CompareExchange(ref workers[wid].SlotState, cancelledState, s);
                if (prev == s)
                    continue;
                s = prev;
            }
            if (s == phase1DoneState)
            {
                joinedMask |= 1UL << k;
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
            }
            else if (s == doneState)
            {
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
            }
            else if (s == activeState)
            {
                activeMask |= 1UL << k;
            }
        }

        while (activeMask != 0UL)
        {
#if NET10_0_OR_GREATER
            int k = System.Numerics.BitOperations.TrailingZeroCount(activeMask);
#else
            int k = Tree64BitOps.TrailingZeroCount(activeMask);
#endif
            activeMask &= activeMask - 1UL;
            int wid = usePhysicalFirst ? order[k] : (workerStart + k);
            long s = Volatile.Read(ref workers[wid].SlotState);
            if (s == activeState)
            {
                int spins = 0;
                do
                {
                    if (spins < 64) { Thread.SpinWait(8); spins++; }
                    else YieldThread();
                    s = Volatile.Read(ref workers[wid].SlotState);
                } while (s == activeState);
            }
            if (s == phase1DoneState)
                joinedMask |= 1UL << k;
            helpersJoined++;
            if (trackWakeStats)
            {
                long d = workers[wid].LastWakeDelayTicks;
                if (d > maxJoinDelay) maxJoinDelay = d;
            }
        }

        return joinedMask;
    }

    private static void DrainPhase2(int workerStart, ulong joinedMask, long epoch, bool usePhysicalFirst)
    {
        if (joinedMask == 0UL)
            return;

        var workers = s_workers!;
        var order = s_physicalFirstOrder;
        long doneState = (epoch << 3) | StateDone;

        while (joinedMask != 0UL)
        {
#if NET10_0_OR_GREATER
            int k = System.Numerics.BitOperations.TrailingZeroCount(joinedMask);
#else
            int k = Tree64BitOps.TrailingZeroCount(joinedMask);
#endif
            joinedMask &= joinedMask - 1UL;
            int wid = usePhysicalFirst ? order[k] : (workerStart + k);
            if (Volatile.Read(ref workers[wid].SlotState) != doneState)
            {
                int spins = 0;
                do
                {
                    if (spins < 64) { Thread.SpinWait(8); spins++; }
                    else YieldThread();
                } while (Volatile.Read(ref workers[wid].SlotState) != doneState);
            }
        }
    }

    private static bool ExecuteTwoPhaseStealLoop(JobState job, int lane)
    {
        int count = job.ItemCount;
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, int, void> fnPtr = job.Phase1Fn;
#else
        Action<object?, nint, int, int> fnPtr = job.Phase1Fn!;
#endif
        object? managedState = job.ManagedState;
        nint state = job.State;
        bool didWork = false;
        try
        {
            while (Volatile.Read(ref job.Aborted.Value) == 0)
            {
                int index = Interlocked.Increment(ref job.NextIndex.Value) - 1;
                if (index >= count)
                    return didWork;
                didWork = true;
                fnPtr(managedState, state, lane, index);
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref job.Exception, ex, null);
            Volatile.Write(ref job.Aborted.Value, 1);
        }
        return didWork;
    }

    private static void ExecuteCore(int itemCount, int concurrency, VoxelWorkProfile profile,
        Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        Action<object?, nint, int>? fnPtr,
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

            if (Interlocked.CompareExchange(ref s_primaryBusy, 1, 0) == 0)
            {
                long epoch = ++s_dispatchEpoch;
                var job = s_primaryJob;
                int helperCount = Math.Min(concurrency - 1, s_maxWorkers);
                bool usePhysicalFirst = profile == VoxelWorkProfile.ComputeHeavy &&
                                        VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Adaptive &&
                                        helperCount > s_lastL3Physical;
                int workerStart = ResolveCallerL3WorkerStart(helperCount, usePhysicalFirst);
                bool trackWakeStats = VoxelParallelOptions.DynamicLoadAdaptation &&
                                      VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Adaptive &&
                                      helperCount > 0;

                job.Reset(epoch, itemCount, helperCount, trackWakeStats, body, fnPtr, managedState, state);
                try
                {
                    PublishToWorkers(workerStart, helperCount, epoch, usePhysicalFirst);

                    // Caller participates directly on the padded lock-free work-stealing counter.
                    ExecuteWorkerStealLoop(job);
                }
                finally
                {
                    DrainWorkers(job, workerStart, helperCount, epoch, usePhysicalFirst, trackWakeStats,
                        out long maxJoinDelay, out int helpersJoined);

                    long elapsedTicks = trackWakeStats ? Stopwatch.GetTimestamp() - job.DispatchTimestamp : 0;
                    var ex = job.Exception;
                    job.ClearReferences();
                    // All helpers are provably in Done or Cancelled state for this epoch; safe to release primary slot.
                    Volatile.Write(ref s_primaryBusy, 0);

                    if (trackWakeStats)
                        UpdateLoadAdaptation(maxJoinDelay, elapsedTicks, helpersJoined, helperCount);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunInline(int itemCount, Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        Action<object?, nint, int>? fnPtr,
#endif
        object? managedState,
        IntPtr state)
    {
        if (fnPtr != null)
        {
            for (int i = 0; i < itemCount; i++) fnPtr(managedState, state, i);
            return;
        }
        for (int i = 0; i < itemCount; i++) body!(i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveCallerL3WorkerStart(int helperCount, bool usePhysicalFirst)
    {
#if NET10_0_OR_GREATER
        if (!usePhysicalFirst &&
            s_hasMultiDomainBanks &&
            s_widenedForLoad == 0 &&
            VoxelParallelOptions.PlacementMode == VoxelThreadPlacementMode.Adaptive)
        {
            int cpu = Thread.GetCurrentProcessorId();
            var cpuMap = s_cpuToDomain;
            if ((uint)cpu < (uint)cpuMap.Length)
            {
                int dom = cpuMap[cpu];
                if ((uint)dom < (uint)s_domainWorkerCount.Length && s_domainWorkerCount[dom] >= helperCount)
                    return s_domainWorkerStart[dom];
            }
        }
#endif
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PublishToWorkers(int workerStart, int helperCount, long epoch, bool usePhysicalFirst)
    {
        var workers = s_workers!;
        var gates = s_workerGates!;
        if (!usePhysicalFirst)
        {
            // Confined linear order (workerStart .. workerStart + helperCount - 1):
            // stays strictly inside the caller's L3 domain (Adaptive) or last L3 domain (LastL3Confined).
            int end = workerStart + helperCount;
            for (int wid = workerStart; wid < end; wid++)
                Volatile.Write(ref workers[wid].TargetEpoch, epoch);

            // Dekker StoreLoad barrier paired with worker's IsParked=1 -> MemoryBarrier -> Read(TargetEpoch).
            Interlocked.MemoryBarrier();

            for (int wid = workerStart; wid < end; wid++)
            {
                if (Volatile.Read(ref workers[wid].IsParked) != 0)
                {
                    var gate = gates[wid];
                    lock (gate) Monitor.Pulse(gate);
                }
            }
            return;
        }

        // Physical-cores-first dual-CCD order for Adaptive ComputeHeavy > lastL3Physical.
        var order = s_physicalFirstOrder;
        for (int i = 0; i < helperCount; i++)
            Volatile.Write(ref workers[order[i]].TargetEpoch, epoch);

        Interlocked.MemoryBarrier();

        for (int i = 0; i < helperCount; i++)
        {
            int wid = order[i];
            if (Volatile.Read(ref workers[wid].IsParked) != 0)
            {
                var gate = gates[wid];
                lock (gate) Monitor.Pulse(gate);
            }
        }
    }

    private static void DrainWorkers(JobState job, int workerStart, int helperCount, long epoch,
        bool usePhysicalFirst, bool trackWakeStats, out long maxJoinDelay, out int helpersJoined)
    {
        var workers = s_workers!;
        var order = s_physicalFirstOrder;
        long baseThreshold = epoch << 3;
        long activeState = baseThreshold | StateActive;
        long doneState = baseThreshold | StateDone;
        long cancelledState = baseThreshold | StateCancelled;

        maxJoinDelay = 0;
        helpersJoined = 0;
        bool anyActive = false;

        // Pass 1: All work items are already claimed (NextIndex >= ItemCount or Aborted).
        // Harvest already-done helpers (0 atomics!) and CAS-cancel any unstarted/preempted helpers
        // so the caller never waits for parked or OS-preempted threads.
        for (int k = 0; k < helperCount; k++)
        {
            int wid = usePhysicalFirst ? order[k] : (workerStart + k);
            long s = Volatile.Read(ref workers[wid].SlotState);
            if (s == doneState)
            {
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
                continue;
            }
            if (s < baseThreshold)
            {
                long prev = Interlocked.CompareExchange(ref workers[wid].SlotState, cancelledState, s);
                if (prev == s)
                    continue; // Locked out of this epoch cleanly; all items already completed in parallel.
                s = prev;
            }
            if (s == doneState)
            {
                helpersJoined++;
                if (trackWakeStats)
                {
                    long d = workers[wid].LastWakeDelayTicks;
                    if (d > maxJoinDelay) maxJoinDelay = d;
                }
            }
            else
            {
                anyActive = true;
            }
        }

        // Pass 2: Wait for every active helper to write StateDone (strictly guarantees fixed-span validity).
        if (anyActive)
        {
            for (int k = 0; k < helperCount; k++)
            {
                int wid = usePhysicalFirst ? order[k] : (workerStart + k);
                long s = Volatile.Read(ref workers[wid].SlotState);
                if (s == activeState)
                {
                    int spins = 0;
                    do
                    {
                        if (spins < 64) { Thread.SpinWait(8); spins++; }
                        else Thread.Yield();
                        s = Volatile.Read(ref workers[wid].SlotState);
                    } while (s == activeState);

                    helpersJoined++;
                    if (trackWakeStats)
                    {
                        long d = workers[wid].LastWakeDelayTicks;
                        if (d > maxJoinDelay) maxJoinDelay = d;
                    }
                }
            }
        }
    }

    private static void UpdateLoadAdaptation(long maxJoinDelayTicks, long jobElapsedTicks,
        int helpersJoined, int helperCount)
    {
        if (VoxelParallelOptions.PlacementMode != VoxelThreadPlacementMode.Adaptive)
            return;

        // Detect external contention on the confined L3 domain via slow helper wakeups
        // or helper starvation during a non-trivial dispatch.
        bool stalled = maxJoinDelayTicks > s_highWakeThresholdTicks ||
                       (helpersJoined == 0 && jobElapsedTicks > s_highWakeThresholdTicks) ||
                       (helperCount >= 4 && helpersJoined * 2 < helperCount && jobElapsedTicks > s_highWakeThresholdTicks);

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

    private static void ExecuteWorkerStealLoop(JobState job)
    {
        int count = job.ItemCount;
        var body = job.Body;
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr = job.FnPtr;
#else
        Action<object?, nint, int>? fnPtr = job.FnPtr;
#endif
        object? managedState = job.ManagedState;
        nint state = job.State;
        try
        {
            while (Volatile.Read(ref job.Aborted.Value) == 0)
            {
                int index = Interlocked.Increment(ref job.NextIndex.Value) - 1;
                if (index >= count)
                    return;
                if (fnPtr != null) fnPtr(managedState, state, index);
                else body!(index);
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref job.Exception, ex, null);
            Volatile.Write(ref job.Aborted.Value, 1);
        }
    }

    private static void ExecuteConcurrentFallback(int itemCount, int concurrency, Action<int>? body,
#if NET10_0_OR_GREATER
        delegate*<object?, nint, int, void> fnPtr,
#else
        Action<object?, nint, int>? fnPtr,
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
#else
        private readonly Action<object?, nint, int>? _fnPtr;
#endif
        private readonly object? _managedState;
        private readonly nint _state;
        public readonly CountdownEvent Done;
        public int Next;
        public Exception? Error;

        public FallbackState(int count, Action<int>? body,
#if NET10_0_OR_GREATER
            delegate*<object?, nint, int, void> fnPtr,
#else
            Action<object?, nint, int>? fnPtr,
#endif
            object? managedState,
            IntPtr state, CountdownEvent done)
        {
            Count = count;
            _body = body;
            _fnPtr = fnPtr;
            _managedState = managedState;
            _state = state;
            Done = done;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(int index)
        {
            if (_fnPtr != null) _fnPtr(_managedState, _state, index);
            else _body!(index);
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
        long lastHandledEpoch = 0;

        while (true)
        {
            int gen = Volatile.Read(ref s_affinityGeneration);
            if (gen != appliedGen)
            {
                ApplyWorkerAffinity(workerId);
                appliedGen = gen;
            }

            long targetEpoch = Volatile.Read(ref workers[workerId].TargetEpoch);
            if (targetEpoch != lastHandledEpoch)
            {
                lastHandledEpoch = targetEpoch;
                long baseThreshold = targetEpoch << 3;
                long activeState = baseThreshold | StateActive;
                long cur = Volatile.Read(ref workers[workerId].SlotState);
                bool claimed = false;
                while (cur < baseThreshold)
                {
                    long prev = Interlocked.CompareExchange(ref workers[workerId].SlotState, activeState, cur);
                    if (prev == cur)
                    {
                        claimed = true;
                        break;
                    }
                    cur = prev;
                }

                if (claimed)
                {
                    var job = s_primaryJob;
                    try
                    {
                        if (job.Epoch == targetEpoch)
                        {
                            if (job.TrackWakeStats)
                                workers[workerId].LastWakeDelayTicks = Stopwatch.GetTimestamp() - job.DispatchTimestamp;
                            if (Volatile.Read(ref job.NextIndex.Value) < job.ItemCount)
                            {
                                if (job.IsTwoPhase)
                                {
                                    int lane = workers[workerId].AssignedLane;
                                    if (ExecuteTwoPhaseStealLoop(job, lane) && Volatile.Read(ref job.Aborted.Value) == 0)
                                    {
                                        Volatile.Write(ref workers[workerId].SlotState, baseThreshold | StatePhase1Done);
                                        int gateVal;
                                        int gateSpins = 0;
                                        while ((gateVal = Volatile.Read(ref job.Phase2Gate.Value)) == 0)
                                        {
                                            if (gateSpins < 2048) { Thread.SpinWait(8); gateSpins++; }
                                            else { Thread.SpinWait(32); YieldThread(); }
                                        }
                                        if (gateVal == Phase2Go)
                                        {
                                            try { job.InvokePhase2(lane); }
                                            catch (Exception ex) { Interlocked.CompareExchange(ref job.Exception, ex, null); }
                                        }
                                    }
                                }
                                else
                                {
                                    ExecuteWorkerStealLoop(job);
                                }
                            }
                        }
                    }
                    finally
                    {
                        // Plain release store (no LOCK prefix!): informs caller worker has exited cleanly.
                        Volatile.Write(ref workers[workerId].SlotState, baseThreshold | StateDone);
                    }
                }
                continue;
            }

            // Pure PAUSE spin (~80-120 us) with ZERO Thread.Sleep(1), then park cleanly at 0% idle CPU.
            bool woke = false;
            for (int s = 0; s < 1024; s++)
            {
                Thread.SpinWait(16);
                if (Volatile.Read(ref workers[workerId].TargetEpoch) != lastHandledEpoch)
                {
                    woke = true;
                    break;
                }
            }
            if (woke) continue;

            // Per-worker private gate: ZERO wake convoy across workers and ZERO missed wakeups.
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

    // 128-byte cache-line-padded per-worker slot:
    //   Line 0 (0..63): caller-written dispatch fields (read-only by worker).
    //   Line 1 (64..127): worker-written completion/telemetry/parked state (zero write-write false sharing!).
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct WorkerSlot
    {
        [FieldOffset(0)] public long TargetEpoch;
        [FieldOffset(8)] public int AssignedLane;
        [FieldOffset(64)] public long SlotState;
        [FieldOffset(72)] public long LastWakeDelayTicks;
        [FieldOffset(80)] public int IsParked;
    }

    // Dedicated 128-byte padded atomic counter prevents false sharing between hot JobState counters (PAR-01).
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedInt
    {
        [FieldOffset(64)] public int Value;
    }

    private sealed class JobState
    {
        public long Epoch;
        public int ItemCount;
        public int HelperCount;
        public bool TrackWakeStats;
        public bool IsTwoPhase;
        public Action<int>? Body;
#if NET10_0_OR_GREATER
        public delegate*<object?, nint, int, void> FnPtr;
        public delegate*<object?, nint, int, int, void> Phase1Fn;
        public delegate*<object?, nint, int, void> Phase2Fn;
#else
        public Action<object?, nint, int>? FnPtr;
        public Action<object?, nint, int, int>? Phase1Fn;
        public Action<object?, nint, int>? Phase2Fn;
#endif
        public object? ManagedState;
        public nint State;
        public long DispatchTimestamp;
        public Exception? Exception;
        public PaddedInt NextIndex;
        public PaddedInt Aborted;
        public PaddedInt Phase2Gate;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void InvokePhase2(int lane)
        {
#if NET10_0_OR_GREATER
            Phase2Fn(ManagedState, State, lane);
#else
            Phase2Fn!(ManagedState, State, lane);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset(long epoch, int itemCount, int helperCount, bool trackWakeStats, Action<int>? body,
#if NET10_0_OR_GREATER
            delegate*<object?, nint, int, void> fnPtr,
#else
            Action<object?, nint, int>? fnPtr,
#endif
            object? managedState,
            IntPtr state)
        {
            Epoch = epoch;
            ItemCount = itemCount;
            HelperCount = helperCount;
            TrackWakeStats = trackWakeStats;
            IsTwoPhase = false;
            Body = body;
            FnPtr = fnPtr;
            Phase1Fn = null;
            Phase2Fn = null;
            ManagedState = managedState;
            State = state;
            DispatchTimestamp = trackWakeStats ? Stopwatch.GetTimestamp() : 0;
            NextIndex.Value = 0;
            Aborted.Value = 0;
            Phase2Gate.Value = 0;
            Exception = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ResetTwoPhase(long epoch, int itemCount, int helperCount, bool trackWakeStats,
#if NET10_0_OR_GREATER
            delegate*<object?, nint, int, int, void> phase1Fn,
            delegate*<object?, nint, int, void> phase2Fn,
#else
            Action<object?, nint, int, int> phase1Fn,
            Action<object?, nint, int> phase2Fn,
#endif
            object? managedState,
            IntPtr state)
        {
            Epoch = epoch;
            ItemCount = itemCount;
            HelperCount = helperCount;
            TrackWakeStats = trackWakeStats;
            IsTwoPhase = true;
            Body = null;
            FnPtr = null;
            Phase1Fn = phase1Fn;
            Phase2Fn = phase2Fn;
            ManagedState = managedState;
            State = state;
            DispatchTimestamp = trackWakeStats ? Stopwatch.GetTimestamp() : 0;
            NextIndex.Value = 0;
            Aborted.Value = 0;
            Phase2Gate.Value = 0;
            Exception = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearReferences()
        {
            Body = null;
            Exception = null;
            FnPtr = null;
            Phase1Fn = null;
            Phase2Fn = null;
            ManagedState = null;
            State = 0;
            IsTwoPhase = false;
        }
    }
}
