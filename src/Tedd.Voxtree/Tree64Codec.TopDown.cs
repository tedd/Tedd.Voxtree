using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

// 128-byte cache-line-padded per-subdivided-slot metadata for zero false sharing in BuildTopDownParallel (PAR-01).
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct Tree64TopDownTaskMeta
{
    [FieldOffset(0)] public Tree64Node Child;
    [FieldOffset(24)] public int NodeCount;
    [FieldOffset(28)] public int ValueCount;
    [FieldOffset(32)] public byte SlotBit;
    [FieldOffset(33)] public byte Kind;
    [FieldOffset(34)] public byte HasOverflowNodes;
    [FieldOffset(35)] public byte HasOverflowValues;
    [FieldOffset(36)] public byte Lane;
    [FieldOffset(37)] public byte LaneTaskIdx;
}

internal enum TopDownMidStatus : byte
{
    Done = 0,
    DestTooSmall = 1,
    Uniform = 2,
    Empty = 3,
    BigEndianFallback = 4
}

internal static partial class Tree64Codec<T> where T : unmanaged
{
    // -------------------------------------------------------------------------
    // Fast / Compact Top-Down Builder (ITree64FastSampler<T>)
    // -------------------------------------------------------------------------

    internal static byte[] BuildTopDownFastOwned<TSampler>(int levels, ref TSampler sampler)
        where TSampler : struct, ITree64FastSampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);

        var rootClass = sampler.TryClassifySubcube(0, 0, 0, levels, out T rootUniform);
        if (rootClass == Tree64SubcubeClassification.Empty)
            return BuildUniformOwned(default, levels);
        if (rootClass == Tree64SubcubeClassification.Uniform)
            return BuildUniformOwned(rootUniform, levels);

        if (levels == 0)
        {
            Span<T> single = stackalloc T[64];
            sampler.ClassifyNodeCompact(0, 0, 0, 0, 1UL, out _, out ulong lm, single);
            T v0 = (lm & 1UL) != 0UL ? single[0] : default;
            return BuildUniformOwned(v0, 0);
        }

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildSubtreeTopDownFast(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels), checkSubcube: false);
            return FinalizeOwned(ref scratch, levels, in root);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    internal static bool TryBuildTopDownFast<TSampler>(
        int levels,
        ref TSampler sampler,
        Span<byte> destination,
        out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        bytesWritten = 0;

        var rootClass = sampler.TryClassifySubcube(0, 0, 0, levels, out T rootUniform);
        if (rootClass == Tree64SubcubeClassification.Empty)
            return TryBuildUniform(default, levels, destination, out bytesWritten);
        if (rootClass == Tree64SubcubeClassification.Uniform)
            return TryBuildUniform(rootUniform, levels, destination, out bytesWritten);

        if (levels == 0)
        {
            Span<T> single = stackalloc T[64];
            sampler.ClassifyNodeCompact(0, 0, 0, 0, 1UL, out _, out ulong lm, single);
            T v0 = (lm & 1UL) != 0UL ? single[0] : default;
            return TryBuildUniform(v0, 0, destination, out bytesWritten);
        }

        var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
        try
        {
            var root = BuildSubtreeTopDownFast(
                ref sampler, ref scratch, 0, 0, 0,
                Tree64Codec.RootShift(levels), Tree64Codec.RootActiveMask(levels), checkSubcube: false);
            return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
        }
        finally
        {
            scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildLeafTopDownFast<TSampler>(
        ref TSampler sampler,
        ref TopDownScratch scratch,
        int baseX,
        int baseY,
        int baseZ,
        ulong activeMask,
        bool checkSubcube)
        where TSampler : struct, ITree64FastSampler<T>
    {
        if (checkSubcube)
        {
            var cls = sampler.TryClassifySubcube(baseX, baseY, baseZ, 2, out T uVal);
            if (cls == Tree64SubcubeClassification.Empty)
                return SubtreeOutcome.Empty;
            if (cls == Tree64SubcubeClassification.Uniform)
                return IsZero(in uVal) ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(uVal);
        }

        // Write compacted leaf values directly into scratch.Values with zero intermediate stackalloc or copy!
        int needed = scratch.ValueCount + 64;
        if (needed > scratch.ValueCapacity)
            scratch.EnsureValueCapacity(needed);
        int absStart = scratch.ValueStart + scratch.ValueCount;
        uint firstValIdx = (uint)scratch.ValueCount;
        Span<T> compactDst = scratch.Values.AsSpan(absStart, 64);

        sampler.ClassifyNodeCompact(baseX, baseY, baseZ, 0, activeMask, out _, out ulong leafMask, compactDst);
        leafMask &= activeMask;
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        int count = Tree64BitOps.PopCount(leafMask);
        ref T dstRef = ref MemoryMarshal.GetReference(compactDst);
        T firstVal = dstRef;
        bool hasZero = IsZero(in firstVal);
        bool allSame = !hasZero;

        nuint nCount = (nuint)(uint)count;
        for (nuint i = 1; i < nCount; i++)
        {
            T v = Unsafe.Add(ref dstRef, i);
            if (IsZero(in v))
            {
                hasZero = true;
                allSame = false;
            }
            else if (allSame && !AreEqual(in v, in firstVal))
            {
                allSame = false;
            }
        }

        if (!hasZero)
        {
            if (leafMask == activeMask && allSame)
                return SubtreeOutcome.Uniform(firstVal);

            scratch.ValueCount += count;
            return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
        }

        return CompactSanitizeLeafFast(ref dstRef, leafMask, activeMask, firstValIdx, ref scratch);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SubtreeOutcome CompactSanitizeLeafFast(
        ref T dstRef,
        ulong leafMask,
        ulong activeMask,
        uint firstValIdx,
        ref TopDownScratch scratch)
    {
        ulong rem = leafMask;
        nuint inIdx = 0;
        nuint outIdx = 0;
        T firstVal = default;
        bool allSame = true;

        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            T v = Unsafe.Add(ref dstRef, inIdx++);
            if (IsZero(in v))
            {
                leafMask &= ~(1UL << b);
            }
            else
            {
                if (outIdx == 0)
                    firstVal = v;
                else if (allSame && !AreEqual(in v, in firstVal))
                    allSame = false;
                Unsafe.Add(ref dstRef, outIdx++) = v;
            }
            rem &= rem - 1UL;
        }

        if (outIdx == 0)
            return SubtreeOutcome.Empty;
        if (leafMask == activeMask && allSame)
            return SubtreeOutcome.Uniform(firstVal);

        scratch.ValueCount += (int)outIdx;
        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, firstValIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildSubtreeTopDownFast<TSampler>(
        ref TSampler sampler,
        ref TopDownScratch scratch,
        int baseX,
        int baseY,
        int baseZ,
        int childShift,
        ulong activeMask,
        bool checkSubcube)
        where TSampler : struct, ITree64FastSampler<T>
    {
        if (childShift == 0)
            return BuildLeafTopDownFast(ref sampler, ref scratch, baseX, baseY, baseZ, activeMask, checkSubcube);

        if (checkSubcube)
        {
            var cls = sampler.TryClassifySubcube(baseX, baseY, baseZ, childShift + 2, out T uVal);
            if (cls == Tree64SubcubeClassification.Empty)
                return SubtreeOutcome.Empty;
            if (cls == Tree64SubcubeClassification.Uniform)
                return IsZero(in uVal) ? SubtreeOutcome.Empty : SubtreeOutcome.Uniform(uVal);
        }

        Span<T> origCompactVals = stackalloc T[64];
        sampler.ClassifyNodeCompact(baseX, baseY, baseZ, childShift, activeMask,
            out ulong subMask, out ulong origLeafMask, origCompactVals);

        subMask &= activeMask;
        origLeafMask &= activeMask & ~subMask;

        int origCount = SanitizeCompactValues(origCompactVals, ref origLeafMask);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> collapsedVals = stackalloc T[64];
        int readyChildCount = 0;
        int collapsedCount = 0;
        ulong collapsedMask = 0UL;

        if (subMask != 0UL)
        {
            ulong remainingSub = subMask;
            int step = 1 << childShift;
            int nextShift = childShift - 2;
            while (remainingSub != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(remainingSub);
                ulong bit = 1UL << b;
                remainingSub &= remainingSub - 1UL;

                int cx = baseX + ((b >> 4) & 3) * step;
                int cy = baseY + ((b >> 2) & 3) * step;
                int cz = baseZ + (b & 3) * step;

                var subOutcome = nextShift == 0
                    ? BuildLeafTopDownFast(ref sampler, ref scratch, cx, cy, cz, Tree64Codec.FullActiveMask, checkSubcube: true)
                    : BuildSubtreeTopDownFast(ref sampler, ref scratch, cx, cy, cz, nextShift, Tree64Codec.FullActiveMask, checkSubcube: true);

                if (subOutcome.Kind == SubtreeKind.Node)
                {
                    readyChildren[readyChildCount++] = subOutcome.Node;
                }
                else if (subOutcome.Kind == SubtreeKind.Uniform)
                {
                    subMask &= ~bit;
                    collapsedMask |= bit;
                    collapsedVals[collapsedCount++] = subOutcome.UniformValue;
                }
                else
                {
                    subMask &= ~bit;
                }
            }
        }

        return FinalizeCompactInternalNode(
            subMask, origLeafMask, origCompactVals.Slice(0, origCount),
            collapsedMask, collapsedVals.Slice(0, collapsedCount),
            activeMask, readyChildren.Slice(0, readyChildCount), ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SanitizeCompactValues(Span<T> values, ref ulong leafMask)
    {
        if (leafMask == 0UL) return 0;
        int count = Tree64BitOps.PopCount(leafMask);
        ref T r = ref MemoryMarshal.GetReference(values);
        bool anyZero = false;
        for (int i = 0; i < count; i++)
        {
            if (IsZero(in Unsafe.Add(ref r, (nuint)(uint)i)))
            {
                anyZero = true;
                break;
            }
        }
        if (!anyZero) return count;

        ulong rem = leafMask;
        int inIdx = 0, outIdx = 0;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            T v = Unsafe.Add(ref r, (nuint)(uint)inIdx++);
            if (IsZero(in v))
                leafMask &= ~(1UL << b);
            else
                Unsafe.Add(ref r, (nuint)(uint)outIdx++) = v;
            rem &= rem - 1UL;
        }
        return outIdx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome FinalizeCompactInternalNode(
        ulong subMask,
        ulong origLeafMask,
        ReadOnlySpan<T> origCompactVals,
        ulong collapsedMask,
        ReadOnlySpan<T> collapsedVals,
        ulong activeMask,
        ReadOnlySpan<Tree64Node> readyChildren,
        ref TopDownScratch scratch)
    {
        ulong finalLeafMask = origLeafMask | collapsedMask;
        int totalLeaves = origCompactVals.Length + collapsedVals.Length;

        if (subMask == 0UL)
        {
            if (finalLeafMask == 0UL)
                return SubtreeOutcome.Empty;

            if (finalLeafMask == activeMask)
            {
                T first = origCompactVals.Length > 0 ? origCompactVals[0] : collapsedVals[0];
                bool allSame = true;
                for (int i = 0; i < origCompactVals.Length; i++)
                {
                    if (!AreEqual(in origCompactVals[i], in first)) { allSame = false; break; }
                }
                if (allSame)
                {
                    for (int i = 0; i < collapsedVals.Length; i++)
                    {
                        if (!AreEqual(in collapsedVals[i], in first)) { allSame = false; break; }
                    }
                }
                if (allSame)
                    return SubtreeOutcome.Uniform(first);
            }
        }

        uint firstChildIdx = readyChildren.Length > 0
            ? scratch.AppendChildren(readyChildren)
            : 0u;

        uint firstValueIdx = 0u;
        if (totalLeaves > 0)
        {
            if (collapsedMask == 0UL)
            {
                firstValueIdx = scratch.AppendValues(origCompactVals);
            }
            else if (origLeafMask == 0UL)
            {
                firstValueIdx = scratch.AppendValues(collapsedVals);
            }
            else
            {
                ref T dst = ref scratch.ReserveValues(totalLeaves, out firstValueIdx);
                ref T oRef = ref MemoryMarshal.GetReference(origCompactVals);
                ref T cRef = ref MemoryMarshal.GetReference(collapsedVals);
                nuint oi = 0, ci = 0, outIdx = 0;
                ulong rem = finalLeafMask;
                while (rem != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rem);
                    ulong bit = 1UL << b;
                    Unsafe.Add(ref dst, outIdx++) = (origLeafMask & bit) != 0UL
                        ? Unsafe.Add(ref oRef, oi++)
                        : Unsafe.Add(ref cRef, ci++);
                    rem &= rem - 1UL;
                }
            }
        }

        return SubtreeOutcome.FromNode(new Tree64Node(subMask, finalLeafMask, firstChildIdx, firstValueIdx));
    }

    // -------------------------------------------------------------------------
    // Parallel Single-Barrier Two-Phase Top-Down Builder (ITree64Sampler & ITree64FastSampler)
    // Reuses per-worker L2-private packed Tree64WorkerSlab (zero 4K aliasing, zero second barrier).
    // -------------------------------------------------------------------------

    private abstract class TopDownTwoPhaseBox
    {
        public ParallelTwoPhaseContext Ctx = null!;
    }

    private sealed class TopDownSamplerBox<TSampler> : TopDownTwoPhaseBox where TSampler : struct
    {
        public bool InUse;
        public TSampler Sampler;
        public Func<TSampler>? Factory;
    }

    private static class TopDownSamplerBoxCache<TSampler> where TSampler : struct
    {
        [ThreadStatic]
        private static TopDownSamplerBox<TSampler>? t_box;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TopDownSamplerBox<TSampler> Acquire(
            ParallelTwoPhaseContext ctx, TSampler sampler, Func<TSampler>? factory, out bool ownsCached)
        {
            var box = t_box ??= new TopDownSamplerBox<TSampler>();
            if (!box.InUse)
            {
                box.InUse = true;
                box.Ctx = ctx;
                box.Sampler = sampler;
                box.Factory = factory;
                ownsCached = true;
                return box;
            }
            ownsCached = false;
            return new TopDownSamplerBox<TSampler>
            {
                Ctx = ctx,
                Sampler = sampler,
                Factory = factory
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Release(TopDownSamplerBox<TSampler> box, bool ownsCached)
        {
            box.Ctx = null!;
            box.Sampler = default;
            box.Factory = null;
            if (ownsCached)
                box.InUse = false;
        }
    }

    private unsafe struct TopDownTwoPhaseState
    {
        public Tree64TopDownTaskMeta* Meta;
        public byte* UniformBuf;
        public T* RootSlotValues;
        public uint* TaskNodeBase;
        public uint* TaskValBase;
        public byte* DstPtr;
        public int DstLength;
        public ulong RootLeafMaskOrig;
        public int TaskCount;
        public int Levels;
        public int RootStep;
        public int NextShift;
        public int ValuesOffset;
        public int BytesWritten;
        public byte AllocateOwned;
        public TopDownMidStatus MidStatus;
    }

#if !NET10_0_OR_GREATER
    private static readonly Func<object?, nint, int, bool> s_topDownMidPhase = PrepareFinalizeTopDownTwoPhase;
    private static readonly Action<object?, nint, int> s_topDownPhase2 = FinalizeTopDownTwoPhaseLaneWorker;

    private static class TopDownPhase1Delegate<TSampler> where TSampler : struct, ITree64Sampler<T>
    {
        public static readonly Action<object?, nint, int, int> Invoke = TopDownPhase1Worker<TSampler>;
    }

    private static class TopDownFastPhase1Delegate<TSampler> where TSampler : struct, ITree64FastSampler<T>
    {
        public static readonly Action<object?, nint, int, int> Invoke = TopDownFastPhase1Worker<TSampler>;
    }
#endif

    private static unsafe void TopDownPhase1Worker<TSampler>(object? boxObj, nint stateAddr, int lane, int taskIdx)
        where TSampler : struct, ITree64Sampler<T>
    {
        var box = (TopDownSamplerBox<TSampler>)boxObj!;
        var slab = AcquireLaneSlab(box.Ctx, lane);
        ref readonly var s = ref *(TopDownTwoPhaseState*)stateAddr;
        ref var tm = ref s.Meta[taskIdx];

        TSampler localSampler = box.Factory is not null ? box.Factory() : box.Sampler;
        int b = tm.SlotBit;
        int cx = ((b >> 4) & 3) * s.RootStep;
        int cy = ((b >> 2) & 3) * s.RootStep;
        int cz = (b & 3) * s.RootStep;

        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(
            slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            SubtreeOutcome outcome = s.NextShift == 0
                ? BuildLeafTopDown(ref localSampler, ref scratch, cx, cy, cz, Tree64Codec.FullActiveMask)
                : BuildSubtreeTopDown(ref localSampler, ref scratch, cx, cy, cz, s.NextShift, Tree64Codec.FullActiveMask);

            CommitTopDownLaneTask(slab, ref tm, s.UniformBuf + taskIdx * UniformSlotStrideBytes, taskIdx, lane, nodeOff, valOff, in outcome, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

    private static unsafe void TopDownFastPhase1Worker<TSampler>(object? boxObj, nint stateAddr, int lane, int taskIdx)
        where TSampler : struct, ITree64FastSampler<T>
    {
        var box = (TopDownSamplerBox<TSampler>)boxObj!;
        var slab = AcquireLaneSlab(box.Ctx, lane);
        ref readonly var s = ref *(TopDownTwoPhaseState*)stateAddr;
        ref var tm = ref s.Meta[taskIdx];

        TSampler localSampler = box.Factory is not null ? box.Factory() : box.Sampler;
        int b = tm.SlotBit;
        int cx = ((b >> 4) & 3) * s.RootStep;
        int cy = ((b >> 2) & 3) * s.RootStep;
        int cz = (b & 3) * s.RootStep;

        int nodeOff = slab.NodeCount;
        int valOff = slab.ValueCount;
        var scratch = new TopDownScratch(
            slab.Nodes, nodeOff, slab.Nodes.Length - nodeOff,
            slab.Values, valOff, slab.Values.Length - valOff);
        bool handedOff = false;
        try
        {
            SubtreeOutcome outcome = s.NextShift == 0
                ? BuildLeafTopDownFast(ref localSampler, ref scratch, cx, cy, cz, Tree64Codec.FullActiveMask, checkSubcube: true)
                : BuildSubtreeTopDownFast(ref localSampler, ref scratch, cx, cy, cz, s.NextShift, Tree64Codec.FullActiveMask, checkSubcube: true);

            CommitTopDownLaneTask(slab, ref tm, s.UniformBuf + taskIdx * UniformSlotStrideBytes, taskIdx, lane, nodeOff, valOff, in outcome, ref scratch);
            handedOff = true;
        }
        finally
        {
            if (!handedOff) scratch.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void CommitTopDownLaneTask(
        Tree64WorkerSlab slab,
        ref Tree64TopDownTaskMeta tm,
        byte* uniformSlotPtr,
        int taskIdx,
        int lane,
        int nodeOff,
        int valOff,
        in SubtreeOutcome outcome,
        ref TopDownScratch scratch)
    {
        tm.Kind = (byte)outcome.Kind;
        if (outcome.Kind == SubtreeKind.Node)
        {
            int nc = scratch.NodeCount;
            int vc = scratch.ValueCount;
            tm.Child = outcome.Node;
            tm.NodeCount = nc;
            tm.ValueCount = vc;
            tm.Lane = (byte)lane;

            if ((nc | vc) != 0)
            {
                int li = slab.TaskCount++;
                tm.LaneTaskIdx = (byte)li;
                slab.TaskIds[li] = (byte)taskIdx;
                slab.TaskNodeOffs[li] = nodeOff;
                slab.TaskValOffs[li] = valOff;

                if (scratch.OwnsNodes)
                {
                    slab.OverflowNodes[li] = scratch.Nodes;
                    slab.HasAnyOverflow = true;
                    tm.HasOverflowNodes = 1;
                }
                else
                {
                    tm.HasOverflowNodes = 0;
                    slab.NodeCount = nodeOff + nc;
                }

                if (scratch.OwnsValues)
                {
                    slab.OverflowValues[li] = scratch.Values;
                    slab.HasAnyOverflow = true;
                    tm.HasOverflowValues = 1;
                }
                else
                {
                    tm.HasOverflowValues = 0;
                    slab.ValueCount = valOff + vc;
                }
            }
            else
            {
                tm.HasOverflowNodes = 0;
                tm.HasOverflowValues = 0;
                scratch.Dispose();
            }
        }
        else
        {
            if (outcome.Kind == SubtreeKind.Uniform)
                Unsafe.WriteUnaligned(uniformSlotPtr, outcome.UniformValue);
            tm.NodeCount = 0;
            tm.ValueCount = 0;
            tm.HasOverflowNodes = 0;
            tm.HasOverflowValues = 0;
            scratch.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool PrepareFinalizeTopDownTwoPhase(object? boxObj, nint stateAddr, int maxLanes)
    {
        var ctx = ((TopDownTwoPhaseBox)boxObj!).Ctx;
        ctx.MaxLanes = maxLanes;
        ref var s = ref *(TopDownTwoPhaseState*)stateAddr;

        int levels = s.Levels;
        int taskCount = s.TaskCount;
        ulong activeMask = Tree64Codec.RootActiveMask(levels);
        Span<T> mergedSlotValues = stackalloc T[64];
        ulong rootLeafMask = s.RootLeafMaskOrig;
        {
            ulong rem = rootLeafMask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                mergedSlotValues[b] = s.RootSlotValues[b];
                rem &= rem - 1UL;
            }
        }

        Span<Tree64Node> rootChildren = stackalloc Tree64Node[64];
        ulong rootSubMask = 0UL;
        int rootChildCount = 0;

        for (int t = 0; t < taskCount; t++)
        {
            ref readonly var tm = ref s.Meta[t];
            ulong bit = 1UL << tm.SlotBit;
            SubtreeKind kind = (SubtreeKind)tm.Kind;
            if (kind == SubtreeKind.Node)
            {
                rootSubMask |= bit;
                rootChildCount++;
            }
            else if (kind == SubtreeKind.Uniform)
            {
                rootLeafMask |= bit;
                mergedSlotValues[tm.SlotBit] = Unsafe.ReadUnaligned<T>(s.UniformBuf + t * UniformSlotStrideBytes);
            }
        }

        Span<T> rootLeafValues = stackalloc T[64];
        int rootLeafCount = 0;
        {
            ulong rem = rootLeafMask;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rootLeafValues[rootLeafCount++] = mergedSlotValues[b];
                rem &= rem - 1UL;
            }
        }

        if (rootSubMask == 0UL)
        {
            if (rootLeafMask == 0UL)
            {
                s.MidStatus = TopDownMidStatus.Empty;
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
                    Unsafe.WriteUnaligned(s.UniformBuf, first);
                    s.MidStatus = TopDownMidStatus.Uniform;
                    return false;
                }
            }
        }

        int runningNodes = 1 + rootChildCount;
        int runningValues = rootLeafCount;
        int rcCursor = 0;
        int activeCount = 0;

        for (int t = 0; t < taskCount; t++)
        {
            ref readonly var tm = ref s.Meta[t];
            uint nb = (uint)runningNodes;
            uint vb = (uint)runningValues;
            s.TaskNodeBase[t] = nb;
            s.TaskValBase[t] = vb;

            if ((SubtreeKind)tm.Kind == SubtreeKind.Node)
            {
                Tree64Node child = tm.Child;
                uint fc = child.ChildMask != 0UL ? child.FirstChildIndex + nb : 0u;
                uint fv = child.LeafMask != 0UL ? child.FirstValueIndex + vb : 0u;
                rootChildren[rcCursor++] = new Tree64Node(child.ChildMask, child.LeafMask, fc, fv);
            }

            int nc = tm.NodeCount;
            int vc = tm.ValueCount;
            if ((nc | vc) != 0)
            {
                activeCount++;
                runningNodes += nc;
                runningValues += vc;
            }
        }

        int totalBytes = ComputeTreeByteLength(runningNodes, runningValues, out int valuesOffset);
        Span<byte> encoded;
        if (s.AllocateOwned != 0)
        {
#if NET10_0_OR_GREATER
            var owned = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            var owned = new byte[totalBytes];
#endif
            ctx.OwnedResult = owned;
            encoded = owned;
        }
        else
        {
            if (s.DstLength < totalBytes)
            {
                s.MidStatus = TopDownMidStatus.DestTooSmall;
                return false;
            }
            encoded = new Span<byte>(s.DstPtr, totalBytes);
        }

        Tree64Codec.WriteHeader(encoded, VoxelType<T>.SizeCode, levels, Tree64StorageKind.Tree,
            (uint)runningNodes, (uint)runningValues, (uint)valuesOffset);

        var rootNode = new Tree64Node(rootSubMask, rootLeafMask, rootChildCount > 0 ? 1u : 0u, 0u);
        Tree64Codec.WriteNodeUnchecked(encoded, 0, in rootNode);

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

            s.ValuesOffset = valuesOffset;
            s.BytesWritten = totalBytes;
            s.MidStatus = TopDownMidStatus.Done;
            return activeCount > 0;
        }

        for (int i = 0; i < rootChildCount; i++)
            Tree64Codec.WriteNodeUnchecked(encoded, 1 + i, in rootChildren[i]);
        for (int i = 0; i < rootLeafCount; i++)
            WriteValueUnchecked(encoded, valuesOffset, i, rootLeafValues[i]);
        s.ValuesOffset = valuesOffset;
        s.BytesWritten = totalBytes;
        s.MidStatus = TopDownMidStatus.BigEndianFallback;
        return false;
    }

    private static unsafe void FinalizeTopDownTwoPhaseLaneWorker(object? boxObj, nint stateAddr, int lane)
    {
        var ctx = ((TopDownTwoPhaseBox)boxObj!).Ctx;
        var slab = ctx.Lanes[lane];
        if (slab is null)
            return;
        int count = slab.TaskCount;
        if (count == 0)
            return;

        ref readonly var s = ref *(TopDownTwoPhaseState*)stateAddr;
#if NET10_0_OR_GREATER
        ref byte encRef = ref (ctx.OwnedResult is { } owned
            ? ref MemoryMarshal.GetArrayDataReference(owned)
            : ref Unsafe.AsRef<byte>(s.DstPtr));
#else
        ref byte encRef = ref (ctx.OwnedResult is { } owned
            ? ref MemoryMarshal.GetReference(owned.AsSpan())
            : ref Unsafe.AsRef<byte>(s.DstPtr));
#endif
        var taskIds = slab.TaskIds;
        var taskNodeOffs = slab.TaskNodeOffs;
        var taskValOffs = slab.TaskValOffs;
        var overflowNodes = slab.OverflowNodes;
        var overflowValues = slab.OverflowValues;
        var slabNodes = slab.Nodes;
        var slabValues = slab.Values;
        int valuesOffset = s.ValuesOffset;

        for (int i = 0; i < count; i++)
        {
            int task = taskIds[i];
            ref readonly var tm = ref s.Meta[task];
            int nc = tm.NodeCount;
            if (nc > 0)
            {
                uint nb = s.TaskNodeBase[task];
                uint vb = s.TaskValBase[task];
                Tree64Node[] srcArr = tm.HasOverflowNodes != 0 ? overflowNodes[i]! : slabNodes;
                int srcOff = tm.HasOverflowNodes != 0 ? 0 : taskNodeOffs[i];
#if NET10_0_OR_GREATER
                ref Tree64Node sRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(srcArr), (nuint)(uint)srcOff);
#else
                ref Tree64Node sRef = ref srcArr[srcOff];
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

            int vc = tm.ValueCount;
            if (vc > 0)
            {
                T[] srcArr = tm.HasOverflowValues != 0 ? overflowValues[i]! : slabValues;
                int srcOff = tm.HasOverflowValues != 0 ? 0 : taskValOffs[i];
                uint byteLen = (uint)(vc * ValueSize);
                nuint dstByteOff = (nuint)(uint)valuesOffset + (nuint)s.TaskValBase[task] * (nuint)(uint)ValueSize;
#if NET10_0_OR_GREATER
                ref byte srcByte = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(srcArr), (nuint)(uint)srcOff));
#else
                ref byte srcByte = ref Unsafe.As<T, byte>(ref srcArr[srcOff]);
#endif
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref encRef, dstByteOff), ref srcByte, byteLen);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe bool CompleteTopDownTwoPhaseOutcome(
        in TopDownTwoPhaseState state,
        ParallelTwoPhaseContext ctx,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
    {
        bytesWritten = 0;
        ownedResult = null;
        switch (state.MidStatus)
        {
            case TopDownMidStatus.Done:
                ownedResult = ctx.OwnedResult;
                bytesWritten = state.BytesWritten;
                return true;
            case TopDownMidStatus.DestTooSmall:
                return false;
            case TopDownMidStatus.Empty:
                if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); bytesWritten = ownedResult.Length; return true; }
                return TryBuildUniform(default, levels, destination, out bytesWritten);
            case TopDownMidStatus.Uniform:
            {
                T first = Unsafe.ReadUnaligned<T>(state.UniformBuf);
                if (allocateOwned) { ownedResult = BuildUniformOwned(first, levels); bytesWritten = ownedResult.Length; return true; }
                return TryBuildUniform(first, levels, destination, out bytesWritten);
            }
            default:
            {
                Span<byte> encoded = allocateOwned ? ctx.OwnedResult! : destination.Slice(0, state.BytesWritten);
                for (int t = 0; t < state.TaskCount; t++)
                {
                    ref readonly var tm = ref state.Meta[t];
                    if ((tm.NodeCount | tm.ValueCount) == 0) continue;
                    var slab = ctx.Lanes[tm.Lane]!;
                    int li = tm.LaneTaskIdx;
                    uint nb = state.TaskNodeBase[t];
                    uint vb = state.TaskValBase[t];
                    if (tm.NodeCount > 0)
                    {
                        Tree64Node[] srcArr = tm.HasOverflowNodes != 0 ? slab.OverflowNodes[li]! : slab.Nodes;
                        int srcOff = tm.HasOverflowNodes != 0 ? 0 : slab.TaskNodeOffs[li];
                        for (int i = 0; i < tm.NodeCount; i++)
                        {
                            Tree64Node n = srcArr[srcOff + i];
                            var adj = new Tree64Node(n.ChildMask, n.LeafMask,
                                n.ChildMask != 0UL ? n.FirstChildIndex + nb : 0u,
                                n.LeafMask != 0UL ? n.FirstValueIndex + vb : 0u);
                            Tree64Codec.WriteNodeUnchecked(encoded, (int)nb + i, in adj);
                        }
                    }
                    if (tm.ValueCount > 0)
                    {
                        T[] srcArr = tm.HasOverflowValues != 0 ? slab.OverflowValues[li]! : slab.Values;
                        int srcOff = tm.HasOverflowValues != 0 ? 0 : slab.TaskValOffs[li];
                        for (int i = 0; i < tm.ValueCount; i++)
                            WriteValueUnchecked(encoded, state.ValuesOffset, (int)vb + i, srcArr[srcOff + i]);
                    }
                }
                ownedResult = ctx.OwnedResult;
                bytesWritten = state.BytesWritten;
                return true;
            }
        }
    }

    internal static unsafe byte[] BuildTopDownParallelOwned<TSampler>(
        int levels, TSampler sampler, Func<TSampler>? factory)
        where TSampler : struct, ITree64Sampler<T>
    {
        TryBuildTopDownParallelCore(levels, sampler, factory, Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true);
        return owned!;
    }

    internal static unsafe bool TryBuildTopDownParallel<TSampler>(
        int levels, TSampler sampler, Func<TSampler>? factory, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64Sampler<T> =>
        TryBuildTopDownParallelCore(levels, sampler, factory, destination, out bytesWritten, out _, allocateOwned: false);

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool TryBuildTopDownParallelCore<TSampler>(
        int levels,
        TSampler sampler,
        Func<TSampler>? factory,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
        where TSampler : struct, ITree64Sampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        bytesWritten = 0;
        ownedResult = null;

        int rootShift = Tree64Codec.RootShift(levels);
        if (levels < 5 || rootShift == 0 ||
            VoxelWorkScheduler.ComputeTargetConcurrency((levels & 1) == 0 ? 64 : 8, VoxelWorkProfile.ComputeHeavy) <= 1)
        {
            TSampler local = factory is not null ? factory() : sampler;
            if (allocateOwned)
            {
                ownedResult = BuildTopDownOwned(levels, ref local);
                bytesWritten = ownedResult.Length;
                return true;
            }
            return TryBuildTopDown(levels, ref local, destination, out bytesWritten);
        }

        // Classify root on caller thread so we dispatch ONLY actively subdivided root slots!
        TSampler rootSampler = factory is not null ? factory() : sampler;
        ulong activeMask = Tree64Codec.RootActiveMask(levels);
        Span<T> rootSlotValues = stackalloc T[64];
        rootSampler.ClassifyNode(0, 0, 0, rootShift, activeMask, out ulong rootSubMask, out ulong rootLeafMask, rootSlotValues);

        rootSubMask &= activeMask;
        rootLeafMask &= activeMask & ~rootSubMask;
        {
            ulong chk = rootLeafMask;
            while (chk != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(chk);
                if (IsZero(in rootSlotValues[b]))
                    rootLeafMask &= ~(1UL << b);
                chk &= chk - 1UL;
            }
        }

        int subCount = Tree64BitOps.PopCount(rootSubMask);
        if (subCount < 2 || VoxelWorkScheduler.ComputeTargetConcurrency(subCount, VoxelWorkProfile.ComputeHeavy) <= 1)
        {
            var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
            try
            {
                Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
                int readyCount = 0;
                int step = 1 << rootShift;
                int nextShift = rootShift - 2;
                ulong rem = rootSubMask;
                while (rem != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rem);
                    ulong bit = 1UL << b;
                    rem &= rem - 1UL;
                    var sub = nextShift == 0
                        ? BuildLeafTopDown(ref rootSampler, ref scratch, ((b >> 4) & 3) * step, ((b >> 2) & 3) * step, (b & 3) * step, Tree64Codec.FullActiveMask)
                        : BuildSubtreeTopDown(ref rootSampler, ref scratch, ((b >> 4) & 3) * step, ((b >> 2) & 3) * step, (b & 3) * step, nextShift, Tree64Codec.FullActiveMask);
                    if (sub.Kind == SubtreeKind.Node) readyChildren[readyCount++] = sub.Node;
                    else if (sub.Kind == SubtreeKind.Uniform) { rootSubMask &= ~bit; rootLeafMask |= bit; rootSlotValues[b] = sub.UniformValue; }
                    else rootSubMask &= ~bit;
                }
                var rootOutcome = FinalizeInternalNode(rootSubMask, rootLeafMask, activeMask,
                    readyChildren.Slice(0, readyCount), rootSlotValues, ref scratch);
                if (allocateOwned)
                {
                    ownedResult = FinalizeOwned(ref scratch, levels, in rootOutcome);
                    bytesWritten = ownedResult.Length;
                    return true;
                }
                return FinalizeTry(ref scratch, levels, in rootOutcome, destination, out bytesWritten);
            }
            finally
            {
                scratch.Dispose();
            }
        }

        Tree64TopDownTaskMeta* metaPtr = stackalloc Tree64TopDownTaskMeta[64];
        byte* uniformBuf = stackalloc byte[64 * UniformSlotStrideBytes];
        uint* taskNodeBase = stackalloc uint[64];
        uint* taskValBase = stackalloc uint[64];
        {
            ulong rem = rootSubMask;
            int idx = 0;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                metaPtr[idx] = default;
                metaPtr[idx].SlotBit = (byte)b;
                idx++;
            }
        }

        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        var box = TopDownSamplerBoxCache<TSampler>.Acquire(ctx, sampler, factory, out bool ownsBox);
        try
        {
            TopDownTwoPhaseState state;
            fixed (T* rootValPtr = rootSlotValues)
            fixed (byte* dstPtr = destination)
            {
                state = new TopDownTwoPhaseState
                {
                    Meta = metaPtr,
                    UniformBuf = uniformBuf,
                    RootSlotValues = rootValPtr,
                    TaskNodeBase = taskNodeBase,
                    TaskValBase = taskValBase,
                    DstPtr = allocateOwned ? null : dstPtr,
                    DstLength = allocateOwned ? 0 : destination.Length,
                    RootLeafMaskOrig = rootLeafMask,
                    TaskCount = subCount,
                    Levels = levels,
                    RootStep = 1 << rootShift,
                    NextShift = rootShift - 2,
                    AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.ExecuteTwoPhase(subCount, VoxelWorkProfile.ComputeHeavy,
                    &TopDownPhase1Worker<TSampler>, &PrepareFinalizeTopDownTwoPhase, &FinalizeTopDownTwoPhaseLaneWorker,
                    box, (nint)(&state));
#else
                VoxelWorkScheduler.ExecuteTwoPhase(subCount, VoxelWorkProfile.ComputeHeavy,
                    TopDownPhase1Delegate<TSampler>.Invoke, s_topDownMidPhase, s_topDownPhase2,
                    box, (nint)(&state));
#endif
            }
            return CompleteTopDownTwoPhaseOutcome(in state, ctx, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
        }
        finally
        {
            TopDownSamplerBoxCache<TSampler>.Release(box, ownsBox);
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }

    internal static unsafe byte[] BuildTopDownFastParallelOwned<TSampler>(
        int levels, TSampler sampler, Func<TSampler>? factory)
        where TSampler : struct, ITree64FastSampler<T>
    {
        TryBuildTopDownFastParallelCore(levels, sampler, factory, Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true);
        return owned!;
    }

    internal static unsafe bool TryBuildTopDownFastParallel<TSampler>(
        int levels, TSampler sampler, Func<TSampler>? factory, Span<byte> destination, out int bytesWritten)
        where TSampler : struct, ITree64FastSampler<T> =>
        TryBuildTopDownFastParallelCore(levels, sampler, factory, destination, out bytesWritten, out _, allocateOwned: false);

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool TryBuildTopDownFastParallelCore<TSampler>(
        int levels,
        TSampler sampler,
        Func<TSampler>? factory,
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedResult,
        bool allocateOwned)
        where TSampler : struct, ITree64FastSampler<T>
    {
        VoxelType<T>.Validate();
        Tree64Codec.ValidateLevels(levels);
        bytesWritten = 0;
        ownedResult = null;

        TSampler rootSampler = factory is not null ? factory() : sampler;
        var rootClass = rootSampler.TryClassifySubcube(0, 0, 0, levels, out T rootUniform);
        if (rootClass == Tree64SubcubeClassification.Empty)
        {
            if (allocateOwned) { ownedResult = BuildUniformOwned(default, levels); bytesWritten = ownedResult.Length; return true; }
            return TryBuildUniform(default, levels, destination, out bytesWritten);
        }
        if (rootClass == Tree64SubcubeClassification.Uniform)
        {
            if (allocateOwned) { ownedResult = BuildUniformOwned(rootUniform, levels); bytesWritten = ownedResult.Length; return true; }
            return TryBuildUniform(rootUniform, levels, destination, out bytesWritten);
        }

        int rootShift = Tree64Codec.RootShift(levels);
        if (levels < 5 || rootShift == 0 ||
            VoxelWorkScheduler.ComputeTargetConcurrency((levels & 1) == 0 ? 64 : 8, VoxelWorkProfile.ComputeHeavy) <= 1)
        {
            if (allocateOwned)
            {
                ownedResult = BuildTopDownFastOwned(levels, ref rootSampler);
                bytesWritten = ownedResult.Length;
                return true;
            }
            return TryBuildTopDownFast(levels, ref rootSampler, destination, out bytesWritten);
        }

        ulong activeMask = Tree64Codec.RootActiveMask(levels);
        Span<T> rootCompactVals = stackalloc T[64];
        rootSampler.ClassifyNodeCompact(0, 0, 0, rootShift, activeMask, out ulong rootSubMask, out ulong rootLeafMask, rootCompactVals);

        rootSubMask &= activeMask;
        rootLeafMask &= activeMask & ~rootSubMask;
        int origLeafCount = SanitizeCompactValues(rootCompactVals, ref rootLeafMask);

        Span<T> rootSlotValues = stackalloc T[64];
        {
            ulong rem = rootLeafMask;
            int idx = 0;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rootSlotValues[b] = rootCompactVals[idx++];
                rem &= rem - 1UL;
            }
        }

        int subCount = Tree64BitOps.PopCount(rootSubMask);
        if (subCount < 2 || VoxelWorkScheduler.ComputeTargetConcurrency(subCount, VoxelWorkProfile.ComputeHeavy) <= 1)
        {
            var scratch = new TopDownScratch(InitialNodeCapacity(levels), InitialValueCapacity(levels));
            try
            {
                Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
                Span<T> collapsedVals = stackalloc T[64];
                int readyCount = 0, collapsedCount = 0;
                ulong collapsedMask = 0UL;
                int step = 1 << rootShift;
                int nextShift = rootShift - 2;
                ulong rem = rootSubMask;
                while (rem != 0UL)
                {
                    int b = Tree64BitOps.TrailingZeroCount(rem);
                    ulong bit = 1UL << b;
                    rem &= rem - 1UL;
                    var sub = nextShift == 0
                        ? BuildLeafTopDownFast(ref rootSampler, ref scratch, ((b >> 4) & 3) * step, ((b >> 2) & 3) * step, (b & 3) * step, Tree64Codec.FullActiveMask, checkSubcube: true)
                        : BuildSubtreeTopDownFast(ref rootSampler, ref scratch, ((b >> 4) & 3) * step, ((b >> 2) & 3) * step, (b & 3) * step, nextShift, Tree64Codec.FullActiveMask, checkSubcube: true);
                    if (sub.Kind == SubtreeKind.Node) readyChildren[readyCount++] = sub.Node;
                    else if (sub.Kind == SubtreeKind.Uniform) { rootSubMask &= ~bit; collapsedMask |= bit; collapsedVals[collapsedCount++] = sub.UniformValue; }
                    else rootSubMask &= ~bit;
                }
                var rootOutcome = FinalizeCompactInternalNode(
                    rootSubMask, rootLeafMask, rootCompactVals.Slice(0, origLeafCount),
                    collapsedMask, collapsedVals.Slice(0, collapsedCount),
                    activeMask, readyChildren.Slice(0, readyCount), ref scratch);
                if (allocateOwned)
                {
                    ownedResult = FinalizeOwned(ref scratch, levels, in rootOutcome);
                    bytesWritten = ownedResult.Length;
                    return true;
                }
                return FinalizeTry(ref scratch, levels, in rootOutcome, destination, out bytesWritten);
            }
            finally
            {
                scratch.Dispose();
            }
        }

        Tree64TopDownTaskMeta* metaPtr = stackalloc Tree64TopDownTaskMeta[64];
        byte* uniformBuf = stackalloc byte[64 * UniformSlotStrideBytes];
        uint* taskNodeBase = stackalloc uint[64];
        uint* taskValBase = stackalloc uint[64];
        {
            ulong rem = rootSubMask;
            int idx = 0;
            while (rem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                metaPtr[idx] = default;
                metaPtr[idx].SlotBit = (byte)b;
                idx++;
            }
        }

        var ctx = AcquireTwoPhaseContext(levels, out bool ownsCtx);
        var box = TopDownSamplerBoxCache<TSampler>.Acquire(ctx, sampler, factory, out bool ownsBox);
        try
        {
            TopDownTwoPhaseState state;
            fixed (T* rootValPtr = rootSlotValues)
            fixed (byte* dstPtr = destination)
            {
                state = new TopDownTwoPhaseState
                {
                    Meta = metaPtr,
                    UniformBuf = uniformBuf,
                    RootSlotValues = rootValPtr,
                    TaskNodeBase = taskNodeBase,
                    TaskValBase = taskValBase,
                    DstPtr = allocateOwned ? null : dstPtr,
                    DstLength = allocateOwned ? 0 : destination.Length,
                    RootLeafMaskOrig = rootLeafMask,
                    TaskCount = subCount,
                    Levels = levels,
                    RootStep = 1 << rootShift,
                    NextShift = rootShift - 2,
                    AllocateOwned = allocateOwned ? (byte)1 : (byte)0
                };
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.ExecuteTwoPhase(subCount, VoxelWorkProfile.ComputeHeavy,
                    &TopDownFastPhase1Worker<TSampler>, &PrepareFinalizeTopDownTwoPhase, &FinalizeTopDownTwoPhaseLaneWorker,
                    box, (nint)(&state));
#else
                VoxelWorkScheduler.ExecuteTwoPhase(subCount, VoxelWorkProfile.ComputeHeavy,
                    TopDownFastPhase1Delegate<TSampler>.Invoke, s_topDownMidPhase, s_topDownPhase2,
                    box, (nint)(&state));
#endif
            }
            return CompleteTopDownTwoPhaseOutcome(in state, ctx, levels, destination, out bytesWritten, out ownedResult, allocateOwned);
        }
        finally
        {
            TopDownSamplerBoxCache<TSampler>.Release(box, ownsBox);
            ReleaseTwoPhaseContext(ctx, ownsCtx);
        }
    }
}
