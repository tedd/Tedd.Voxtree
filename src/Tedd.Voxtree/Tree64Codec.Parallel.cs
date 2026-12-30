using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

// Non-generic 128-byte cache-line-padded per-task metadata for zero false sharing (PAR-01).
// Each task holds 2 Z-subtrees (even levels >= 6: 32 tasks x 2 = 64 root slots -> saturates all 16 physical cores on terrain!)
// or 1 octant subtree (odd levels >= 7: 8 tasks x 1 = 8 odd-root slots -> doubles 128^3 concurrency from 4 to 8 cores!).
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64ParallelTaskMeta
{
    [FieldOffset(0)] public Tree64Node Child0;
    [FieldOffset(24)] public Tree64Node Child1;
    [FieldOffset(48)] public int NodeCount;
    [FieldOffset(52)] public int ValueCount;
    [FieldOffset(56)] public byte Kind0;
    [FieldOffset(57)] public byte Kind1;
    [FieldOffset(58)] public byte HasOverflowNodes;
    [FieldOffset(59)] public byte HasOverflowValues;
    [FieldOffset(60)] public byte Lane;
    [FieldOffset(61)] public byte LaneTaskIdx;
}

// Non-generic 128-byte cache-line-pair-padded result for odd-depth (levels >= 7) depth-2 (cx, cy) column tasks (PAR-01).
// Each column task builds up to 4 Z-adjacent 16^3 (or grandSide^3) depth-2 slots of one depth-1 octant,
// unlocking up to 64 active tasks on terrain (128 max across all 8 octants) across all 16 physical cores.
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64OddColResult
{
    [FieldOffset(0)] public Tree64Node Child0;
    [FieldOffset(24)] public Tree64Node Child1;
    [FieldOffset(48)] public Tree64Node Child2;
    [FieldOffset(72)] public Tree64Node Child3;
    [FieldOffset(96)] public byte Kind0;
    [FieldOffset(97)] public byte Kind1;
    [FieldOffset(98)] public byte Kind2;
    [FieldOffset(99)] public byte Kind3;
    [FieldOffset(100)] public byte Octant;
    [FieldOffset(101)] public byte Col;
}

// Non-generic ThreadStatic L3-hot occupancy/shell bitmap cache (shared across all T; capped at 256 KiB each = covers 64^3 and 128^3).
internal static class Tree64ParallelOccCache
{
    private const int MaxCachedWords = 32768; // 256 KiB per buffer (128^3 = 32,768 ulongs)

    private sealed class Holder
    {
        public bool InUse;
        public ulong[]? Occ;
        public ulong[]? Shell;
    }

    [ThreadStatic]
    private static Holder? t_holder;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Acquire(int totalWords, out ulong[] occ, out ulong[] shell, out bool rented, out bool ownsHolder)
    {
        if (totalWords <= MaxCachedWords)
        {
            var h = t_holder ??= new Holder();
            if (!h.InUse)
            {
                h.InUse = true;
                ownsHolder = true;
                rented = false;
                if (h.Occ is null || h.Occ.Length < totalWords)
                {
                    int cap = totalWords <= 4096 ? 4096 : MaxCachedWords;
#if NET10_0_OR_GREATER
                    h.Occ = GC.AllocateUninitializedArray<ulong>(cap);
                    h.Shell = GC.AllocateUninitializedArray<ulong>(cap);
#else
                    h.Occ = new ulong[cap];
                    h.Shell = new ulong[cap];
#endif
                }
                occ = h.Occ;
                shell = h.Shell!;
                return;
            }
        }
        ownsHolder = false;
        rented = true;
        occ = ArrayPool<ulong>.Shared.Rent(totalWords);
        shell = ArrayPool<ulong>.Shared.Rent(totalWords);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Release(ulong[] occ, ulong[] shell, bool rented, bool ownsHolder)
    {
        if (ownsHolder)
        {
            t_holder!.InUse = false;
        }
        else if (rented)
        {
            ArrayPool<ulong>.Shared.Return(occ);
            ArrayPool<ulong>.Shared.Return(shell);
        }
    }
}

// 128-byte padded per-slab boolean/flag for parallel Stage 1 occupancy packing (PAR-01).
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64ParallelFlag
{
    [FieldOffset(64)] public int AnySolid;
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    private const int UniformTaskStrideBytes = 64; // 2 x 32-byte slots per task (1 cache line, fits up to 16B T).
    private const int UniformSlotStrideBytes = 32;
    private const int OddColUniformStrideBytes = 128; // 4 x 32-byte slots per odd column task (2 cache lines = 0 false sharing).

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetParallelTaskCount(int levels) => (levels & 1) == 0 ? 32 : 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VoxelWorkProfile GetParallelProfile(int levels) =>
        levels == 6 ? VoxelWorkProfile.LastL3 : VoxelWorkProfile.ComputeHeavy;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldUseParallel(int levels) =>
        levels >= 6 &&
        VoxelWorkScheduler.ComputeTargetConcurrency(GetParallelTaskCount(levels), GetParallelProfile(levels)) > 1;

    private const int MaxCachedNodes = 8192; // ~192 KiB (covers levels 6, 7, and 8)
    private static readonly int MaxCachedValues = Math.Max(65536, (1024 * 1024) / ValueSize); // <= 1 MiB per thread

    // Per-worker L2-private packed slab (MEM-11/MEM-15/PAR-01):
    // Each worker packs all tasks it claims contiguously from offset 0 inside its own core-local L2 cache (~12-64 KiB active),
    // eliminating 1 MiB 32 KiB 4K-aliased shared slabs, shell ArrayPool overflow storms, and cross-core L2->L2 Phase 2 snoops!
    private sealed class Tree64WorkerSlab
    {
        public const int InitialNodeCap = 2048; // 48 KiB
        public static readonly int InitialValCap =
            ValueSize <= 4 ? 65536 : (ValueSize == 8 ? 32768 : 16384); // <= 256 KiB (fits inside 512 KiB L2)

        public Tree64Node[] Nodes;
        public T[] Values;
        public int NodeCount;
        public int ValueCount;
        public int TaskCount;
        public readonly byte[] TaskIds = new byte[128];
        public readonly int[] TaskNodeOffs = new int[128];
        public readonly int[] TaskValOffs = new int[128];
        public readonly Tree64Node[]?[] OverflowNodes = new Tree64Node[]?[128];
        public readonly T[]?[] OverflowValues = new T[]?[128];
        public bool HasAnyOverflow;
        public bool InUse;

        public Tree64WorkerSlab()
        {
#if NET10_0_OR_GREATER
            Nodes = GC.AllocateUninitializedArray<Tree64Node>(InitialNodeCap);
            Values = GC.AllocateUninitializedArray<T>(InitialValCap);
#else
            Nodes = new Tree64Node[InitialNodeCap];
            Values = new T[InitialValCap];
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void EnsureForLevels(int levels)
        {
            if (levels < 7) return;
            if (Nodes.Length < MaxCachedNodes)
            {
#if NET10_0_OR_GREATER
                Nodes = GC.AllocateUninitializedArray<Tree64Node>(MaxCachedNodes);
#else
                Nodes = new Tree64Node[MaxCachedNodes];
#endif
            }
            int targetVals = Math.Min(MaxCachedValues, 262144);
            if (Values.Length < targetVals)
            {
#if NET10_0_OR_GREATER
                Values = GC.AllocateUninitializedArray<T>(targetVals);
#else
                Values = new T[targetVals];
#endif
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ReturnOverflows()
        {
            int n = TaskCount;
            for (int i = 0; i < n; i++)
            {
                if (OverflowNodes[i] is { } on) { ArrayPool<Tree64Node>.Shared.Return(on); OverflowNodes[i] = null; }
                if (OverflowValues[i] is { } ov) { ArrayPool<T>.Shared.Return(ov); OverflowValues[i] = null; }
            }
            HasAnyOverflow = false;
        }
    }

    private sealed class ParallelTwoPhaseContext
    {
        public bool InUse;
        public int MaxLanes;
        public int Levels;
        public byte[]? OwnedResult;
        public readonly Tree64WorkerSlab?[] Lanes = new Tree64WorkerSlab?[64];

        // Lazily allocated reusable odd-depth (levels >= 7) depth-2 column-task buffers (0 allocs per call).
        public Tree64ParallelTaskMeta[]? OddMeta;
        public Tree64OddColResult[]? OddColResults;
        public byte[]? OddUniformBuf;
        public uint[]? OddTaskNodeBase;
        public uint[]? OddTaskValBase;
        public byte[]? OddGrandKind;
        public int[]? OddGrandOffset;
        public T[]? OddGrandUniform;
        public Tree64Node[]? OddL2Nodes;
        public byte[]? OddL2NodeTask;
        public T[]? OddL2LeafValues;
        public T[]? OddPrefixLeafValues;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void EnsureOddDepth2Buffers()
        {
            if (OddMeta is not null) return;
#if NET10_0_OR_GREATER
            OddMeta = GC.AllocateUninitializedArray<Tree64ParallelTaskMeta>(128);
            OddColResults = GC.AllocateUninitializedArray<Tree64OddColResult>(128);
            OddUniformBuf = GC.AllocateUninitializedArray<byte>(128 * OddColUniformStrideBytes);
            OddTaskNodeBase = GC.AllocateUninitializedArray<uint>(128);
            OddTaskValBase = GC.AllocateUninitializedArray<uint>(128);
            OddGrandKind = GC.AllocateUninitializedArray<byte>(512);
            OddGrandOffset = GC.AllocateUninitializedArray<int>(512);
            OddGrandUniform = GC.AllocateUninitializedArray<T>(512);
            OddL2Nodes = GC.AllocateUninitializedArray<Tree64Node>(512);
            OddL2NodeTask = GC.AllocateUninitializedArray<byte>(512);
            OddL2LeafValues = GC.AllocateUninitializedArray<T>(512);
            OddPrefixLeafValues = GC.AllocateUninitializedArray<T>(520);
#else
            OddMeta = new Tree64ParallelTaskMeta[128];
            OddColResults = new Tree64OddColResult[128];
            OddUniformBuf = new byte[128 * OddColUniformStrideBytes];
            OddTaskNodeBase = new uint[128];
            OddTaskValBase = new uint[128];
            OddGrandKind = new byte[512];
            OddGrandOffset = new int[512];
            OddGrandUniform = new T[512];
            OddL2Nodes = new Tree64Node[512];
            OddL2NodeTask = new byte[512];
            OddL2LeafValues = new T[512];
            OddPrefixLeafValues = new T[520];
#endif
        }
    }

    [ThreadStatic]
    private static Tree64WorkerSlab? t_workerSlab;

    [ThreadStatic]
    private static ParallelTwoPhaseContext? t_twoPhaseCtx;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ParallelTwoPhaseContext AcquireTwoPhaseContext(int levels, out bool ownsCtx)
    {
        var ctx = t_twoPhaseCtx ??= new ParallelTwoPhaseContext();
        if (!ctx.InUse)
        {
            ctx.InUse = true;
            ctx.MaxLanes = 64;
            ctx.Levels = levels;
            ctx.OwnedResult = null;
            ownsCtx = true;
            return ctx;
        }
        ownsCtx = false;
        return new ParallelTwoPhaseContext { InUse = true, MaxLanes = 64, Levels = levels };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReleaseTwoPhaseContext(ParallelTwoPhaseContext ctx, bool ownsCtx)
    {
        int n = ctx.MaxLanes;
        var lanes = ctx.Lanes;
        for (int l = 0; l < n; l++)
        {
            if (lanes[l] is { } slab)
            {
                if (slab.HasAnyOverflow)
                    slab.ReturnOverflows();
                slab.InUse = false;
                lanes[l] = null;
            }
        }
        ctx.OwnedResult = null;
        if (ownsCtx)
            ctx.InUse = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Tree64WorkerSlab AcquireLaneSlab(ParallelTwoPhaseContext ctx, int lane)
    {
        var slab = ctx.Lanes[lane];
        return slab is not null ? slab : AcquireLaneSlabSlow(ctx, lane);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Tree64WorkerSlab AcquireLaneSlabSlow(ParallelTwoPhaseContext ctx, int lane)
    {
        var slab = t_workerSlab;
        if (slab is not null && !slab.InUse)
        {
            slab.InUse = true;
            slab.NodeCount = 0;
            slab.ValueCount = 0;
            slab.TaskCount = 0;
            slab.HasAnyOverflow = false;
        }
        else if (slab is null)
        {
            slab = new Tree64WorkerSlab { InUse = true };
            t_workerSlab = slab;
        }
        else
        {
            slab = new Tree64WorkerSlab { InUse = true };
        }
        if (ctx.Levels >= 7)
            slab.EnsureForLevels(ctx.Levels);
        ctx.Lanes[lane] = slab;
        return slab;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CommitLaneTask(
        Tree64WorkerSlab slab,
        ref Tree64ParallelTaskMeta tm,
        int task,
        int lane,
        int nodeOff,
        int valOff,
        ref TopDownScratch scratch)
    {
        int nc = scratch.NodeCount;
        int vc = scratch.ValueCount;
        tm.NodeCount = nc;
        tm.ValueCount = vc;
        tm.Lane = (byte)lane;
        if ((nc | vc) != 0)
        {
            int ti = slab.TaskCount++;
            slab.TaskIds[ti] = (byte)task;
            tm.LaneTaskIdx = (byte)ti;
            if (scratch.OwnsNodes)
            {
                slab.OverflowNodes[ti] = scratch.Nodes;
                slab.TaskNodeOffs[ti] = -1;
                slab.HasAnyOverflow = true;
                tm.HasOverflowNodes = 1;
            }
            else
            {
                slab.TaskNodeOffs[ti] = nodeOff;
                slab.NodeCount = nodeOff + nc;
                tm.HasOverflowNodes = 0;
            }

            if (scratch.OwnsValues)
            {
                slab.OverflowValues[ti] = scratch.Values;
                slab.TaskValOffs[ti] = -1;
                slab.HasAnyOverflow = true;
                tm.HasOverflowValues = 1;
            }
            else
            {
                slab.TaskValOffs[ti] = valOff;
                slab.ValueCount = valOff + vc;
                tm.HasOverflowValues = 0;
            }
        }
        else
        {
            tm.LaneTaskIdx = 0;
            tm.HasOverflowNodes = 0;
            tm.HasOverflowValues = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreTaskChild(
        ref Tree64ParallelTaskMeta meta,
        byte* uniformTaskPtr,
        int sub,
        in SubtreeOutcome outcome)
    {
        byte k = (byte)outcome.Kind;
        if (sub == 0) { meta.Kind0 = k; meta.Child0 = outcome.Node; }
        else { meta.Kind1 = k; meta.Child1 = outcome.Node; }
        if (outcome.Kind == SubtreeKind.Uniform)
            Unsafe.WriteUnaligned(uniformTaskPtr + sub * UniformSlotStrideBytes, outcome.UniformValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetTaskChildKind(in Tree64ParallelTaskMeta meta, int sub) =>
        sub == 0 ? meta.Kind0 : meta.Kind1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Tree64Node GetTaskChildNode(in Tree64ParallelTaskMeta meta, int sub) =>
        sub == 0 ? meta.Child0 : meta.Child1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreOddColChild(
        ref Tree64OddColResult colRes,
        byte* uniformTaskPtr,
        int sub,
        in SubtreeOutcome outcome)
    {
        byte k = (byte)outcome.Kind;
        switch (sub)
        {
            case 0: colRes.Kind0 = k; colRes.Child0 = outcome.Node; break;
            case 1: colRes.Kind1 = k; colRes.Child1 = outcome.Node; break;
            case 2: colRes.Kind2 = k; colRes.Child2 = outcome.Node; break;
            default: colRes.Kind3 = k; colRes.Child3 = outcome.Node; break;
        }
        if (outcome.Kind == SubtreeKind.Uniform)
            Unsafe.WriteUnaligned(uniformTaskPtr + sub * UniformSlotStrideBytes, outcome.UniformValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetOddColKind(in Tree64OddColResult colRes, int sub) => sub switch
    {
        0 => colRes.Kind0,
        1 => colRes.Kind1,
        2 => colRes.Kind2,
        _ => colRes.Kind3
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Tree64Node GetOddColNode(in Tree64OddColResult colRes, int sub) => sub switch
    {
        0 => colRes.Child0,
        1 => colRes.Child1,
        2 => colRes.Child2,
        _ => colRes.Child3
    };

    // -------------------------------------------------------------------------
    // Shared 2-Phase Finalization: Prefix-Sum Mid-Barrier + Core-Local L2 Streaming
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ParallelFinalizeState
    {
        public Tree64ParallelTaskMeta* Meta;
        public byte* UniformBuf;
        public uint* TaskNodeBase;
        public uint* TaskValBase;
        public byte* DstPtr;
        public int DstLength;
        public int TaskCount;
        public int Levels;
        public int LeafOffset;
        public int ValuesOffset;
        public int BytesWritten;
        public byte AllocateOwned;
        public byte ResultOk;
        public byte IsV2;
    }

#if !NET10_0_OR_GREATER
    private static readonly Func<object?, nint, int, bool> s_prepareFinalizeTwoPhase = PrepareFinalizeTwoPhase;
    private static readonly Func<object?, nint, int, bool> s_prepareFinalizeOddDepth2TwoPhase = PrepareFinalizeOddDepth2TwoPhase;
    private static readonly Action<object?, nint, int> s_finalizeTwoPhaseLane = FinalizeTwoPhaseLaneWorker;
    private static readonly Action<object?, nint, int, int> s_denseFullPhase1 = DenseFullTaskWorker;
    private static readonly Action<object?, nint, int, int> s_denseShellPhase1 = DenseShellTaskWorker;
    private static readonly Action<object?, nint, int, int> s_octreeFullPhase1 = OctreeFullTaskWorker;
    private static readonly Action<object?, nint, int, int> s_octreeFullOddPhase1 = OctreeFullOddDepth2Worker;
    private static readonly Action<object?, nint, int, int> s_octreeShellPhase1 = OctreeShellTaskWorker;
    private static readonly Action<object?, nint, int, int> s_octreeShellOddPhase1 = OctreeShellOddDepth2Worker;
#endif

    private static unsafe void FinalizeTwoPhaseLaneWorker(object? ctxObj, nint stateAddr, int lane)
    {
        var ctx = (ParallelTwoPhaseContext)ctxObj!;
        var slab = ctx.Lanes[lane];
        if (slab is null) return;
        int tc = slab.TaskCount;
        if (tc == 0) return;

        ref readonly var fin = ref *(ParallelFinalizeState*)stateAddr;
#if NET10_0_OR_GREATER
        ref byte encRef = ref (fin.DstPtr != null
            ? ref Unsafe.AsRef<byte>(fin.DstPtr)
            : ref MemoryMarshal.GetArrayDataReference(ctx.OwnedResult!));
#else
        ref byte encRef = ref (fin.DstPtr != null
            ? ref Unsafe.AsRef<byte>(fin.DstPtr)
            : ref ctx.OwnedResult![0]);
#endif

        var meta = fin.Meta;
        var taskNodeBase = fin.TaskNodeBase;
        var taskValBase = fin.TaskValBase;
        var taskIds = slab.TaskIds;
        var taskNodeOffs = slab.TaskNodeOffs;
        var taskValOffs = slab.TaskValOffs;
        byte isV2 = fin.IsV2;
        int leafOffset = fin.LeafOffset;
        int valuesOffset = fin.ValuesOffset;

        for (int ti = 0; ti < tc; ti++)
        {
            int task = taskIds[ti];
            ref readonly var tm = ref meta[task];

            if (isV2 == 0)
            {
                int nc = tm.NodeCount;
                if (nc > 0)
                {
                    uint nb = taskNodeBase[task];
                    uint vb = taskValBase[task];
                    int nOff = taskNodeOffs[ti];
                    Tree64Node[] srcArr = nOff < 0 ? slab.OverflowNodes[ti]! : slab.Nodes;
                    int srcStart = nOff < 0 ? 0 : nOff;
#if NET10_0_OR_GREATER
                    ref Tree64Node sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(srcArr), (nuint)(uint)srcStart);
#else
                    ref Tree64Node sRef = ref srcArr[srcStart];
#endif
                    nuint dstByteOff = (nuint)Tree64Codec.HeaderSize + (nuint)nb * Tree64Node.ByteSize;
                    ref byte sByte = ref Unsafe.As<Tree64Node, byte>(ref sRef);
                    ref byte dByte = ref Unsafe.Add(ref encRef, dstByteOff);
                    nuint nodeBytes = (nuint)(uint)nc * Tree64Node.ByteSize;
                    for (nuint off = 0; off < nodeBytes; off += Tree64Node.ByteSize)
                    {
                        ulong cm = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sByte, off));
                        ulong lm = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sByte, off + 8));
                        uint fc = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sByte, off + 16));
                        uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sByte, off + 20));
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, off), cm);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, off + 8), lm);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, off + 16), cm != 0UL ? fc + nb : 0u);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, off + 20), lm != 0UL ? fv + vb : 0u);
                    }
                }
            }
            else if (isV2 == 2)
            {
                int nc = tm.NodeCount;
                if (nc > 0)
                {
                    uint lb = taskNodeBase[task];
                    uint vb = taskValBase[task];
                    int nOff = taskNodeOffs[ti];
                    Tree64Node[] srcArr = nOff < 0 ? slab.OverflowNodes[ti]! : slab.Nodes;
                    int srcStart = nOff < 0 ? 0 : nOff;
#if NET10_0_OR_GREATER
                    ref Tree64Node sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(srcArr), (nuint)(uint)srcStart);
#else
                    ref Tree64Node sRef = ref srcArr[srcStart];
#endif
                    ref byte sByte = ref Unsafe.As<Tree64Node, byte>(ref sRef);
                    ref byte dByte = ref Unsafe.Add(ref encRef, (nuint)(uint)leafOffset + ((nuint)lb << 4));
                    nuint nodeBytes = (nuint)(uint)nc * Tree64Node.ByteSize;
                    nuint dOff = 0;
                    for (nuint sOff = 0; sOff < nodeBytes; sOff += Tree64Node.ByteSize, dOff += Tree64LeafNodeV2.ByteSize)
                    {
                        ulong lm = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sByte, sOff + 8));
                        uint fv = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref sByte, sOff + 20));
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, dOff), lm);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, dOff + 8), lm != 0UL ? fv + vb : 0u);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dByte, dOff + 12), (uint)Tree64BitOps.PopCount(lm));
                    }
                }
            }

            int vc = tm.ValueCount;
            if (vc > 0)
            {
                int vOff = taskValOffs[ti];
                T[] srcArr = vOff < 0 ? slab.OverflowValues[ti]! : slab.Values;
                int srcStart = vOff < 0 ? 0 : vOff;
                nuint byteLen = (nuint)(uint)vc * (nuint)(uint)ValueSize;
                nuint dstByteOff = (nuint)(uint)valuesOffset + (nuint)taskValBase[task] * (nuint)(uint)ValueSize;
#if NET10_0_OR_GREATER
                ref byte srcByte = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(srcArr), (nuint)(uint)srcStart));
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref encRef, dstByteOff), ref srcByte, (uint)byteLen);
#else
                MemoryMarshal.AsBytes(srcArr.AsSpan(srcStart, vc))
                    .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref encRef, dstByteOff), (int)byteLen));
#endif
            }
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool PrepareFinalizeTwoPhase(object? ctxObj, nint stateAddr, int activeLanes)
    {
        var ctx = (ParallelTwoPhaseContext)ctxObj!;
        ctx.MaxLanes = activeLanes;
        ref var fin = ref *(ParallelFinalizeState*)stateAddr;

        var meta = fin.Meta;
        byte* uniformBuf = fin.UniformBuf;
        uint* taskNodeBase = fin.TaskNodeBase;
        uint* taskValBase = fin.TaskValBase;
        int taskCount = fin.TaskCount;
        int levels = fin.Levels;
        bool allocateOwned = fin.AllocateOwned != 0;

        bool isEven = (levels & 1) == 0;
        int zPerTask = isEven ? 2 : 1;
        ulong activeMask = isEven ? Tree64Codec.FullActiveMask : Tree64Codec.OddRootActiveMask;
        var oddSlots = Tree64LookupTables.OddRootSlots;

        Span<Tree64Node> rootChildren = stackalloc Tree64Node[64];
        Span<T> rootLeafValues = stackalloc T[64];
        byte* activeTasks = stackalloc byte[32];

        ulong rootSubMask = 0UL;
        ulong rootLeafMask = 0UL;
        int rootChildCount = 0;
        int rootLeafCount = 0;

        // Pass 1: Collect root masks, leaf values, and direct child count.
        for (int task = 0; task < taskCount; task++)
        {
            ref readonly var tm = ref meta[task];
            byte* uTask = uniformBuf + task * UniformTaskStrideBytes;
            for (int sub = 0; sub < zPerTask; sub++)
            {
                int slotIdx = task * zPerTask + sub;
                int b = isEven ? slotIdx : oddSlots[slotIdx];
                SubtreeKind kind = (SubtreeKind)GetTaskChildKind(in tm, sub);
                if (kind == SubtreeKind.Node)
                {
                    rootSubMask |= 1UL << b;
                    rootChildCount++;
                }
                else if (kind == SubtreeKind.Uniform)
                {
                    rootLeafMask |= 1UL << b;
                    rootLeafValues[rootLeafCount++] = Unsafe.ReadUnaligned<T>(uTask + sub * UniformSlotStrideBytes);
                }
            }
        }

        // Root collapse: Empty or Uniform!
        if (rootSubMask == 0UL)
        {
            if (rootLeafMask == 0UL)
            {
                if (allocateOwned)
                {
                    ctx.OwnedResult = BuildUniformOwned(default, levels);
                    fin.BytesWritten = ctx.OwnedResult.Length;
                    fin.ResultOk = 1;
                    return false;
                }
                var dstSpan = fin.DstPtr != null ? new Span<byte>(fin.DstPtr, fin.DstLength) : Span<byte>.Empty;
                fin.ResultOk = TryBuildUniform(default, levels, dstSpan, out int bw) ? (byte)1 : (byte)0;
                fin.BytesWritten = bw;
                return false;
            }
            if (rootLeafMask == activeMask)
            {
                T first = rootLeafValues[0];
                bool allSame = true;
                for (int i = 1; i < rootLeafCount; i++)
                {
                    if (!AreEqual(in rootLeafValues[i], in first)) { allSame = false; break; }
                }
                if (allSame)
                {
                    if (allocateOwned)
                    {
                        ctx.OwnedResult = BuildUniformOwned(first, levels);
                        fin.BytesWritten = ctx.OwnedResult.Length;
                        fin.ResultOk = 1;
                        return false;
                    }
                    var dstSpan = fin.DstPtr != null ? new Span<byte>(fin.DstPtr, fin.DstLength) : Span<byte>.Empty;
                    fin.ResultOk = TryBuildUniform(first, levels, dstSpan, out int bw) ? (byte)1 : (byte)0;
                    fin.BytesWritten = bw;
                    return false;
                }
            }
        }

        // Pass 2: Compute exact prefix sums, collect active tasks, and fix up root's direct child nodes.
        int runningNodes = 1 + rootChildCount;
        int runningValues = rootLeafCount;
        int rcCursor = 0;
        int activeCount = 0;
        for (int task = 0; task < taskCount; task++)
        {
            ref readonly var tm = ref meta[task];
            uint nb = (uint)runningNodes;
            uint vb = (uint)runningValues;
            taskNodeBase[task] = nb;
            taskValBase[task] = vb;

            for (int sub = 0; sub < zPerTask; sub++)
            {
                if ((SubtreeKind)GetTaskChildKind(in tm, sub) == SubtreeKind.Node)
                {
                    Tree64Node child = GetTaskChildNode(in tm, sub);
                    uint fc = child.ChildMask != 0UL ? child.FirstChildIndex + nb : 0u;
                    uint fv = child.LeafMask != 0UL ? child.FirstValueIndex + vb : 0u;
                    rootChildren[rcCursor++] = new Tree64Node(child.ChildMask, child.LeafMask, fc, fv);
                }
            }

            int nc = tm.NodeCount;
            int vc = tm.ValueCount;
            if ((nc | vc) != 0)
            {
                activeTasks[activeCount++] = (byte)task;
                runningNodes += nc;
                runningValues += vc;
            }
        }

        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
        {
            // Zero-BFS direct parallel Phase 2 Format v2 fast path for levels == 6 (ALG-07/MEM-03/PAR-05):
            // Root (1) + rootChildren (<=64) are ALL internal nodes; every worker slab node is a shift==0 leaf in exact BFS order!
            if (levels == 6 && BitConverter.IsLittleEndian)
            {
                int internalCount = 1 + rootChildCount;
                int leafCount = runningNodes - internalCount;
                int totalBytesV2 = ComputeTreeV2ByteLength(internalCount, leafCount, runningValues, out int leafOffsetV2, out int valuesOffsetV2);

                Span<byte> encV2;
                if (allocateOwned)
                {
                    ctx.OwnedResult = AllocatePacketBytes(totalBytesV2);
                    encV2 = ctx.OwnedResult;
                }
                else
                {
                    if (fin.DstLength < totalBytesV2)
                    {
                        fin.ResultOk = 0;
                        return false;
                    }
                    encV2 = new Span<byte>(fin.DstPtr, totalBytesV2);
                }

                Tree64Codec.WriteHeaderV2(encV2, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
                    (uint)internalCount, (uint)leafCount, (uint)leafOffsetV2, (uint)runningValues, (uint)valuesOffsetV2);

                ref byte intBase = ref Unsafe.Add(ref MemoryMarshal.GetReference(encV2), Tree64Codec.HeaderSizeV2);
                var rootIntV2 = new Tree64InternalNodeV2(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
                Unsafe.WriteUnaligned(ref intBase, rootIntV2);

                uint intCntU = (uint)internalCount;
                for (int i = 0; i < rootChildCount; i++)
                {
                    Tree64Node rc = rootChildren[i];
                    uint lFirst = rc.ChildMask != 0UL ? rc.FirstChildIndex - intCntU : 0u;
                    var intV2 = new Tree64InternalNodeV2(rc.ChildMask, rc.LeafMask, lFirst, rc.FirstValueIndex);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref intBase, (nuint)(uint)(i + 1) << 5), intV2);
                }

                for (int a = 0; a < activeCount; a++)
                    taskNodeBase[activeTasks[a]] -= intCntU;

                int rawLeafEndV2 = leafOffsetV2 + leafCount * Tree64LeafNodeV2.ByteSize;
                if (valuesOffsetV2 > rawLeafEndV2)
                    encV2.Slice(rawLeafEndV2, valuesOffsetV2 - rawLeafEndV2).Clear();

                if (rootLeafCount > 0)
                {
                    MemoryMarshal.AsBytes(rootLeafValues.Slice(0, rootLeafCount))
                        .CopyTo(encV2.Slice(valuesOffsetV2));
                }

                int rawValEndV2 = valuesOffsetV2 + runningValues * ValueSize;
                if (totalBytesV2 > rawValEndV2)
                    encV2.Slice(rawValEndV2, totalBytesV2 - rawValEndV2).Clear();

                fin.LeafOffset = leafOffsetV2;
                fin.ValuesOffset = valuesOffsetV2;
                fin.BytesWritten = totalBytesV2;
                fin.IsV2 = 2;
                fin.ResultOk = 1;
                return activeCount > 0;
            }

            Tree64Node[] stitched = ArrayPool<Tree64Node>.Shared.Rent(runningNodes);
            try
            {
                stitched[0] = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
                if (rootChildCount > 0)
                    rootChildren.Slice(0, rootChildCount).CopyTo(stitched.AsSpan(1, rootChildCount));

                var lanes = ctx.Lanes;
                for (int a = 0; a < activeCount; a++)
                {
                    int task = activeTasks[a];
                    ref readonly var tm = ref meta[task];
                    int nc = tm.NodeCount;
                    if (nc <= 0) continue;
                    uint nb = taskNodeBase[task];
                    uint vb = taskValBase[task];
                    var slab = lanes[tm.Lane]!;
                    int ti = tm.LaneTaskIdx;
                    int nOff = slab.TaskNodeOffs[ti];
                    ReadOnlySpan<Tree64Node> srcNodes = nOff < 0
                        ? slab.OverflowNodes[ti]!.AsSpan(0, nc)
                        : slab.Nodes.AsSpan(nOff, nc);
                    for (int i = 0; i < nc; i++)
                    {
                        Tree64Node n = srcNodes[i];
                        stitched[(int)nb + i] = new Tree64Node(
                            n.ChildMask, n.LeafMask,
                            n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u,
                            n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u);
                    }
                }

                bool ok = TryPrepareParallelV2TwoPhase(
                    stitched.AsSpan(0, runningNodes),
                    rootLeafValues.Slice(0, rootLeafCount), runningValues,
                    new ReadOnlySpan<byte>(activeTasks, activeCount), activeCount,
                    ctx, ref fin, out bool runV2Phase2);
                fin.ResultOk = ok ? (byte)1 : (byte)0;
                return ok && runV2Phase2;
            }
            finally
            {
                ArrayPool<Tree64Node>.Shared.Return(stitched);
            }
        }

        int totalBytes = ComputeTreeByteLength(runningNodes, runningValues, out int valuesOffset);
        Span<byte> encoded;
        if (allocateOwned)
        {
#if NET10_0_OR_GREATER
            ctx.OwnedResult = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            ctx.OwnedResult = new byte[totalBytes];
#endif
            encoded = ctx.OwnedResult;
        }
        else
        {
            if (fin.DstLength < totalBytes)
            {
                fin.ResultOk = 0;
                return false;
            }
            encoded = new Span<byte>(fin.DstPtr, totalBytes);
        }

        Tree64Codec.WriteHeader(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)runningNodes, (uint)runningValues, (uint)valuesOffset);

        var rootNode = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
        Tree64Codec.WriteNodeUnchecked(encoded, 0, in rootNode);

        fin.ValuesOffset = valuesOffset;
        fin.BytesWritten = totalBytes;
        fin.IsV2 = 0;
        fin.ResultOk = 1;

        if (BitConverter.IsLittleEndian)
        {
            if (rootChildCount > 0)
            {
                MemoryMarshal.AsBytes(rootChildren.Slice(0, rootChildCount))
                    .CopyTo(encoded.Slice(Tree64Codec.HeaderSize + Tree64Node.ByteSize));
            }

            int rawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
            if (valuesOffset > rawNodeEnd)
                encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

            if (rootLeafCount > 0)
            {
                MemoryMarshal.AsBytes(rootLeafValues.Slice(0, rootLeafCount))
                    .CopyTo(encoded.Slice(valuesOffset));
            }

            int valEnd = valuesOffset + runningValues * ValueSize;
            if (totalBytes > valEnd)
                encoded.Slice(valEnd, totalBytes - valEnd).Clear();

            return activeCount > 0;
        }

        // Big-endian sequential fallback inside mid-phase.
        var beLanes = ctx.Lanes;
        for (int i = 0; i < rootChildCount; i++)
            Tree64Codec.WriteNodeUnchecked(encoded, 1 + i, in rootChildren[i]);

        for (int a = 0; a < activeCount; a++)
        {
            int task = activeTasks[a];
            ref readonly var tm = ref meta[task];
            int nc = tm.NodeCount;
            if (nc == 0) continue;
            uint nb = taskNodeBase[task];
            uint vb = taskValBase[task];
            var slab = beLanes[tm.Lane]!;
            int ti = tm.LaneTaskIdx;
            int nOff = slab.TaskNodeOffs[ti];
            ReadOnlySpan<Tree64Node> srcNodes = nOff < 0
                ? slab.OverflowNodes[ti]!.AsSpan(0, nc)
                : slab.Nodes.AsSpan(nOff, nc);
            for (int i = 0; i < nc; i++)
            {
                Tree64Node n = srcNodes[i];
                uint fc = n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u;
                uint fv = n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u;
                var fixedNode = new Tree64Node(n.ChildMask, n.LeafMask, fc, fv);
                Tree64Codec.WriteNodeUnchecked(encoded, (int)nb + i, in fixedNode);
            }
        }

        int beRawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
        if (valuesOffset > beRawNodeEnd)
            encoded.Slice(beRawNodeEnd, valuesOffset - beRawNodeEnd).Clear();

        for (int i = 0; i < rootLeafCount; i++)
            WriteValueUnchecked(encoded, valuesOffset, i, rootLeafValues[i]);

        for (int a = 0; a < activeCount; a++)
        {
            int task = activeTasks[a];
            ref readonly var tm = ref meta[task];
            int vc = tm.ValueCount;
            if (vc == 0) continue;
            int vb = (int)taskValBase[task];
            var slab = beLanes[tm.Lane]!;
            int ti = tm.LaneTaskIdx;
            int vOff = slab.TaskValOffs[ti];
            ReadOnlySpan<T> srcVals = vOff < 0
                ? slab.OverflowValues[ti]!.AsSpan(0, vc)
                : slab.Values.AsSpan(vOff, vc);
            for (int i = 0; i < vc; i++)
                WriteValueUnchecked(encoded, valuesOffset, vb + i, srcVals[i]);
        }

        int beValEnd = valuesOffset + runningValues * ValueSize;
        if (totalBytes > beValEnd)
            encoded.Slice(beValEnd, totalBytes - beValEnd).Clear();
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OddDepth2FinalizeState
    {
        public ParallelFinalizeState Fin;
        public Tree64OddColResult* OddCols;
        public byte* RootKind;
        public T* RootUniform;
        public byte* OctExpanded;
        public byte* ColTaskIndex;
        public byte* GrandKind;
        public T* GrandUniform;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool PrepareFinalizeOddDepth2TwoPhase(object? ctxObj, nint stateAddr, int activeLanes)
    {
        var ctx = (ParallelTwoPhaseContext)ctxObj!;
        ctx.MaxLanes = activeLanes;
        ref var odd = ref *(OddDepth2FinalizeState*)stateAddr;
        ref var fin = ref odd.Fin;

        var meta = fin.Meta;
        byte* uniformBuf = fin.UniformBuf;
        uint* taskNodeBase = fin.TaskNodeBase;
        uint* taskValBase = fin.TaskValBase;
        int activeTaskCount = fin.TaskCount;
        int levels = fin.Levels;
        bool allocateOwned = fin.AllocateOwned != 0;

        var oddCols = odd.OddCols;
        byte* rootKind = odd.RootKind;
        T* rootUniform = odd.RootUniform;
        byte* octExpanded = odd.OctExpanded;
        byte* colTaskIndex = odd.ColTaskIndex;
        byte* grandKind = odd.GrandKind;
        T* grandUniform = odd.GrandUniform;
        var oddSlots = Tree64LookupTables.OddRootSlots;

        Tree64Node[] l2NodesArr = ctx.OddL2Nodes!;
        byte[] l2NodeTaskArr = ctx.OddL2NodeTask!;
        T[] l2LeafValsArr = ctx.OddL2LeafValues!;

        Span<Tree64Node> l1Nodes = stackalloc Tree64Node[8];
        Span<T> rootLeafValues = stackalloc T[8];
        ulong* octSubMasks = stackalloc ulong[8];
        ulong* octLeafMasks = stackalloc ulong[8];
        int* octL2NodeStart = stackalloc int[8];
        int* octL2LeafStart = stackalloc int[8];
        byte* nonEmptyTasks = stackalloc byte[128];

        ulong rootSubMask = 0UL;
        ulong rootLeafMask = 0UL;
        int rootChildCount = 0;
        int rootLeafCount = 0;
        int l2NodeTotal = 0;
        int l2LeafTotal = 0;

        // Pass 1: Stitch each depth-1 octant's 64 depth-2 slots in ascending order, handling Empty/Uniform collapse.
        for (int o = 0; o < 8; o++)
        {
            int rBit = oddSlots[o];
            if (octExpanded[o] == 0)
            {
                byte rk = rootKind[o];
                if (rk == 1)
                {
                    rootLeafMask |= 1UL << rBit;
                    rootLeafValues[rootLeafCount++] = rootUniform[o];
                }
                continue;
            }

            ulong oSubMask = 0UL;
            ulong oLeafMask = 0UL;
            int nodeStart = l2NodeTotal;
            int leafStart = l2LeafTotal;
            int oColBase = o << 4;
            int oSlotBase = o << 6;

            for (int col = 0; col < 16; col++)
            {
                byte ti = colTaskIndex[oColBase | col];
                int colSlotBase = col << 2;
                if (ti == 0xFF)
                {
                    for (int sub = 0; sub < 4; sub++)
                    {
                        int b = colSlotBase | sub;
                        if (grandKind[oSlotBase | b] == 1)
                        {
                            oLeafMask |= 1UL << b;
                            l2LeafValsArr[l2LeafTotal++] = grandUniform[oSlotBase | b];
                        }
                    }
                }
                else
                {
                    ref readonly var cr = ref oddCols[ti];
                    byte* uTask = uniformBuf + ti * OddColUniformStrideBytes;
                    for (int sub = 0; sub < 4; sub++)
                    {
                        int b = colSlotBase | sub;
                        SubtreeKind kind = (SubtreeKind)GetOddColKind(in cr, sub);
                        if (kind == SubtreeKind.Node)
                        {
                            oSubMask |= 1UL << b;
                            l2NodesArr[l2NodeTotal] = GetOddColNode(in cr, sub);
                            l2NodeTaskArr[l2NodeTotal] = ti;
                            l2NodeTotal++;
                        }
                        else if (kind == SubtreeKind.Uniform)
                        {
                            oLeafMask |= 1UL << b;
                            l2LeafValsArr[l2LeafTotal++] = Unsafe.ReadUnaligned<T>(uTask + sub * UniformSlotStrideBytes);
                        }
                    }
                }
            }

            if (oSubMask == 0UL)
            {
                if (oLeafMask == 0UL)
                    continue; // Octant collapsed to Empty!

                if (oLeafMask == Tree64Codec.FullActiveMask)
                {
                    T first = l2LeafValsArr[leafStart];
                    bool allSame = true;
                    for (int i = 1; i < 64; i++)
                    {
                        if (!AreEqual(in l2LeafValsArr[leafStart + i], in first)) { allSame = false; break; }
                    }
                    if (allSame)
                    {
                        l2LeafTotal = leafStart;
                        rootLeafMask |= 1UL << rBit;
                        rootLeafValues[rootLeafCount++] = first;
                        continue;
                    }
                }
            }

            rootSubMask |= 1UL << rBit;
            octSubMasks[rootChildCount] = oSubMask;
            octLeafMasks[rootChildCount] = oLeafMask;
            octL2NodeStart[rootChildCount] = nodeStart;
            octL2LeafStart[rootChildCount] = leafStart;
            rootChildCount++;
        }

        // Root collapse check: Empty or Uniform!
        if (rootSubMask == 0UL)
        {
            if (rootLeafMask == 0UL)
            {
                if (allocateOwned)
                {
                    ctx.OwnedResult = BuildUniformOwned(default, levels);
                    fin.BytesWritten = ctx.OwnedResult.Length;
                    fin.ResultOk = 1;
                    return false;
                }
                var dstSpan = fin.DstPtr != null ? new Span<byte>(fin.DstPtr, fin.DstLength) : Span<byte>.Empty;
                fin.ResultOk = TryBuildUniform(default, levels, dstSpan, out int bw) ? (byte)1 : (byte)0;
                fin.BytesWritten = bw;
                return false;
            }
            if (rootLeafMask == Tree64Codec.OddRootActiveMask)
            {
                T first = rootLeafValues[0];
                bool allSame = true;
                for (int i = 1; i < rootLeafCount; i++)
                {
                    if (!AreEqual(in rootLeafValues[i], in first)) { allSame = false; break; }
                }
                if (allSame)
                {
                    if (allocateOwned)
                    {
                        ctx.OwnedResult = BuildUniformOwned(first, levels);
                        fin.BytesWritten = ctx.OwnedResult.Length;
                        fin.ResultOk = 1;
                        return false;
                    }
                    var dstSpan = fin.DstPtr != null ? new Span<byte>(fin.DstPtr, fin.DstLength) : Span<byte>.Empty;
                    fin.ResultOk = TryBuildUniform(first, levels, dstSpan, out int bw) ? (byte)1 : (byte)0;
                    fin.BytesWritten = bw;
                    return false;
                }
            }
        }

        // Pass 2: Exact prefix sums for [root (1), l1Nodes (rootChildCount), l2Nodes (l2NodeTotal), worker slabs...].
        int level2Base = 1 + rootChildCount;
        int runningNodes = level2Base + l2NodeTotal;
        int prefixLeafCount = rootLeafCount + l2LeafTotal;
        int runningValues = prefixLeafCount;
        int nonEmptyCount = 0;

        for (int task = 0; task < activeTaskCount; task++)
        {
            ref readonly var tm = ref meta[task];
            taskNodeBase[task] = (uint)runningNodes;
            taskValBase[task] = (uint)runningValues;
            int nc = tm.NodeCount;
            int vc = tm.ValueCount;
            if ((nc | vc) != 0)
            {
                nonEmptyTasks[nonEmptyCount++] = (byte)task;
                runningNodes += nc;
                runningValues += vc;
            }
        }

        for (int i = 0; i < rootChildCount; i++)
        {
            ulong sm = octSubMasks[i];
            ulong lm = octLeafMasks[i];
            l1Nodes[i] = new Tree64Node(
                sm, lm,
                sm != 0UL ? (uint)(level2Base + octL2NodeStart[i]) : 0u,
                lm != 0UL ? (uint)(rootLeafCount + octL2LeafStart[i]) : 0u);
        }

        for (int k = 0; k < l2NodeTotal; k++)
        {
            int task = l2NodeTaskArr[k];
            uint nb = taskNodeBase[task];
            uint vb = taskValBase[task];
            Tree64Node n = l2NodesArr[k];
            l2NodesArr[k] = new Tree64Node(
                n.ChildMask, n.LeafMask,
                n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u,
                n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u);
        }

        if (Tree64Codec.CurrentTargetFormatVersion == Tree64FormatVersion.V2)
        {
            Tree64Node[] stitched = ArrayPool<Tree64Node>.Shared.Rent(runningNodes);
            try
            {
                stitched[0] = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
                if (rootChildCount > 0)
                    l1Nodes.Slice(0, rootChildCount).CopyTo(stitched.AsSpan(1, rootChildCount));
                if (l2NodeTotal > 0)
                    l2NodesArr.AsSpan(0, l2NodeTotal).CopyTo(stitched.AsSpan(level2Base, l2NodeTotal));

                var lanes = ctx.Lanes;
                for (int a = 0; a < nonEmptyCount; a++)
                {
                    int task = nonEmptyTasks[a];
                    ref readonly var tm = ref meta[task];
                    int nc = tm.NodeCount;
                    if (nc <= 0) continue;
                    uint nb = taskNodeBase[task];
                    uint vb = taskValBase[task];
                    var slab = lanes[tm.Lane]!;
                    int ti = tm.LaneTaskIdx;
                    int nOff = slab.TaskNodeOffs[ti];
                    ReadOnlySpan<Tree64Node> srcNodes = nOff < 0
                        ? slab.OverflowNodes[ti]!.AsSpan(0, nc)
                        : slab.Nodes.AsSpan(nOff, nc);
                    for (int i = 0; i < nc; i++)
                    {
                        Tree64Node n = srcNodes[i];
                        stitched[(int)nb + i] = new Tree64Node(
                            n.ChildMask, n.LeafMask,
                            n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u,
                            n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u);
                    }
                }

                T[] prefixArr = ctx.OddPrefixLeafValues!;
                if (rootLeafCount > 0)
                    rootLeafValues.Slice(0, rootLeafCount).CopyTo(prefixArr.AsSpan(0, rootLeafCount));
                if (l2LeafTotal > 0)
                    l2LeafValsArr.AsSpan(0, l2LeafTotal).CopyTo(prefixArr.AsSpan(rootLeafCount, l2LeafTotal));

                bool ok = TryPrepareParallelV2TwoPhase(
                    stitched.AsSpan(0, runningNodes),
                    prefixArr.AsSpan(0, prefixLeafCount), runningValues,
                    new ReadOnlySpan<byte>(nonEmptyTasks, nonEmptyCount), nonEmptyCount,
                    ctx, ref fin, out bool runV2Phase2);
                fin.ResultOk = ok ? (byte)1 : (byte)0;
                return ok && runV2Phase2;
            }
            finally
            {
                ArrayPool<Tree64Node>.Shared.Return(stitched);
            }
        }

        int totalBytes = ComputeTreeByteLength(runningNodes, runningValues, out int valuesOffset);
        Span<byte> encoded;
        if (allocateOwned)
        {
#if NET10_0_OR_GREATER
            ctx.OwnedResult = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            ctx.OwnedResult = new byte[totalBytes];
#endif
            encoded = ctx.OwnedResult;
        }
        else
        {
            if (fin.DstLength < totalBytes)
            {
                fin.ResultOk = 0;
                return false;
            }
            encoded = new Span<byte>(fin.DstPtr, totalBytes);
        }

        Tree64Codec.WriteHeader(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)runningNodes, (uint)runningValues, (uint)valuesOffset);

        var rootNode = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
        Tree64Codec.WriteNodeUnchecked(encoded, 0, in rootNode);

        fin.ValuesOffset = valuesOffset;
        fin.BytesWritten = totalBytes;
        fin.IsV2 = 0;
        fin.ResultOk = 1;

        if (BitConverter.IsLittleEndian)
        {
            if (rootChildCount > 0)
            {
                MemoryMarshal.AsBytes(l1Nodes.Slice(0, rootChildCount))
                    .CopyTo(encoded.Slice(Tree64Codec.HeaderSize + Tree64Node.ByteSize));
            }
            if (l2NodeTotal > 0)
            {
                MemoryMarshal.AsBytes(l2NodesArr.AsSpan(0, l2NodeTotal))
                    .CopyTo(encoded.Slice(Tree64Codec.HeaderSize + level2Base * Tree64Node.ByteSize));
            }

            int rawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
            if (valuesOffset > rawNodeEnd)
                encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

            if (rootLeafCount > 0)
            {
                MemoryMarshal.AsBytes(rootLeafValues.Slice(0, rootLeafCount))
                    .CopyTo(encoded.Slice(valuesOffset));
            }
            if (l2LeafTotal > 0)
            {
                MemoryMarshal.AsBytes(l2LeafValsArr.AsSpan(0, l2LeafTotal))
                    .CopyTo(encoded.Slice(valuesOffset + rootLeafCount * ValueSize));
            }

            int valEnd = valuesOffset + runningValues * ValueSize;
            if (totalBytes > valEnd)
                encoded.Slice(valEnd, totalBytes - valEnd).Clear();

            return nonEmptyCount > 0;
        }

        // Big-endian sequential fallback inside mid-phase.
        var beLanes = ctx.Lanes;
        for (int i = 0; i < rootChildCount; i++)
            Tree64Codec.WriteNodeUnchecked(encoded, 1 + i, in l1Nodes[i]);
        for (int k = 0; k < l2NodeTotal; k++)
            Tree64Codec.WriteNodeUnchecked(encoded, level2Base + k, in l2NodesArr[k]);

        for (int a = 0; a < nonEmptyCount; a++)
        {
            int task = nonEmptyTasks[a];
            ref readonly var tm = ref meta[task];
            int nc = tm.NodeCount;
            if (nc == 0) continue;
            uint nb = taskNodeBase[task];
            uint vb = taskValBase[task];
            var slab = beLanes[tm.Lane]!;
            int ti = tm.LaneTaskIdx;
            int nOff = slab.TaskNodeOffs[ti];
            ReadOnlySpan<Tree64Node> srcNodes = nOff < 0
                ? slab.OverflowNodes[ti]!.AsSpan(0, nc)
                : slab.Nodes.AsSpan(nOff, nc);
            for (int i = 0; i < nc; i++)
            {
                Tree64Node n = srcNodes[i];
                uint fc = n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u;
                uint fv = n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u;
                var fixedNode = new Tree64Node(n.ChildMask, n.LeafMask, fc, fv);
                Tree64Codec.WriteNodeUnchecked(encoded, (int)nb + i, in fixedNode);
            }
        }

        int beRawNodeEnd = Tree64Codec.HeaderSize + runningNodes * Tree64Node.ByteSize;
        if (valuesOffset > beRawNodeEnd)
            encoded.Slice(beRawNodeEnd, valuesOffset - beRawNodeEnd).Clear();

        for (int i = 0; i < rootLeafCount; i++)
            WriteValueUnchecked(encoded, valuesOffset, i, rootLeafValues[i]);
        for (int i = 0; i < l2LeafTotal; i++)
            WriteValueUnchecked(encoded, valuesOffset, rootLeafCount + i, l2LeafValsArr[i]);

        for (int a = 0; a < nonEmptyCount; a++)
        {
            int task = nonEmptyTasks[a];
            ref readonly var tm = ref meta[task];
            int vc = tm.ValueCount;
            if (vc == 0) continue;
            int vb = (int)taskValBase[task];
            var slab = beLanes[tm.Lane]!;
            int ti = tm.LaneTaskIdx;
            int vOff = slab.TaskValOffs[ti];
            ReadOnlySpan<T> srcVals = vOff < 0
                ? slab.OverflowValues[ti]!.AsSpan(0, vc)
                : slab.Values.AsSpan(vOff, vc);
            for (int i = 0; i < vc; i++)
                WriteValueUnchecked(encoded, valuesOffset, vb + i, srcVals[i]);
        }

        int beValEnd = valuesOffset + runningValues * ValueSize;
        if (totalBytes > beValEnd)
            encoded.Slice(beValEnd, totalBytes - beValEnd).Clear();
        return false;
    }

    // -------------------------------------------------------------------------
    // 1. Parallel Dense Full (levels >= 6: 32 even tasks / 8 odd octants)
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DenseFullParallelState
    {
        public ParallelFinalizeState Fin;
        public T* SrcPtr;
        public int Side;
        public int PlaneStride;
        public int RootShift;
        public int NextShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
    }

    private static unsafe void DenseFullTaskWorker(object? ctxObj, nint stateAddr, int lane, int task)
    {
        ref readonly var s = ref *(DenseFullParallelState*)stateAddr;
        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            bool isEven = (s.Fin.Levels & 1) == 0;
            int zPerTask = isEven ? 2 : 1;
            ref var tm = ref s.Fin.Meta[task];
            byte* uTask = s.Fin.UniformBuf + task * UniformTaskStrideBytes;

            int cx = isEven ? (task >> 3) : (task >> 2);
            int cy = isEven ? ((task >> 1) & 3) : ((task >> 1) & 1);
            int czBase = isEven ? ((task & 1) << 1) : (task & 1);

            if (s.Layout == DenseVoxelLayout.Linear)
            {
                int stepX = s.PlaneStride << s.RootShift;
                int stepY = s.Side << s.RootShift;
                int stepZ = 1 << s.RootShift;
                int oxy = cx * stepX + cy * stepY;
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    var outcome = BuildLinearXyzNode(ref srcRef, oxy + (czBase + sub) * stepZ, s.Side, s.PlaneStride,
                        s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Brick4x4x4)
            {
                int brickSide = s.Side >> 2;
                int brickPlane = brickSide * brickSide;
                int brickStep = 1 << s.NextShift;
                int baseBX = cx * brickStep;
                int baseBY = cy * brickStep;
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    int baseBZ = (czBase + sub) * brickStep;
                    var outcome = BuildBrick4x4x4Node(ref srcRef, baseBX, baseBY, baseBZ, brickSide, brickPlane,
                        s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Morton)
            {
                int subVoxelShift = s.RootShift * 3;
                var t2m = Tree64LookupTables.Tree64ToMorton64;
                var oddMorton = Tree64LookupTables.OddRootMorton;
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    int slotIdx = task * zPerTask + sub;
                    int mCode = isEven ? t2m[slotIdx] : oddMorton[slotIdx];
                    int childMorton = mCode << subVoxelShift;
                    var outcome = BuildMortonNode(ref srcRef, childMorton, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else
            {
                int stepX = s.Strides.X << s.RootShift;
                int stepY = s.Strides.Y << s.RootShift;
                int stepZ = s.Strides.Z << s.RootShift;
                int oxy = cx * stepX + cy * stepY;
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    var outcome = BuildStridedNode(ref srcRef, oxy + (czBase + sub) * stepZ, in s.Strides,
                        s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteDenseFullParallel(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        int taskCount = GetParallelTaskCount(levels);
        int side = 1 << levels;

        Tree64ParallelTaskMeta* meta = stackalloc Tree64ParallelTaskMeta[taskCount];
        byte* uniformBuf = stackalloc byte[taskCount * UniformTaskStrideBytes];
        uint* taskNodeBase = stackalloc uint[taskCount];
        uint* taskValBase = stackalloc uint[taskCount];
        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        try
        {
            int rootShift = Tree64Codec.RootShift(levels);
            fixed (T* srcPtr = source)
            fixed (byte* dstPtr = destination)
            {
                var state = new DenseFullParallelState
                {
                    Fin = new ParallelFinalizeState
                    {
                        Meta = meta,
                        UniformBuf = uniformBuf,
                        TaskNodeBase = taskNodeBase,
                        TaskValBase = taskValBase,
                        DstPtr = allocateOwned ? null : dstPtr,
                        DstLength = allocateOwned ? 0 : destination.Length,
                        TaskCount = taskCount,
                        Levels = levels,
                        AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                    },
                    SrcPtr = srcPtr,
                    Side = side,
                    PlaneStride = side * side,
                    RootShift = rootShift,
                    NextShift = rootShift - 2,
                    Layout = layout,
                    Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton && layout != DenseVoxelLayout.Brick4x4x4
                        ? new LinearStrides(layout, side)
                        : default
                };
                var profile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.ExecuteTwoPhase(taskCount, profile,
                    &DenseFullTaskWorker, &PrepareFinalizeTwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&state));
#else
                VoxelWorkScheduler.ExecuteTwoPhase(taskCount, profile,
                    s_denseFullPhase1, s_prepareFinalizeTwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&state));
#endif
                bytesWritten = state.Fin.BytesWritten;
                ownedResult = ctx.OwnedResult;
                return state.Fin.ResultOk != 0;
            }
        }
        finally
        {
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Parallel Dense Shell (levels >= 6: Stage 1 + Stage 2 + Stage 3)
    // -------------------------------------------------------------------------

    private unsafe struct DenseOccParallelState
    {
        public T* SrcPtr;
        public ulong* OccPtr;
        public int Side;
        public int WordsPerRow;
        public int TotalWords;
        public int SlabCount;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
        public Tree64ParallelFlag* Flags;
    }

    private static unsafe void DenseOccSlabWorker(object? _, nint stateAddr, int slab)
    {
        ref readonly var s = ref *(DenseOccParallelState*)stateAddr;
        int side = s.Side;
        int wpr = s.WordsPerRow;
        int planeWords = side * wpr;

        if (s.Layout == DenseVoxelLayout.Linear)
        {
            int wordsPerSlab = s.TotalWords / s.SlabCount;
            int wStart = slab * wordsPerSlab;
            int wCount = slab == s.SlabCount - 1 ? (s.TotalWords - wStart) : wordsPerSlab;
            bool any = BuildOccupancyLinearXyz(
                new ReadOnlySpan<T>(s.SrcPtr + (nuint)(uint)wStart * 64, wCount * 64),
                side,
                new Span<ulong>(s.OccPtr + wStart, wCount));
            s.Flags[slab].AnySolid = any ? 1 : 0;
            return;
        }

        int xPerSlab = side / s.SlabCount;
        int xStart = slab * xPerSlab;
        int xEnd = slab == s.SlabCount - 1 ? side : xStart + xPerSlab;

        if (s.Layout == DenseVoxelLayout.Brick4x4x4)
        {
            bool any = BuildOccupancyBrick4x4x4Slice(
                ref Unsafe.AsRef<T>(s.SrcPtr),
                ref Unsafe.AsRef<ulong>(s.OccPtr),
                side, wpr, xStart >> 2, xEnd >> 2);
            s.Flags[slab].AnySolid = any ? 1 : 0;
            return;
        }

        if (s.Layout == DenseVoxelLayout.Morton)
        {
            new Span<ulong>(s.OccPtr + xStart * planeWords, (xEnd - xStart) * planeWords).Clear();
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
            var spread = OctreeCodec.Spread3;
            var t2m = Tree64LookupTables.Tree64ToMorton64;
            ulong anySolid = 0UL;

            for (int bx = xStart; bx < xEnd; bx += 4)
            {
                uint mx = spread[bx];
                for (int by = 0; by < side; by += 4)
                {
                    uint mxy = mx | (spread[by] << 1);
                    for (int bz = 0; bz < side; bz += 4)
                    {
                        int mortonBase = (int)(mxy | (spread[bz] << 2));
                        ref T blockRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
#if NET10_0_OR_GREATER
                        if (Vector256.IsHardwareAccelerated)
                        {
                            if (Unsafe.SizeOf<T>() == 4)
                            {
                                ref uint uRef = ref Unsafe.As<T, uint>(ref blockRef);
                                Vector256<uint> orAll =
                                    Vector256.LoadUnsafe(ref uRef, 0) | Vector256.LoadUnsafe(ref uRef, 8) |
                                    Vector256.LoadUnsafe(ref uRef, 16) | Vector256.LoadUnsafe(ref uRef, 24) |
                                    Vector256.LoadUnsafe(ref uRef, 32) | Vector256.LoadUnsafe(ref uRef, 40) |
                                    Vector256.LoadUnsafe(ref uRef, 48) | Vector256.LoadUnsafe(ref uRef, 56);
                                if (orAll == Vector256<uint>.Zero) continue;
                            }
                            else if (Unsafe.SizeOf<T>() == 1)
                            {
                                ref byte bRef = ref Unsafe.As<T, byte>(ref blockRef);
                                if ((Vector256.LoadUnsafe(ref bRef, 0) | Vector256.LoadUnsafe(ref bRef, 32)) == Vector256<byte>.Zero) continue;
                            }
                            else if (Unsafe.SizeOf<T>() == 2)
                            {
                                ref ushort sRef = ref Unsafe.As<T, ushort>(ref blockRef);
                                Vector256<ushort> orAll =
                                    Vector256.LoadUnsafe(ref sRef, 0) | Vector256.LoadUnsafe(ref sRef, 16) |
                                    Vector256.LoadUnsafe(ref sRef, 32) | Vector256.LoadUnsafe(ref sRef, 48);
                                if (orAll == Vector256<ushort>.Zero) continue;
                            }
                        }
#endif
                        int wz = bz >> 6;
                        int bitShift = bz & 63;
                        int baseWord = bx * planeWords + by * wpr + wz;
                        int slot = 0;
                        for (int dx = 0; dx < 4; dx++)
                        {
                            int xWord = baseWord + dx * planeWords;
                            for (int dy = 0; dy < 4; dy++)
                            {
                                ulong nib = 0UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot]))) nib |= 1UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 1]))) nib |= 2UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 2]))) nib |= 4UL;
                                if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 3]))) nib |= 8UL;
                                slot += 4;
                                if (nib != 0UL)
                                {
                                    Unsafe.Add(ref occRef, (nuint)(uint)(xWord + dy * wpr)) |= nib << bitShift;
                                    anySolid |= nib;
                                }
                            }
                        }
                    }
                }
            }
            s.Flags[slab].AnySolid = anySolid != 0UL ? 1 : 0;
            return;
        }

        // Strided layout slab [xStart .. xEnd)
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
            int sx = s.Strides.X, sy = s.Strides.Y, sz = s.Strides.Z;
            ulong anySolid = 0UL;
            nuint wordIdx = (nuint)(uint)(xStart * planeWords);
            for (int x = xStart; x < xEnd; x++)
            {
                int ox = x * sx;
                for (int y = 0; y < side; y++)
                {
                    int oxy = ox + y * sy;
                    for (int w = 0; w < wpr; w++)
                    {
                        int ozBase = oxy + (w << 6) * sz;
                        ulong bits = 0UL;
                        for (int b = 0; b < 64; b++)
                        {
                            if (!IsZero(in Unsafe.Add(ref srcRef, (nuint)(uint)(ozBase + b * sz))))
                                bits |= 1UL << b;
                        }
                        Unsafe.Add(ref occRef, wordIdx++) = bits;
                        anySolid |= bits;
                    }
                }
            }
            s.Flags[slab].AnySolid = anySolid != 0UL ? 1 : 0;
        }
    }

    private static unsafe bool BuildOccupancyBitmapParallel(
        ReadOnlySpan<T> source, int side, int wordsPerRow, DenseVoxelLayout layout, Span<ulong> occ)
    {
        int slabCount = 16; // 16 slabs x 4 X-planes (>= 2 KiB = 32 cache lines per slab) -> 0 false sharing!
        Tree64ParallelFlag* flags = stackalloc Tree64ParallelFlag[slabCount];
        fixed (T* srcPtr = source)
        fixed (ulong* occPtr = occ)
        {
            var state = new DenseOccParallelState
            {
                SrcPtr = srcPtr,
                OccPtr = occPtr,
                Side = side,
                WordsPerRow = wordsPerRow,
                TotalWords = occ.Length,
                SlabCount = slabCount,
                Layout = layout,
                Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton && layout != DenseVoxelLayout.Brick4x4x4
                    ? new LinearStrides(layout, side)
                    : default,
                Flags = flags
            };
            var occProfile = side == 64 ? VoxelWorkProfile.LastL3 : VoxelWorkProfile.ComputeHeavy;
#if NET10_0_OR_GREATER
            VoxelWorkScheduler.Execute(slabCount, occProfile, &DenseOccSlabWorker, null, (nint)(&state));
#else
            nint addr = (nint)(&state);
            VoxelWorkScheduler.Execute(slabCount, occProfile, sIdx => DenseOccSlabWorker(null, addr, sIdx));
#endif
        }

        for (int i = 0; i < slabCount; i++)
            if (flags[i].AnySolid != 0) return true;
        return false;
    }

    private unsafe struct ErodeShellParallelState
    {
        public ulong* OccPtr;
        public ulong* ShellPtr;
        public ulong* SummaryPtr;
        public int Side;
        public int WordsPerRow;
        public int SlabCount;
        public byte DoErode;
    }

    private static unsafe void ErodeShellSlabWorker(object? _, nint stateAddr, int slab)
    {
        ref readonly var s = ref *(ErodeShellParallelState*)stateAddr;
        int xPerSlab = s.Side / s.SlabCount;
        int xStart = slab * xPerSlab;
        int xEnd = slab == s.SlabCount - 1 ? s.Side : xStart + xPerSlab;
        ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
        ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);
        if (s.DoErode != 0)
            ErodeSixConnectedMultiWordRange(ref occRef, ref shRef, s.Side, s.WordsPerRow, xStart, xEnd);
        if (s.SummaryPtr != null)
            BuildBrickSummaryRange(ref shRef, ref Unsafe.AsRef<ulong>(s.SummaryPtr), s.Side, s.WordsPerRow, xStart, xEnd);
    }

    private static unsafe void ErodeOccupancyAndSummarize(
        ReadOnlySpan<ulong> occ,
        Span<ulong> shell,
        ulong* brickSummary,
        int side,
        int wordsPerRow,
        Tree64ShellConnectivity connectivity)
    {
        if (wordsPerRow == 1)
        {
            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);
            if (brickSummary != null)
            {
                BuildBrickSummaryRange(ref MemoryMarshal.GetReference(shell), ref Unsafe.AsRef<ulong>(brickSummary),
                    side, wordsPerRow, 0, side);
            }
            return;
        }

        // side >= 128 (wordsPerRow >= 2): parallelize AVX2 6-connected erosion + brickSummary in 1 fused L1D-hot dispatch!
        int slabCount = Math.Min(8, side >> 4); // >= 16 X-planes per slab (32 KiB+ per slab, aligned to 16^3 blocks!)
        bool fusedErode = connectivity == Tree64ShellConnectivity.SixConnected;
        if (!fusedErode)
            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

        if (slabCount > 1 && VoxelWorkScheduler.ComputeTargetConcurrency(slabCount, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            fixed (ulong* occPtr = occ)
            fixed (ulong* shPtr = shell)
            {
                var state = new ErodeShellParallelState
                {
                    OccPtr = occPtr,
                    ShellPtr = shPtr,
                    SummaryPtr = brickSummary,
                    Side = side,
                    WordsPerRow = wordsPerRow,
                    SlabCount = slabCount,
                    DoErode = fusedErode ? (byte)1 : (byte)0
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(slabCount, VoxelWorkProfile.ComputeHeavy, &ErodeShellSlabWorker, null, (nint)(&state));
#else
                nint addr = (nint)(&state);
                VoxelWorkScheduler.Execute(slabCount, VoxelWorkProfile.ComputeHeavy, sIdx => ErodeShellSlabWorker(null, addr, sIdx));
#endif
            }
            return;
        }

        if (fusedErode)
            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);
        if (brickSummary != null)
            BuildBrickSummaryRange(ref MemoryMarshal.GetReference(shell), ref Unsafe.AsRef<ulong>(brickSummary),
                side, wordsPerRow, 0, side);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DenseShellParallelState
    {
        public ParallelFinalizeState Fin;
        public T* SrcPtr;
        public ulong* ShellPtr;
        public ulong* BrickSummary;
        public int Side;
        public int PlaneStride;
        public int WordsPerRow;
        public int RootShift;
        public int NextShift;
        public DenseVoxelLayout Layout;
        public LinearStrides Strides;
    }

    private static unsafe void DenseShellTaskWorker(object? ctxObj, nint stateAddr, int lane, int task)
    {
        ref readonly var s = ref *(DenseShellParallelState*)stateAddr;
        bool isEven = (s.Fin.Levels & 1) == 0;
        int zPerTask = isEven ? 2 : 1;
        ref var tm = ref s.Fin.Meta[task];
        byte* uTask = s.Fin.UniformBuf + task * UniformTaskStrideBytes;

        // O(1) skip for levels == 6 when both 16^3 blocks in this task have empty shell (brickSummary == 0)!
        int s0 = task * zPerTask;
        if (s.Fin.Levels == 6 && s.BrickSummary != null)
        {
            ulong bm0 = s.BrickSummary[s0];
            ulong bm1 = s.BrickSummary[s0 + 1];
            if ((bm0 | bm1) == 0UL)
            {
                tm.Kind0 = 0;
                tm.Kind1 = 0;
                tm.NodeCount = 0;
                tm.ValueCount = 0;
                tm.HasOverflowNodes = 0;
                tm.HasOverflowValues = 0;
                return;
            }
        }

        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            ref T srcRef = ref Unsafe.AsRef<T>(s.SrcPtr);
            ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);

            int cx = isEven ? (task >> 3) : (task >> 2);
            int cy = isEven ? ((task >> 1) & 3) : ((task >> 1) & 1);
            int czBase = isEven ? ((task & 1) << 1) : (task & 1);
            int step = 1 << s.RootShift;
            int nx = cx * step;
            int ny = cy * step;

            if (s.Fin.Levels == 6 && s.BrickSummary != null)
            {
                if (s.Layout == DenseVoxelLayout.Linear)
                {
                    for (int sub = 0; sub < 2; sub++)
                    {
                        ulong bm = s.BrickSummary[s0 + sub];
                        var outcome = bm == 0UL
                            ? SubtreeOutcome.Empty
                            : BuildShellLinearXyzBlock16(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                                s.Side, s.PlaneStride, s.WordsPerRow, bm, ref scratch);
                        StoreTaskChild(ref tm, uTask, sub, in outcome);
                    }
                }
                else if (s.Layout == DenseVoxelLayout.Brick4x4x4)
                {
                    for (int sub = 0; sub < 2; sub++)
                    {
                        ulong bm = s.BrickSummary[s0 + sub];
                        var outcome = bm == 0UL
                            ? SubtreeOutcome.Empty
                            : BuildShellBrick4x4x4Block16(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                                s.Side, s.WordsPerRow, bm, ref scratch);
                        StoreTaskChild(ref tm, uTask, sub, in outcome);
                    }
                }
                else if (s.Layout == DenseVoxelLayout.Morton)
                {
                    int subVoxelShift = s.RootShift * 3;
                    var t2m = Tree64LookupTables.Tree64ToMorton64;
                    for (int sub = 0; sub < 2; sub++)
                    {
                        int slotIdx = s0 + sub;
                        ulong bm = s.BrickSummary[slotIdx];
                        var outcome = bm == 0UL
                            ? SubtreeOutcome.Empty
                            : BuildShellMortonBlock16(ref srcRef, ref shRef, (int)t2m[slotIdx] << subVoxelShift,
                                nx, ny, (czBase + sub) * step, s.Side, s.WordsPerRow, bm, ref scratch);
                        StoreTaskChild(ref tm, uTask, sub, in outcome);
                    }
                }
                else
                {
                    for (int sub = 0; sub < 2; sub++)
                    {
                        ulong bm = s.BrickSummary[s0 + sub];
                        var outcome = bm == 0UL
                            ? SubtreeOutcome.Empty
                            : BuildShellStridedBlock16(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                                s.Side, in s.Strides, s.WordsPerRow, bm, ref scratch);
                        StoreTaskChild(ref tm, uTask, sub, in outcome);
                    }
                }
            }
            else if (s.Layout == DenseVoxelLayout.Linear)
            {
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    var outcome = BuildShellLinearXyzNode(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                        s.Side, s.PlaneStride, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Brick4x4x4)
            {
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    var outcome = BuildShellBrick4x4x4Node(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                        s.Side, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else if (s.Layout == DenseVoxelLayout.Morton)
            {
                int subVoxelShift = s.RootShift * 3;
                var t2m = Tree64LookupTables.Tree64ToMorton64;
                var oddMorton = Tree64LookupTables.OddRootMorton;
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    int slotIdx = task * zPerTask + sub;
                    int mCode = isEven ? t2m[slotIdx] : oddMorton[slotIdx];
                    int childMorton = mCode << subVoxelShift;
                    var outcome = BuildShellMortonNode(ref srcRef, ref shRef, childMorton, nx, ny, (czBase + sub) * step,
                        s.Side, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }
            else
            {
                for (int sub = 0; sub < zPerTask; sub++)
                {
                    var outcome = BuildShellStridedNode(ref srcRef, ref shRef, nx, ny, (czBase + sub) * step,
                        s.Side, in s.Strides, s.WordsPerRow, s.NextShift, Tree64Codec.FullActiveMask, ref scratch);
                    StoreTaskChild(ref tm, uTask, sub, in outcome);
                }
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteDenseShellParallel(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        Tree64ShellConnectivity connectivity,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;

        int side = 1 << levels;
        int wordsPerRow = side >> 6;
        int totalWords = side * side * wordsPerRow;

        Tree64ParallelOccCache.Acquire(totalWords, out ulong[] rentedOcc, out ulong[] rentedShell, out bool rentedOccShell, out bool ownsOccHolder);
        try
        {
            Span<ulong> occ = rentedOcc.AsSpan(0, totalWords);
            if (!BuildOccupancyBitmapParallel(source, side, wordsPerRow, layout, occ))
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }

            Span<ulong> shell = rentedShell.AsSpan(0, totalWords);
            ulong* summaryBuf = stackalloc ulong[levels == 6 ? 64 : 1];
            ulong* brickSummary = levels == 6 ? summaryBuf : null;
            ErodeOccupancyAndSummarize(occ, shell, brickSummary, side, wordsPerRow, connectivity);

            int taskCount = GetParallelTaskCount(levels);

            Tree64ParallelTaskMeta* meta = stackalloc Tree64ParallelTaskMeta[taskCount];
            byte* uniformBuf = stackalloc byte[taskCount * UniformTaskStrideBytes];
            uint* taskNodeBase = stackalloc uint[taskCount];
            uint* taskValBase = stackalloc uint[taskCount];
            var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
            try
            {
                int rootShift = Tree64Codec.RootShift(levels);
                fixed (T* srcPtr = source)
                fixed (ulong* shPtr = shell)
                fixed (byte* dstPtr = destination)
                {
                    var state = new DenseShellParallelState
                    {
                        Fin = new ParallelFinalizeState
                        {
                            Meta = meta,
                            UniformBuf = uniformBuf,
                            TaskNodeBase = taskNodeBase,
                            TaskValBase = taskValBase,
                            DstPtr = allocateOwned ? null : dstPtr,
                            DstLength = allocateOwned ? 0 : destination.Length,
                            TaskCount = taskCount,
                            Levels = levels,
                            AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                        },
                        SrcPtr = srcPtr,
                        ShellPtr = shPtr,
                        BrickSummary = brickSummary,
                        Side = side,
                        PlaneStride = side * side,
                        WordsPerRow = wordsPerRow,
                        RootShift = rootShift,
                        NextShift = rootShift - 2,
                        Layout = layout,
                        Strides = layout != DenseVoxelLayout.Linear && layout != DenseVoxelLayout.Morton && layout != DenseVoxelLayout.Brick4x4x4
                            ? new LinearStrides(layout, side)
                            : default
                    };
                    var shProfile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.ExecuteTwoPhase(taskCount, shProfile,
                        &DenseShellTaskWorker, &PrepareFinalizeTwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&state));
#else
                    VoxelWorkScheduler.ExecuteTwoPhase(taskCount, shProfile,
                        s_denseShellPhase1, s_prepareFinalizeTwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&state));
#endif
                    bytesWritten = state.Fin.BytesWritten;
                    ownedResult = ctx.OwnedResult;
                    return state.Fin.ResultOk != 0;
                }
            }
            finally
            {
                ReleaseTwoPhaseContext(ctx, ownsCtx);
            }
        }
        finally
        {
            Tree64ParallelOccCache.Release(rentedOcc, rentedShell, rentedOccShell, ownsOccHolder);
        }
    }

    // -------------------------------------------------------------------------
    // 3 & 4. Parallel Octree Full & Octree Shell (levels >= 6: 32 even / 8 odd)
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static void DecodeOctreeTopSlots(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Span<byte> slotKind,
        Span<int> slotOffset,
        Span<T> slotUniform)
    {
        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        byte pUniform = DecodeOctreeNode(body, rootOffset, pVals, pDists);

        if ((levels & 1) != 0)
        {
            for (int o = 0; o < 8; o++)
            {
                if ((pUniform & (1 << o)) != 0)
                {
                    if (IsZero(in pVals[o]))
                    {
                        slotKind[o] = 0;
                    }
                    else
                    {
                        slotKind[o] = 1;
                        slotUniform[o] = pVals[o];
                    }
                }
                else
                {
                    slotKind[o] = 2;
                    slotOffset[o] = rootOffset - (int)pDists[o];
                }
            }
            return;
        }

        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;

        for (int o = 0; o < 8; o++)
        {
            int bBase = baseSlots[o];
            if ((pUniform & (1 << o)) != 0)
            {
                T v = pVals[o];
                byte k = IsZero(in v) ? (byte)0 : (byte)1;
                slotKind[bBase] = k; slotUniform[bBase] = v;
                slotKind[bBase + 1] = k; slotUniform[bBase + 1] = v;
                slotKind[bBase + 4] = k; slotUniform[bBase + 4] = v;
                slotKind[bBase + 5] = k; slotUniform[bBase + 5] = v;
                slotKind[bBase + 16] = k; slotUniform[bBase + 16] = v;
                slotKind[bBase + 17] = k; slotUniform[bBase + 17] = v;
                slotKind[bBase + 20] = k; slotUniform[bBase + 20] = v;
                slotKind[bBase + 21] = k; slotUniform[bBase + 21] = v;
            }
            else
            {
                int cOff = rootOffset - (int)pDists[o];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (IsZero(in gVals[g]))
                        {
                            slotKind[b] = 0;
                        }
                        else
                        {
                            slotKind[b] = 1;
                            slotUniform[b] = gVals[g];
                        }
                    }
                    else
                    {
                        slotKind[b] = 2;
                        slotOffset[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OctreeFullParallelState
    {
        public ParallelFinalizeState Fin;
        public byte* BodyPtr;
        public int BodyLength;
        public int ChildOctLevel;
        public byte* SlotKind;
        public int* SlotOffset;
        public T* SlotUniform;
        public byte* ActiveTaskMap;
    }

    private static unsafe void OctreeFullTaskWorker(object? ctxObj, nint stateAddr, int lane, int workIndex)
    {
        ref readonly var s = ref *(OctreeFullParallelState*)stateAddr;
        int task = s.ActiveTaskMap[workIndex];
        bool isEven = (s.Fin.Levels & 1) == 0;
        int zPerTask = isEven ? 2 : 1;
        ref var tm = ref s.Fin.Meta[task];
        byte* uTask = s.Fin.UniformBuf + task * UniformTaskStrideBytes;
        int s0 = task * zPerTask;

        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            for (int sub = 0; sub < zPerTask; sub++)
            {
                int slotIdx = s0 + sub;
                byte sk = s.SlotKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                    outcome = SubtreeOutcome.Empty;
                else if (sk == 1)
                    outcome = SubtreeOutcome.Uniform(s.SlotUniform[slotIdx]);
                else
                    outcome = BuildOctreeFullPairNode(body, s.SlotOffset[slotIdx], s.ChildOctLevel, ref scratch);

                StoreTaskChild(ref tm, uTask, sub, in outcome);
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OctreeFullOddParallelState
    {
        public OddDepth2FinalizeState OddFin;
        public byte* BodyPtr;
        public int BodyLength;
        public int GrandOctLevel;
        public int* GrandOffset;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static void DecodeOctreeOctantTo64Slots(
        ReadOnlySpan<byte> body,
        int octOffset,
        Span<byte> slotKind,
        Span<int> slotOffset,
        Span<T> slotUniform)
    {
        Span<T> pVals = stackalloc T[8];
        Span<uint> pDists = stackalloc uint[8];
        byte pUniform = DecodeOctreeNode(body, octOffset, pVals, pDists);

        Span<T> gVals = stackalloc T[8];
        Span<uint> gDists = stackalloc uint[8];
        var baseSlots = Tree64OctreeTables.OctantBaseSlot;
        var gOffsets = Tree64OctreeTables.GrandchildSlotOffset;

        for (int p = 0; p < 8; p++)
        {
            int bBase = baseSlots[p];
            if ((pUniform & (1 << p)) != 0)
            {
                T v = pVals[p];
                byte k = IsZero(in v) ? (byte)0 : (byte)1;
                slotKind[bBase] = k; slotUniform[bBase] = v;
                slotKind[bBase + 1] = k; slotUniform[bBase + 1] = v;
                slotKind[bBase + 4] = k; slotUniform[bBase + 4] = v;
                slotKind[bBase + 5] = k; slotUniform[bBase + 5] = v;
                slotKind[bBase + 16] = k; slotUniform[bBase + 16] = v;
                slotKind[bBase + 17] = k; slotUniform[bBase + 17] = v;
                slotKind[bBase + 20] = k; slotUniform[bBase + 20] = v;
                slotKind[bBase + 21] = k; slotUniform[bBase + 21] = v;
            }
            else
            {
                int cOff = octOffset - (int)pDists[p];
                byte gUniform = DecodeOctreeNode(body, cOff, gVals, gDists);
                for (int g = 0; g < 8; g++)
                {
                    int b = bBase + gOffsets[g];
                    if ((gUniform & (1 << g)) != 0)
                    {
                        if (IsZero(in gVals[g]))
                        {
                            slotKind[b] = 0;
                        }
                        else
                        {
                            slotKind[b] = 1;
                            slotUniform[b] = gVals[g];
                        }
                    }
                    else
                    {
                        slotKind[b] = 2;
                        slotOffset[b] = cOff - (int)gDists[g];
                    }
                }
            }
        }
    }

    private static unsafe void OctreeFullOddDepth2Worker(object? ctxObj, nint stateAddr, int lane, int task)
    {
        ref readonly var s = ref *(OctreeFullOddParallelState*)stateAddr;
        ref var cr = ref s.OddFin.OddCols[task];
        ref var tm = ref s.OddFin.Fin.Meta[task];
        byte* uTask = s.OddFin.Fin.UniformBuf + task * OddColUniformStrideBytes;
        int slotBase = (cr.Octant << 6) | (cr.Col << 2);

        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            int grandOctLevel = s.GrandOctLevel;
            for (int sub = 0; sub < 4; sub++)
            {
                int slotIdx = slotBase | sub;
                byte sk = s.OddFin.GrandKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                    outcome = SubtreeOutcome.Empty;
                else if (sk == 1)
                    outcome = SubtreeOutcome.Uniform(s.OddFin.GrandUniform[slotIdx]);
                else
                    outcome = BuildOctreeFullPairNode(body, s.GrandOffset[slotIdx], grandOctLevel, ref scratch);

                StoreOddColChild(ref cr, uTask, sub, in outcome);
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeFullOddDepth2Parallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        byte* rootKind = stackalloc byte[8];
        int* rootOctOffset = stackalloc int[8];
        T* rootUniform = stackalloc T[8];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(rootKind, 8),
            new Span<int>(rootOctOffset, 8),
            new Span<T>(rootUniform, 8));

        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        try
        {
            ctx.EnsureOddDepth2Buffers();
            byte[] grandKindArr = ctx.OddGrandKind!;
            int[] grandOffsetArr = ctx.OddGrandOffset!;
            T[] grandUniformArr = ctx.OddGrandUniform!;
            Tree64OddColResult[] oddColsArr = ctx.OddColResults!;

            byte* octExpanded = stackalloc byte[8];
            byte* colTaskIndex = stackalloc byte[128];
            int activeTaskCount = 0;

            for (int o = 0; o < 8; o++)
            {
                if (rootKind[o] != 2)
                {
                    octExpanded[o] = 0;
                    continue;
                }

                octExpanded[o] = 1;
                int oSlotBase = o << 6;
                DecodeOctreeOctantTo64Slots(body, rootOctOffset[o],
                    grandKindArr.AsSpan(oSlotBase, 64),
                    grandOffsetArr.AsSpan(oSlotBase, 64),
                    grandUniformArr.AsSpan(oSlotBase, 64));

                int oColBase = o << 4;
                for (int col = 0; col < 16; col++)
                {
                    int b0 = oSlotBase | (col << 2);
                    if (grandKindArr[b0] == 2 || grandKindArr[b0 + 1] == 2 ||
                        grandKindArr[b0 + 2] == 2 || grandKindArr[b0 + 3] == 2)
                    {
                        int t = activeTaskCount++;
                        colTaskIndex[oColBase | col] = (byte)t;
                        oddColsArr[t].Octant = (byte)o;
                        oddColsArr[t].Col = (byte)col;
                    }
                    else
                    {
                        colTaskIndex[oColBase | col] = 0xFF;
                    }
                }
            }

            fixed (byte* bodyPtr = body)
            fixed (byte* dstPtr = destination)
            fixed (Tree64ParallelTaskMeta* metaPtr = ctx.OddMeta)
            fixed (Tree64OddColResult* oddColsPtr = oddColsArr)
            fixed (byte* oddUniformPtr = ctx.OddUniformBuf)
            fixed (uint* taskNodeBasePtr = ctx.OddTaskNodeBase)
            fixed (uint* taskValBasePtr = ctx.OddTaskValBase)
            fixed (byte* grandKindPtr = grandKindArr)
            fixed (int* grandOffsetPtr = grandOffsetArr)
            fixed (T* grandUniformPtr = grandUniformArr)
            {
                var state = new OctreeFullOddParallelState
                {
                    OddFin = new OddDepth2FinalizeState
                    {
                        Fin = new ParallelFinalizeState
                        {
                            Meta = metaPtr,
                            UniformBuf = oddUniformPtr,
                            TaskNodeBase = taskNodeBasePtr,
                            TaskValBase = taskValBasePtr,
                            DstPtr = allocateOwned ? null : dstPtr,
                            DstLength = allocateOwned ? 0 : destination.Length,
                            TaskCount = activeTaskCount,
                            Levels = levels,
                            AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                        },
                        OddCols = oddColsPtr,
                        RootKind = rootKind,
                        RootUniform = rootUniform,
                        OctExpanded = octExpanded,
                        ColTaskIndex = colTaskIndex,
                        GrandKind = grandKindPtr,
                        GrandUniform = grandUniformPtr
                    },
                    BodyPtr = bodyPtr,
                    BodyLength = body.Length,
                    GrandOctLevel = levels - 3,
                    GrandOffset = grandOffsetPtr
                };

                if (activeTaskCount == 0)
                {
                    PrepareFinalizeOddDepth2TwoPhase(ctx, (nint)(&state), 1);
                }
                else
                {
                    // Cap at physical cores (0 SMT) so ~64-128 depth-2 tasks never spawn 32 SMT threads that thrash L2 slabs (PAR-05/PAR-05b).
                    const VoxelWorkProfile octProfile = VoxelWorkProfile.BandwidthBound;
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, octProfile,
                        &OctreeFullOddDepth2Worker, &PrepareFinalizeOddDepth2TwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&state));
#else
                    VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, octProfile,
                        s_octreeFullOddPhase1, s_prepareFinalizeOddDepth2TwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&state));
#endif
                }

                bytesWritten = state.OddFin.Fin.BytesWritten;
                ownedResult = ctx.OwnedResult;
                return state.OddFin.Fin.ResultOk != 0;
            }
        }
        finally
        {
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeFullParallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        if ((levels & 1) != 0)
            return ExecuteOctreeFullOddDepth2Parallel(body, rootOffset, levels, destination, out bytesWritten, out ownedResult, allocateOwned);

        bool isEven = true;
        int taskCount = GetParallelTaskCount(levels);
        int totalSlots = isEven ? 64 : 8;
        int childOctLevel = isEven ? levels - 2 : levels - 1;

        byte* slotKind = stackalloc byte[totalSlots];
        int* slotOffset = stackalloc int[totalSlots];
        T* slotUniform = stackalloc T[totalSlots];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(slotKind, totalSlots),
            new Span<int>(slotOffset, totalSlots),
            new Span<T>(slotUniform, totalSlots));

        Tree64ParallelTaskMeta* meta = stackalloc Tree64ParallelTaskMeta[taskCount];
        byte* uniformBuf = stackalloc byte[taskCount * UniformTaskStrideBytes];
        uint* taskNodeBase = stackalloc uint[taskCount];
        uint* taskValBase = stackalloc uint[taskCount];
        byte* activeTaskMap = stackalloc byte[taskCount];
        int zPerTask = isEven ? 2 : 1;
        int activeTaskCount = 0;
        for (int t = 0; t < taskCount; t++)
        {
            int s0 = t * zPerTask;
            byte k0 = slotKind[s0];
            bool needsWork = k0 == 2 || (isEven && slotKind[s0 + 1] == 2);
            if (needsWork)
            {
                activeTaskMap[activeTaskCount++] = (byte)t;
            }
            else
            {
                ref var tm = ref meta[t];
                byte* uTask = uniformBuf + t * UniformTaskStrideBytes;
                StoreTaskChild(ref tm, uTask, 0, k0 == 0 ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(slotUniform[s0]));
                if (isEven)
                {
                    byte k1 = slotKind[s0 + 1];
                    StoreTaskChild(ref tm, uTask, 1, k1 == 0 ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(slotUniform[s0 + 1]));
                }
                tm.NodeCount = 0;
                tm.ValueCount = 0;
                tm.HasOverflowNodes = 0;
                tm.HasOverflowValues = 0;
            }
        }

        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        try
        {
            fixed (byte* bodyPtr = body)
            fixed (byte* dstPtr = destination)
            {
                var state = new OctreeFullParallelState
                {
                    Fin = new ParallelFinalizeState
                    {
                        Meta = meta,
                        UniformBuf = uniformBuf,
                        TaskNodeBase = taskNodeBase,
                        TaskValBase = taskValBase,
                        DstPtr = allocateOwned ? null : dstPtr,
                        DstLength = allocateOwned ? 0 : destination.Length,
                        TaskCount = taskCount,
                        Levels = levels,
                        AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                    },
                    BodyPtr = bodyPtr,
                    BodyLength = body.Length,
                    ChildOctLevel = childOctLevel,
                    SlotKind = slotKind,
                    SlotOffset = slotOffset,
                    SlotUniform = slotUniform,
                    ActiveTaskMap = activeTaskMap
                };
                if (activeTaskCount == 0)
                {
                    PrepareFinalizeTwoPhase(ctx, (nint)(&state), 1);
                }
                else
                {
                    var octProfile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, octProfile,
                        &OctreeFullTaskWorker, &PrepareFinalizeTwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&state));
#else
                    VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, octProfile,
                        s_octreeFullPhase1, s_prepareFinalizeTwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&state));
#endif
                }
                bytesWritten = state.Fin.BytesWritten;
                ownedResult = ctx.OwnedResult;
                return state.Fin.ResultOk != 0;
            }
        }
        finally
        {
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }

    // Parallel Stage 1 for Octree Shell: 16 (cx, cy) columns (or 4 (ox, oy) columns for odd).
    // Each column owns strictly disjoint (x, y) ulong rows (128-byte aligned!) -> ZERO ulong races, ZERO false sharing!
    private unsafe struct OctreeOccParallelState
    {
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* OccPtr;
        public int Levels;
        public int Side;
        public int WordsPerRow;
        public int ChildOctLevel;
        public int ChildSide;
        public byte* SlotKind;
        public int* SlotOffset;
        public Tree64ParallelFlag* Flags;
    }

    private static unsafe void OctreeOccColumnWorker(object? _, nint stateAddr, int col)
    {
        ref readonly var s = ref *(OctreeOccParallelState*)stateAddr;
        var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
        ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
        int cx = col >> 2;
        int cy = col & 3;
        int childSide = s.ChildSide;
        int bx = cx * childSide;
        int by = cy * childSide;
        int side = s.Side;
        int wpr = s.WordsPerRow;
        int planeWords = side * wpr;

        // First-touch parallel clear of this column's strictly disjoint 128B-aligned (x, y) occ slice!
        int rowWords = childSide * wpr;
        for (int dx = 0; dx < childSide; dx++)
        {
            new Span<ulong>(s.OccPtr + (bx + dx) * planeWords + by * wpr, rowWords).Clear();
        }

        bool any = false;
        for (int cz = 0; cz < 4; cz++)
        {
            int slotIdx = (col << 2) | cz;
            byte sk = s.SlotKind[slotIdx];
            if (sk == 0) continue;
            int bz = cz * childSide;
            if (sk == 1)
            {
                FillOccupancySolidCube(ref occRef, bx, by, bz, childSide, side, wpr);
                any = true;
            }
            else
            {
                if (FillOccupancyFromOctree(body, s.SlotOffset[slotIdx], s.ChildOctLevel, bx, by, bz, side, wpr, ref occRef))
                    any = true;
            }
        }
        s.Flags[col].AnySolid = any ? 1 : 0;
    }

    private unsafe struct OctreeOcc64ParallelState
    {
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* OccPtr;
        public int Side;
        public int WordsPerRow;
        public int ChildOctLevel;
        public int ChildSide;
        public byte* OctExpanded;
        public byte* GrandKind;
        public int* GrandOffset;
        public int* AnySolidPtr;
    }

    // 64 disjoint 256B-aligned (cx8, cy8) 16x16x128 columns for odd levels >= 7 (PAR-05/PAR-05b):
    // unlocks ~32 active terrain columns across all 16 physical cores instead of 8 active / 8 idle sky columns!
    private static unsafe void OctreeOccColumn64Worker(object? _, nint stateAddr, int col)
    {
        ref readonly var s = ref *(OctreeOcc64ParallelState*)stateAddr;
        var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
        ref ulong occRef = ref Unsafe.AsRef<ulong>(s.OccPtr);
        int cx8 = col >> 3;
        int cy8 = col & 7;
        int childSide = s.ChildSide;
        int bx = cx8 * childSide;
        int by = cy8 * childSide;
        int side = s.Side;
        int wpr = s.WordsPerRow;
        int planeWords = side * wpr;

        // First-touch parallel clear of this column's strictly disjoint 256B-aligned (x, y) occ slice!
        int rowWords = childSide * wpr;
        for (int dx = 0; dx < childSide; dx++)
        {
            new Span<ulong>(s.OccPtr + (bx + dx) * planeWords + by * wpr, rowWords).Clear();
        }

        int ox = cx8 >> 2;
        int cx4 = cx8 & 3;
        int oy = cy8 >> 2;
        int cy4 = cy8 & 3;
        int octSide = childSide << 2;
        int colSubBase = (cx4 << 4) | (cy4 << 2);
        bool any = false;

        for (int oz = 0; oz < 2; oz++)
        {
            int o = (ox << 2) | (oy << 1) | oz;
            if (s.OctExpanded[o] == 0) continue;

            int slotBase = (o << 6) | colSubBase;
            int bzOct = oz * octSide;
            for (int cz4 = 0; cz4 < 4; cz4++)
            {
                int slotIdx = slotBase | cz4;
                byte sk = s.GrandKind[slotIdx];
                if (sk == 0) continue;
                int bz = bzOct + cz4 * childSide;
                if (sk == 1)
                {
                    FillOccupancySolidCube(ref occRef, bx, by, bz, childSide, side, wpr);
                    any = true;
                }
                else
                {
                    if (FillOccupancyFromOctree(body, s.GrandOffset[slotIdx], s.ChildOctLevel, bx, by, bz, side, wpr, ref occRef))
                        any = true;
                }
            }
        }

        if (any && System.Threading.Volatile.Read(ref *s.AnySolidPtr) == 0)
            System.Threading.Volatile.Write(ref *s.AnySolidPtr, 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OctreeShellOddParallelState
    {
        public OddDepth2FinalizeState OddFin;
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* ShellPtr;
        public ulong* BrickSummary;
        public int Side;
        public int WordsPerRow;
        public int GrandOctLevel;
        public int GrandSide;
        public int* GrandOffset;
    }

    private static unsafe void OctreeShellOddDepth2Worker(object? ctxObj, nint stateAddr, int lane, int task)
    {
        ref readonly var s = ref *(OctreeShellOddParallelState*)stateAddr;
        ref var cr = ref s.OddFin.OddCols[task];
        ref var tm = ref s.OddFin.Fin.Meta[task];
        byte* uTask = s.OddFin.Fin.UniformBuf + task * OddColUniformStrideBytes;

        int o = cr.Octant;
        int col = cr.Col;
        int slotBase = (o << 6) | (col << 2);
        int ox = o >> 2;
        int oy = (o >> 1) & 1;
        int oz = o & 1;
        int cx = col >> 2;
        int cy = col & 3;
        int grandSide = s.GrandSide;
        int bx = ((ox << 2) | cx) * grandSide;
        int by = ((oy << 2) | cy) * grandSide;
        int bzBase = (oz << 2) * grandSide;

        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);
            ulong* brickSummary = s.BrickSummary;
            int bxyBase = (((ox << 2) | cx) << 6) | (((oy << 2) | cy) << 3) | (oz << 2);

            for (int sub = 0; sub < 4; sub++)
            {
                int slotIdx = slotBase | sub;
                byte sk = s.OddFin.GrandKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                {
                    outcome = SubtreeOutcome.Empty;
                }
                else if (brickSummary != null)
                {
                    ulong bm = brickSummary[bxyBase | sub];
                    if (bm == 0UL)
                        outcome = SubtreeOutcome.Empty;
                    else if (sk == 1)
                        outcome = BuildUniformMaskedBlock16(in s.OddFin.GrandUniform[slotIdx], bx, by, bzBase + sub * grandSide,
                            s.Side, s.WordsPerRow, bm, ref shRef, ref scratch);
                    else
                        outcome = BuildOctreeShellBlock16(body, s.GrandOffset[slotIdx], bx, by, bzBase + sub * grandSide,
                            s.Side, s.WordsPerRow, bm, ref shRef, ref scratch);
                }
                else if (sk == 1)
                {
                    outcome = BuildUniformMaskedSubtree(in s.OddFin.GrandUniform[slotIdx], bx, by, bzBase + sub * grandSide,
                        s.GrandOctLevel - 2, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }
                else
                {
                    outcome = BuildOctreeShellPairNode(body, s.GrandOffset[slotIdx], s.GrandOctLevel,
                        bx, by, bzBase + sub * grandSide, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }

                StoreOddColChild(ref cr, uTask, sub, in outcome);
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeShellOddParallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Tree64ShellConnectivity connectivity,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;

        int side = 1 << levels;
        int wordsPerRow = side >> 6;
        int totalWords = side * side * wordsPerRow;

        byte* rootKind = stackalloc byte[8];
        int* rootOctOffset = stackalloc int[8];
        T* rootUniform = stackalloc T[8];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(rootKind, 8),
            new Span<int>(rootOctOffset, 8),
            new Span<T>(rootUniform, 8));

        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        try
        {
            ctx.EnsureOddDepth2Buffers();
            byte[] grandKindArr = ctx.OddGrandKind!;
            int[] grandOffsetArr = ctx.OddGrandOffset!;
            T[] grandUniformArr = ctx.OddGrandUniform!;
            Tree64OddColResult[] oddColsArr = ctx.OddColResults!;

            byte* octExpanded = stackalloc byte[8];
            bool anyOct = false;
            for (int o = 0; o < 8; o++)
            {
                byte rk = rootKind[o];
                if (rk == 0)
                {
                    octExpanded[o] = 0;
                    continue;
                }

                octExpanded[o] = 1;
                anyOct = true;
                int oSlotBase = o << 6;
                if (rk == 1)
                {
                    grandKindArr.AsSpan(oSlotBase, 64).Fill(1);
                    grandUniformArr.AsSpan(oSlotBase, 64).Fill(rootUniform[o]);
                }
                else
                {
                    DecodeOctreeOctantTo64Slots(body, rootOctOffset[o],
                        grandKindArr.AsSpan(oSlotBase, 64),
                        grandOffsetArr.AsSpan(oSlotBase, 64),
                        grandUniformArr.AsSpan(oSlotBase, 64));
                }
            }

            if (!anyOct)
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }

            int grandOctLevel = levels - 3;
            int grandSide = 1 << grandOctLevel;

            Tree64ParallelOccCache.Acquire(totalWords, out ulong[] rentedOcc, out ulong[] rentedShell, out bool rentedOccShell, out bool ownsOccHolder);
            try
            {
                Span<ulong> occ = rentedOcc.AsSpan(0, totalWords);
                int anySolid = 0;

                fixed (byte* bodyPtr = body)
                fixed (ulong* occPtr = occ)
                fixed (byte* grandKindPtr = grandKindArr)
                fixed (int* grandOffsetPtr = grandOffsetArr)
                {
                    var occState = new OctreeOcc64ParallelState
                    {
                        BodyPtr = bodyPtr,
                        BodyLength = body.Length,
                        OccPtr = occPtr,
                        Side = side,
                        WordsPerRow = wordsPerRow,
                        ChildOctLevel = grandOctLevel,
                        ChildSide = grandSide,
                        OctExpanded = octExpanded,
                        GrandKind = grandKindPtr,
                        GrandOffset = grandOffsetPtr,
                        AnySolidPtr = &anySolid
                    };
                    // 64 disjoint columns across physical cores only (0 SMT via BandwidthBound, PAR-05/PAR-05b).
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.Execute(64, VoxelWorkProfile.BandwidthBound, &OctreeOccColumn64Worker, null, (nint)(&occState));
#else
                    nint occAddr = (nint)(&occState);
                    VoxelWorkScheduler.Execute(64, VoxelWorkProfile.BandwidthBound, col => OctreeOccColumn64Worker(null, occAddr, col));
#endif
                }

                if (anySolid == 0)
                {
                    if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                    return TryBuildUniform(default, levels, destination, out bytesWritten);
                }

                Span<ulong> shell = rentedShell.AsSpan(0, totalWords);
                ulong* summaryBuf = stackalloc ulong[levels == 7 ? 512 : 1];
                ulong* brickSummary = levels == 7 ? summaryBuf : null;
                ErodeOccupancyAndSummarize(occ, shell, brickSummary, side, wordsPerRow, connectivity);

                byte* colTaskIndex = stackalloc byte[128];
                int activeTaskCount = 0;
                for (int o = 0; o < 8; o++)
                {
                    if (octExpanded[o] == 0) continue;

                    int oSlotBase = o << 6;
                    int ox = o >> 2;
                    int oy = (o >> 1) & 1;
                    int oz = o & 1;
                    int oColBase = o << 4;

                    for (int col = 0; col < 16; col++)
                    {
                        int b0 = oSlotBase | (col << 2);
                        bool anyWork = false;
                        if (brickSummary != null)
                        {
                            int bxyBase = (((ox << 2) | (col >> 2)) << 6) | (((oy << 2) | (col & 3)) << 3) | (oz << 2);
                            for (int sub = 0; sub < 4; sub++)
                            {
                                if (grandKindArr[b0 + sub] != 0)
                                {
                                    if (brickSummary[bxyBase | sub] == 0UL)
                                        grandKindArr[b0 + sub] = 0;
                                    else
                                        anyWork = true;
                                }
                            }
                        }
                        else
                        {
                            anyWork = (grandKindArr[b0] | grandKindArr[b0 + 1] | grandKindArr[b0 + 2] | grandKindArr[b0 + 3]) != 0;
                        }

                        if (anyWork)
                        {
                            int t = activeTaskCount++;
                            colTaskIndex[oColBase | col] = (byte)t;
                            oddColsArr[t].Octant = (byte)o;
                            oddColsArr[t].Col = (byte)col;
                        }
                        else
                        {
                            colTaskIndex[oColBase | col] = 0xFF;
                        }
                    }
                }

                fixed (byte* bodyPtr = body)
                fixed (ulong* shPtr = shell)
                fixed (byte* dstPtr = destination)
                fixed (Tree64ParallelTaskMeta* metaPtr = ctx.OddMeta)
                fixed (Tree64OddColResult* oddColsPtr = oddColsArr)
                fixed (byte* oddUniformPtr = ctx.OddUniformBuf)
                fixed (uint* taskNodeBasePtr = ctx.OddTaskNodeBase)
                fixed (uint* taskValBasePtr = ctx.OddTaskValBase)
                fixed (byte* grandKindPtr = grandKindArr)
                fixed (int* grandOffsetPtr = grandOffsetArr)
                fixed (T* grandUniformPtr = grandUniformArr)
                {
                    var shState = new OctreeShellOddParallelState
                    {
                        OddFin = new OddDepth2FinalizeState
                        {
                            Fin = new ParallelFinalizeState
                            {
                                Meta = metaPtr,
                                UniformBuf = oddUniformPtr,
                                TaskNodeBase = taskNodeBasePtr,
                                TaskValBase = taskValBasePtr,
                                DstPtr = allocateOwned ? null : dstPtr,
                                DstLength = allocateOwned ? 0 : destination.Length,
                                TaskCount = activeTaskCount,
                                Levels = levels,
                                AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                            },
                            OddCols = oddColsPtr,
                            RootKind = rootKind,
                            RootUniform = rootUniform,
                            OctExpanded = octExpanded,
                            ColTaskIndex = colTaskIndex,
                            GrandKind = grandKindPtr,
                            GrandUniform = grandUniformPtr
                        },
                        BodyPtr = bodyPtr,
                        BodyLength = body.Length,
                        ShellPtr = shPtr,
                        BrickSummary = brickSummary,
                        Side = side,
                        WordsPerRow = wordsPerRow,
                        GrandOctLevel = grandOctLevel,
                        GrandSide = grandSide,
                        GrandOffset = grandOffsetPtr
                    };

                    if (activeTaskCount == 0)
                    {
                        PrepareFinalizeOddDepth2TwoPhase(ctx, (nint)(&shState), 1);
                    }
                    else
                    {
                        // Cap at physical cores (0 SMT) so ~64-128 depth-2 tasks never spawn 32 SMT threads that thrash L2 slabs (PAR-05/PAR-05b).
                        const VoxelWorkProfile shProfile = VoxelWorkProfile.BandwidthBound;
#if NET10_0_OR_GREATER
                        VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, shProfile,
                            &OctreeShellOddDepth2Worker, &PrepareFinalizeOddDepth2TwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&shState));
#else
                        VoxelWorkScheduler.ExecuteTwoPhase(activeTaskCount, shProfile,
                            s_octreeShellOddPhase1, s_prepareFinalizeOddDepth2TwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&shState));
#endif
                    }

                    bytesWritten = shState.OddFin.Fin.BytesWritten;
                    ownedResult = ctx.OwnedResult;
                    return shState.OddFin.Fin.ResultOk != 0;
                }
            }
            finally
            {
                Tree64ParallelOccCache.Release(rentedOcc, rentedShell, rentedOccShell, ownsOccHolder);
            }
        }
        finally
        {
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct OctreeShellParallelState
    {
        public ParallelFinalizeState Fin;
        public byte* BodyPtr;
        public int BodyLength;
        public ulong* ShellPtr;
        public ulong* BrickSummary;
        public int Side;
        public int BSide;
        public int WordsPerRow;
        public int ChildOctLevel;
        public int ChildSide;
        public byte* SlotKind;
        public int* SlotOffset;
        public T* SlotUniform;
    }

    private static unsafe void OctreeShellTaskWorker(object? ctxObj, nint stateAddr, int lane, int task)
    {
        ref readonly var s = ref *(OctreeShellParallelState*)stateAddr;
        bool isEven = (s.Fin.Levels & 1) == 0;
        int zPerTask = isEven ? 2 : 1;
        ref var tm = ref s.Fin.Meta[task];
        byte* uTask = s.Fin.UniformBuf + task * UniformTaskStrideBytes;

        int s0 = task * zPerTask;
        if (s.SlotKind[s0] == 0 && (!isEven || s.SlotKind[s0 + 1] == 0))
        {
            tm.Kind0 = 0;
            tm.Kind1 = 0;
            tm.NodeCount = 0;
            tm.ValueCount = 0;
            tm.HasOverflowNodes = 0;
            tm.HasOverflowValues = 0;
            return;
        }

        if (s.Fin.Levels == 6 && s.BrickSummary != null)
        {
            ulong bm0 = s.SlotKind[s0] == 0 ? 0UL : s.BrickSummary[s0];
            ulong bm1 = s.SlotKind[s0 + 1] == 0 ? 0UL : s.BrickSummary[s0 + 1];
            if ((bm0 | bm1) == 0UL)
            {
                tm.Kind0 = 0;
                tm.Kind1 = 0;
                tm.NodeCount = 0;
                tm.ValueCount = 0;
                tm.HasOverflowNodes = 0;
                tm.HasOverflowValues = 0;
                return;
            }
        }

        var slab = AcquireLaneSlab((ParallelTwoPhaseContext)ctxObj!, lane);
        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            var body = new ReadOnlySpan<byte>(s.BodyPtr, s.BodyLength);
            ref ulong shRef = ref Unsafe.AsRef<ulong>(s.ShellPtr);
            int cx = isEven ? (task >> 3) : (task >> 2);
            int cy = isEven ? ((task >> 1) & 3) : ((task >> 1) & 1);
            int czBase = isEven ? ((task & 1) << 1) : (task & 1);
            int childSide = s.ChildSide;
            int bx = cx * childSide;
            int by = cy * childSide;

            for (int sub = 0; sub < zPerTask; sub++)
            {
                int slotIdx = s0 + sub;
                byte sk = s.SlotKind[slotIdx];
                SubtreeOutcome outcome;
                if (sk == 0)
                {
                    outcome = SubtreeOutcome.Empty;
                }
                else if (s.Fin.Levels == 6 && s.BrickSummary != null)
                {
                    ulong bm = s.BrickSummary[slotIdx];
                    if (bm == 0UL)
                        outcome = SubtreeOutcome.Empty;
                    else if (sk == 1)
                        outcome = BuildUniformMaskedBlock16(in s.SlotUniform[slotIdx], bx, by, (czBase + sub) * childSide,
                            s.Side, s.WordsPerRow, bm, ref shRef, ref scratch);
                    else
                        outcome = BuildOctreeShellBlock16(body, s.SlotOffset[slotIdx], bx, by, (czBase + sub) * childSide,
                            s.Side, s.WordsPerRow, bm, ref shRef, ref scratch);
                }
                else if (s.BrickSummary != null)
                {
                    if (sk == 1)
                        outcome = BuildUniformMaskedSubtreePruned(in s.SlotUniform[slotIdx], bx, by, (czBase + sub) * childSide,
                            s.ChildOctLevel - 2, s.Side, s.WordsPerRow, s.BrickSummary, s.BSide, ref shRef, ref scratch);
                    else
                        outcome = BuildOctreeShellPairNodePruned(body, s.SlotOffset[slotIdx], s.ChildOctLevel,
                            bx, by, (czBase + sub) * childSide, s.Side, s.WordsPerRow, s.BrickSummary, s.BSide, ref shRef, ref scratch);
                }
                else if (sk == 1)
                {
                    outcome = BuildUniformMaskedSubtree(in s.SlotUniform[slotIdx], bx, by, (czBase + sub) * childSide,
                        s.ChildOctLevel - 2, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }
                else
                {
                    outcome = BuildOctreeShellPairNode(body, s.SlotOffset[slotIdx], s.ChildOctLevel,
                        bx, by, (czBase + sub) * childSide, s.Side, s.WordsPerRow, ref shRef, ref scratch);
                }
                StoreTaskChild(ref tm, uTask, sub, in outcome);
            }

            CommitLaneTask(slab, ref tm, task, lane, nodeOff, valOff, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool ExecuteOctreeShellParallel(
        ReadOnlySpan<byte> body,
        int rootOffset,
        int levels,
        Tree64ShellConnectivity connectivity,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        if ((levels & 1) != 0)
            return ExecuteOctreeShellOddParallel(body, rootOffset, levels, connectivity, destination, out bytesWritten, out ownedResult, allocateOwned);

        bytesWritten = 0;
        ownedResult = null;

        const int occColCount = 16; // 16 disjoint 128B-aligned (cx, cy) columns for even levels >= 6!
        int taskCount = GetParallelTaskCount(levels);
        const int totalSlots = 64;
        int childOctLevel = levels - 2;
        int side = 1 << levels;
        int childSide = 1 << childOctLevel;
        int wordsPerRow = side >> 6;
        int totalWords = side * side * wordsPerRow;

        byte* slotKind = stackalloc byte[totalSlots];
        int* slotOffset = stackalloc int[totalSlots];
        T* slotUniform = stackalloc T[totalSlots];
        DecodeOctreeTopSlots(body, rootOffset, levels,
            new Span<byte>(slotKind, totalSlots),
            new Span<int>(slotOffset, totalSlots),
            new Span<T>(slotUniform, totalSlots));

        Tree64ParallelOccCache.Acquire(totalWords, out ulong[] rentedOcc, out ulong[] rentedShell, out bool rentedOccShell, out bool ownsOccHolder);
        try
        {
            Span<ulong> occ = rentedOcc.AsSpan(0, totalWords);
            Tree64ParallelFlag* flags = stackalloc Tree64ParallelFlag[occColCount];

            fixed (byte* bodyPtr = body)
            fixed (ulong* occPtr = occ)
            {
                var occState = new OctreeOccParallelState
                {
                    BodyPtr = bodyPtr,
                    BodyLength = body.Length,
                    OccPtr = occPtr,
                    Levels = levels,
                    Side = side,
                    WordsPerRow = wordsPerRow,
                    ChildOctLevel = levels - 2,
                    ChildSide = side >> 2,
                    SlotKind = slotKind,
                    SlotOffset = slotOffset,
                    Flags = flags
                };
                var occProfile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(occColCount, occProfile, &OctreeOccColumnWorker, null, (nint)(&occState));
#else
                nint occAddr = (nint)(&occState);
                VoxelWorkScheduler.Execute(occColCount, occProfile, col => OctreeOccColumnWorker(null, occAddr, col));
#endif
            }

            bool anySolid = false;
            for (int i = 0; i < occColCount; i++)
                if (flags[i].AnySolid != 0) { anySolid = true; break; }

            if (!anySolid)
            {
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            }

            Span<ulong> shell = rentedShell.AsSpan(0, totalWords);
            ulong* summaryBuf = stackalloc ulong[levels == 6 ? 64 : 1];
            ulong* brickSummary = levels == 6 ? summaryBuf : null;
            ErodeOccupancyAndSummarize(occ, shell, brickSummary, side, wordsPerRow, connectivity);

            Tree64ParallelTaskMeta* meta = stackalloc Tree64ParallelTaskMeta[taskCount];
            byte* uniformBuf = stackalloc byte[taskCount * UniformTaskStrideBytes];
            uint* taskNodeBase = stackalloc uint[taskCount];
            uint* taskValBase = stackalloc uint[taskCount];
            var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
            try
            {
                fixed (byte* bodyPtr = body)
                fixed (ulong* shPtr = shell)
                fixed (byte* dstPtr = destination)
                {
                    var shState = new OctreeShellParallelState
                    {
                        Fin = new ParallelFinalizeState
                        {
                            Meta = meta,
                            UniformBuf = uniformBuf,
                            TaskNodeBase = taskNodeBase,
                            TaskValBase = taskValBase,
                            DstPtr = allocateOwned ? null : dstPtr,
                            DstLength = allocateOwned ? 0 : destination.Length,
                            TaskCount = taskCount,
                            Levels = levels,
                            AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                        },
                        BodyPtr = bodyPtr,
                        BodyLength = body.Length,
                        ShellPtr = shPtr,
                        BrickSummary = brickSummary,
                        Side = side,
                        BSide = side >> 4,
                        WordsPerRow = wordsPerRow,
                        ChildOctLevel = childOctLevel,
                        ChildSide = childSide,
                        SlotKind = slotKind,
                        SlotOffset = slotOffset,
                        SlotUniform = slotUniform
                    };
                    var shProfile = GetParallelProfile(levels);
#if NET10_0_OR_GREATER
                    VoxelWorkScheduler.ExecuteTwoPhase(taskCount, shProfile,
                        &OctreeShellTaskWorker, &PrepareFinalizeTwoPhase, &FinalizeTwoPhaseLaneWorker, ctx, (nint)(&shState));
#else
                    VoxelWorkScheduler.ExecuteTwoPhase(taskCount, shProfile,
                        s_octreeShellPhase1, s_prepareFinalizeTwoPhase, s_finalizeTwoPhaseLane, ctx, (nint)(&shState));
#endif
                    bytesWritten = shState.Fin.BytesWritten;
                    ownedResult = ctx.OwnedResult;
                    return shState.Fin.ResultOk != 0;
                }
            }
            finally
            {
                ReleaseTwoPhaseContext(ctx, ownsCtx);
            }
        }
        finally
        {
            Tree64ParallelOccCache.Release(rentedOcc, rentedShell, rentedOccShell, ownsOccHolder);
        }
    }
}
