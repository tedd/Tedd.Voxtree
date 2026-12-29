using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace Tedd.Voxtree.Tests;

public sealed class Tree64PublicApiTests
{
    private struct SphereSampler : ITree64Sampler<ushort>, ITree64FastSampler<ushort>
    {
        public float CenterX, CenterY, CenterZ, Radius;
        public ushort InsideMaterial;
        public int MinLeafShift;

        public Tree64SubcubeClassification TryClassifySubcube(int x, int y, int z, int shift, out ushort uniformValue)
        {
            float half = (1 << shift) * 0.5f;
            float diag = half * MathF.Sqrt(3f);
            float dx = (x + half) - CenterX;
            float dy = (y + half) - CenterY;
            float dz = (z + half) - CenterZ;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

            if (dist - diag > Radius)
            {
                uniformValue = 0;
                return Tree64SubcubeClassification.Empty;
            }
            if (dist + diag <= Radius)
            {
                uniformValue = InsideMaterial;
                return Tree64SubcubeClassification.Uniform;
            }
            uniformValue = 0;
            return Tree64SubcubeClassification.Mixed;
        }

        public void ClassifyNode(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<ushort> slotValues)
        {
            subdivideMask = 0;
            leafMask = 0;

            int step = 1 << childShift;
            float half = step * 0.5f;
            float diag = half * MathF.Sqrt(3f);

            ulong rem = activeSlotsMask;
            while (rem != 0UL)
            {
                int b = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1UL;

                float cx = parentX + ((b >> 4) & 3) * step + half;
                float cy = parentY + ((b >> 2) & 3) * step + half;
                float cz = parentZ + (b & 3) * step + half;

                float dx = cx - CenterX, dy = cy - CenterY, dz = cz - CenterZ;
                float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

                if (dist - diag > Radius) continue;
                if (dist + diag <= Radius)
                {
                    leafMask |= 1UL << b;
                    slotValues[b] = InsideMaterial;
                    continue;
                }
                if (childShift <= MinLeafShift || childShift == 0)
                {
                    if (dist <= Radius)
                    {
                        leafMask |= 1UL << b;
                        slotValues[b] = InsideMaterial;
                    }
                    continue;
                }
                subdivideMask |= 1UL << b;
            }
        }

        public void ClassifyNodeCompact(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<ushort> compactedLeafValues)
        {
            subdivideMask = 0;
            leafMask = 0;

            int step = 1 << childShift;
            float half = step * 0.5f;
            float diag = half * MathF.Sqrt(3f);
            int outIdx = 0;

            ulong rem = activeSlotsMask;
            while (rem != 0UL)
            {
                int b = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1UL;

                float cx = parentX + ((b >> 4) & 3) * step + half;
                float cy = parentY + ((b >> 2) & 3) * step + half;
                float cz = parentZ + (b & 3) * step + half;

                float dx = cx - CenterX, dy = cy - CenterY, dz = cz - CenterZ;
                float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

                if (dist - diag > Radius) continue;
                if (dist + diag <= Radius)
                {
                    leafMask |= 1UL << b;
                    compactedLeafValues[outIdx++] = InsideMaterial;
                    continue;
                }
                if (childShift <= MinLeafShift || childShift == 0)
                {
                    if (dist <= Radius)
                    {
                        leafMask |= 1UL << b;
                        compactedLeafValues[outIdx++] = InsideMaterial;
                    }
                    continue;
                }
                subdivideMask |= 1UL << b;
            }
        }
    }

    private struct VaryingSurfaceSampler : ITree64Sampler<uint>, ITree64FastSampler<uint>
    {
        public int Side;

        public Tree64SubcubeClassification TryClassifySubcube(int x, int y, int z, int shift, out uint uniformValue)
        {
            int size = 1 << shift;
            if (y >= (Side * 3) / 4)
            {
                uniformValue = 0;
                return Tree64SubcubeClassification.Empty;
            }
            if (y + size <= Side / 4)
            {
                uniformValue = 77u;
                return Tree64SubcubeClassification.Uniform;
            }
            uniformValue = 0;
            return Tree64SubcubeClassification.Mixed;
        }

        public void ClassifyNode(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<uint> slotValues)
        {
            subdivideMask = 0;
            leafMask = 0;
            int step = 1 << childShift;
            ulong rem = activeSlotsMask;
            while (rem != 0UL)
            {
                int b = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                int x = parentX + ((b >> 4) & 3) * step;
                int y = parentY + ((b >> 2) & 3) * step;
                int z = parentZ + (b & 3) * step;

                if (childShift == 0)
                {
                    int h = (Side / 4) + ((x * 5 + z * 3) & ((Side / 2) - 1));
                    if (y < Side / 4) { leafMask |= 1UL << b; slotValues[b] = 77u; }
                    else if (y < h) { leafMask |= 1UL << b; slotValues[b] = (uint)(1 + ((x + y + z) & 31)); }
                }
                else
                {
                    if (y >= (Side * 3) / 4) continue;
                    if (y + step <= Side / 4) { leafMask |= 1UL << b; slotValues[b] = 77u; continue; }
                    subdivideMask |= 1UL << b;
                }
            }
        }

        public void ClassifyNodeCompact(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<uint> compactedLeafValues)
        {
            subdivideMask = 0;
            leafMask = 0;
            int step = 1 << childShift;
            int outIdx = 0;
            ulong rem = activeSlotsMask;
            while (rem != 0UL)
            {
                int b = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1UL;
                int x = parentX + ((b >> 4) & 3) * step;
                int y = parentY + ((b >> 2) & 3) * step;
                int z = parentZ + (b & 3) * step;

                if (childShift == 0)
                {
                    int h = (Side / 4) + ((x * 5 + z * 3) & ((Side / 2) - 1));
                    if (y < Side / 4) { leafMask |= 1UL << b; compactedLeafValues[outIdx++] = 77u; }
                    else if (y < h) { leafMask |= 1UL << b; compactedLeafValues[outIdx++] = (uint)(1 + ((x + y + z) & 31)); }
                }
                else
                {
                    if (y >= (Side * 3) / 4) continue;
                    if (y + step <= Side / 4) { leafMask |= 1UL << b; compactedLeafValues[outIdx++] = 77u; continue; }
                    subdivideMask |= 1UL << b;
                }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase1_TopDownParallelAndFastSamplersMatchSequentialExactly(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var sampler = new SphereSampler
        {
            CenterX = side * 0.5f,
            CenterY = side * 0.5f,
            CenterZ = side * 0.5f,
            Radius = MathF.Max(0.75f, side * 0.34f),
            InsideMaterial = 42,
            MinLeafShift = 0
        };

        var seq = new Tree64<ushort>(levels);
        var s1 = sampler;
        seq.BuildTopDown(ref s1);

        var par = new Tree64<ushort>(levels);
        par.BuildTopDownParallel(sampler);

        var parFactory = new Tree64<ushort>(levels);
        parFactory.BuildTopDownParallel(() => sampler);

        var fast = new Tree64<ushort>(levels);
        var s2 = sampler;
        fast.BuildTopDownFast(ref s2);

        var fastPar = new Tree64<ushort>(levels);
        fastPar.BuildTopDownFastParallel(sampler);

        var fastParFactory = new Tree64<ushort>(levels);
        fastParFactory.BuildTopDownFastParallel(() => sampler);

        var wordBuf = new uint[Tree64<ushort>.GetMaximumWordCount(levels)];
        Assert.True(Tree64<ushort>.TryBuildTopDownParallel(levels, sampler, wordBuf, out int parWords));
        var tryPar = Tree64<ushort>.FromEncodedWords(wordBuf.AsSpan(0, parWords));

        Assert.True(Tree64<ushort>.TryBuildTopDownFastParallel(levels, sampler, wordBuf, out int fastParWords));
        var tryFastPar = Tree64<ushort>.FromEncodedWords(wordBuf.AsSpan(0, fastParWords));

        var expected = new ushort[count];
        seq.CopyTo(expected);
        var actual = new ushort[count];

        foreach (var t in new[] { par, parFactory, fast, fastPar, fastParFactory, tryPar, tryFastPar })
        {
            Assert.True(t.AsSpan().IsWellFormed());
            t.CopyTo(actual);
            Assert.Equal(expected, actual);
        }

        // Verify empty and uniform collapse on fast/parallel samplers.
        var emptySampler = sampler with { Radius = -10f };
        var emptyTree = new Tree64<ushort>(levels);
        emptyTree.BuildTopDownFastParallel(emptySampler);
        Assert.Equal(Tree64StorageKind.Empty, emptyTree.AsSpan().StorageKind);

        var uniformSampler = sampler with { Radius = side * 4f };
        var uniformTree = new Tree64<ushort>(levels);
        uniformTree.BuildTopDownFastParallel(uniformSampler);
        Assert.Equal(Tree64StorageKind.Uniform, uniformTree.AsSpan().StorageKind);
        Assert.Equal((ushort)42, uniformTree.Get(0, 0, 0));

        // Verify uint non-generic wrapper + varying surface materials (tests internal leaf merge + collapse).
        if (levels >= 4)
        {
            var surf = new VaryingSurfaceSampler { Side = side };
            var uSeq = new Tree64(levels);
            var u1 = surf;
            uSeq.BuildTopDown(ref u1);

            var uPar = new Tree64(levels);
            uPar.BuildTopDownParallel(surf);

            var uFastPar = new Tree64(levels);
            uFastPar.BuildTopDownFastParallel(surf);

            var uExp = new uint[count];
            var uAct = new uint[count];
            uSeq.CopyTo(uExp);
            Assert.True(uPar.AsSpan().IsWellFormed());
            uPar.CopyTo(uAct);
            Assert.Equal(uExp, uAct);

            Assert.True(uFastPar.AsSpan().IsWellFormed());
            uFastPar.CopyTo(uAct);
            Assert.Equal(uExp, uAct);
        }
    }
}
