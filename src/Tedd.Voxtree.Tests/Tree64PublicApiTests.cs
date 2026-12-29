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

    private static uint[] CreateRichTerrain(int levels)
    {
        int side = 1 << levels;
        var dense = new uint[side * side * side];
        for (int x = 0; x < side; x++)
        for (int z = 0; z < side; z++)
        {
            int h = Math.Min(side - 2, Math.Max(2, (side / 2) + ((x * 5 + z * 3) % Math.Max(4, side / 4)) - (side / 8)));
            for (int y = 0; y < h; y++)
                dense[(x * side + y) * side + z] = y == h - 1 ? 2u : (uint)(10 + ((x * 3 + y * 7 + z * 11) & 15));
        }
        if (side >= 16)
        {
            int c0 = side / 4, c1 = c0 + Math.Max(4, side / 4);
            for (int x = c0; x < c1; x++)
            for (int y = 2; y < Math.Min(side - 4, 2 + (c1 - c0)); y++)
            for (int z = c0; z < c1; z++)
                dense[(x * side + y) * side + z] = 0u;
        }
        return dense;
    }

    [Fact]
    public void Phase2_GetBatchCopyRegionAndRaycastBatchMatchScalarAcrossAllStorageKinds()
    {
        const int levels = 6;
        const int side = 1 << levels;
        var dense = CreateRichTerrain(levels);
        var tree = new Tree64(levels, dense);
        var emptyTree = new Tree64(levels, 0u);
        var uniformTree = new Tree64(levels, 99u);

        // 1. GetBatch: both coherent & random coordinates + LOD levels + out-of-range rejection.
        const int qCount = 513;
        var xs = new int[qCount];
        var ys = new int[qCount];
        var zs = new int[qCount];
        var rng = new Random(2026);
        for (int i = 0; i < qCount; i++)
        {
            xs[i] = rng.Next(side);
            ys[i] = rng.Next(side);
            zs[i] = rng.Next(side);
        }

        var gotVals = new uint[qCount];
        var gotLods = new int[qCount];
        tree.GetBatch(xs, ys, zs, gotVals, gotLods);
        for (int i = 0; i < qCount; i++)
        {
            uint expVal = tree.Get(xs[i], ys[i], zs[i], out int expLod);
            Assert.Equal(expVal, gotVals[i]);
            Assert.Equal(expLod, gotLods[i]);
        }

        // Coherent scan (shares 4x4x4 bricks and coarse blocks)
        var cxs = new int[512];
        var cys = new int[512];
        var czs = new int[512];
        int ci = 0;
        for (int x = 10; x < 18; x++)
        for (int y = 24; y < 32; y++)
        for (int z = 12; z < 20; z++)
        {
            cxs[ci] = x; cys[ci] = y; czs[ci] = z; ci++;
        }
        var cVals = new uint[512];
        var cLods = new int[512];
        tree.AsSpan().GetBatch(cxs, cys, czs, cVals, cLods);
        for (int i = 0; i < 512; i++)
        {
            uint expVal = tree.Get(cxs[i], cys[i], czs[i], out int expLod);
            Assert.Equal(expVal, cVals[i]);
            Assert.Equal(expLod, cLods[i]);
        }

        // Empty & Uniform fast paths
        emptyTree.GetBatch(cxs, cys, czs, cVals, cLods);
        Assert.All(cVals, v => Assert.Equal(0u, v));
        Assert.All(cLods, l => Assert.Equal(levels, l));

        uniformTree.GetBatch(cxs, cys, czs, cVals, cLods);
        Assert.All(cVals, v => Assert.Equal(99u, v));
        Assert.All(cLods, l => Assert.Equal(levels, l));

        xs[17] = side;
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.GetBatch(xs, ys, zs, gotVals));

        // 2. CopyRegion: arbitrary unaligned sub-box spanning multiple 4x4x4 & 16x16x16 boundaries.
        const int minX = 13, minY = 19, minZ = 7, sizeX = 19, sizeY = 23, sizeZ = 17;
        var region = new uint[sizeX * sizeY * sizeZ];
        tree.CopyRegion(minX, minY, minZ, sizeX, sizeY, sizeZ, region);
        for (int dx = 0; dx < sizeX; dx++)
        for (int dy = 0; dy < sizeY; dy++)
        for (int dz = 0; dz < sizeZ; dz++)
        {
            uint expected = dense[((minX + dx) * side + (minY + dy)) * side + (minZ + dz)];
            Assert.Equal(expected, region[(dx * sizeY + dy) * sizeZ + dz]);
        }

        // CopyRegion on Empty & Uniform & Dense
        emptyTree.CopyRegion(minX, minY, minZ, sizeX, sizeY, sizeZ, region);
        Assert.All(region, v => Assert.Equal(0u, v));
        uniformTree.CopyRegion(minX, minY, minZ, sizeX, sizeY, sizeZ, region);
        Assert.All(region, v => Assert.Equal(99u, v));

        // 3. RaycastBatch (AoS and SoA) across 300 mixed hitting, missing, axis-parallel, and negative rays!
        const int rCount = 300;
        var origins = new Vector3[rCount];
        var dirs = new Vector3[rCount];
        var ox = new float[rCount]; var oy = new float[rCount]; var oz = new float[rCount];
        var rdx = new float[rCount]; var rdy = new float[rCount]; var rdz = new float[rCount];

        for (int i = 0; i < rCount; i++)
        {
            var o = new Vector3(
                (float)(rng.NextDouble() * 96.0 - 16.0),
                (float)(rng.NextDouble() * 96.0 - 16.0),
                (float)(rng.NextDouble() * 96.0 - 16.0));
            Vector3 d;
            if (i % 15 == 0) d = new Vector3(1f, 0f, 0f);
            else if (i % 15 == 1) d = new Vector3(0f, -1f, 0f);
            else if (i % 15 == 2) d = new Vector3(0f, 0f, 1f);
            else if ((i & 1) == 0)
            {
                d = Vector3.Normalize(new Vector3(32f, 20f, 32f) - o + new Vector3(
                    (float)(rng.NextDouble() * 40.0 - 20.0),
                    (float)(rng.NextDouble() * 40.0 - 20.0),
                    (float)(rng.NextDouble() * 40.0 - 20.0)));
            }
            else
            {
                // Intentionally miss box on many rays to exercise AVX2 AABB culling!
                d = Vector3.Normalize(new Vector3(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0)));
            }
            origins[i] = o; dirs[i] = d;
            ox[i] = o.X; oy[i] = o.Y; oz[i] = o.Z;
            rdx[i] = d.X; rdy[i] = d.Y; rdz[i] = d.Z;
        }

        var aosHits = new Tree64RayHit<uint>[rCount];
        var aosMask = new bool[rCount];
        int aosCount = tree.RaycastBatch(origins, dirs, 250f, aosHits, aosMask);

        var soaHits = new Tree64RayHit<uint>[rCount];
        var soaMask = new bool[rCount];
        int soaCount = tree.RaycastBatch(ox, oy, oz, rdx, rdy, rdz, 250f, soaHits, soaMask);

        int scalarCount = 0;
        for (int i = 0; i < rCount; i++)
        {
            bool ok = tree.Raycast(origins[i], dirs[i], 250f, out var sHit);
            if (ok) scalarCount++;
            Assert.Equal(ok, aosMask[i]);
            Assert.Equal(ok, soaMask[i]);
            if (ok)
            {
                Assert.Equal(sHit.Value, aosHits[i].Value);
                Assert.Equal(sHit.Distance, aosHits[i].Distance);
                Assert.Equal(sHit.X, aosHits[i].X);
                Assert.Equal(sHit.Y, aosHits[i].Y);
                Assert.Equal(sHit.Z, aosHits[i].Z);

                Assert.Equal(sHit.Value, soaHits[i].Value);
                Assert.Equal(sHit.Distance, soaHits[i].Distance);
                Assert.Equal(sHit.X, soaHits[i].X);
                Assert.Equal(sHit.Y, soaHits[i].Y);
                Assert.Equal(sHit.Z, soaHits[i].Z);
            }
        }
        Assert.Equal(scalarCount, aosCount);
        Assert.Equal(scalarCount, soaCount);
        Assert.True(scalarCount > 50 && scalarCount < rCount - 20);
    }

    [Fact]
    public void Phase3_BuildOptionsScratchConvertBatchAndTryToOctreeWorkAndAllocateZeroSteadyState()
    {
        const int levels = 6;
        const int side = 1 << levels;
        int count = side * side * side;
        var dense = CreateRichTerrain(levels);
        var octV1 = new Octree(levels, dense);
        var octV2 = new Octree<uint>(levels, dense);

        // 1. Single-threaded Tree64BuildOptions + reusable Tree64ConverterScratch<uint>
        using var scratch = new Tree64ConverterScratch<uint>(levels);
        var buf = new byte[Tree64.GetMaximumSize(levels)];

        Assert.True(Tree64FullConverter.TryConvert(octV1, buf, out int len1, scratch, Tree64BuildOptions.SingleThreaded));
        var t1 = Tree64.FromEncoded(buf.AsSpan(0, len1));
        var unpacked = new uint[count];
        t1.CopyTo(unpacked, DenseVoxelLayout.Linear, Tree64BuildOptions.SingleThreaded);
        Assert.Equal(dense, unpacked);

        // Warmed scratch reuse should allocate 0 bytes!
        Assert.True(Tree64FullConverter.TryConvert(octV2, buf, out int len2, scratch, Tree64BuildOptions.SingleThreaded));
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(Tree64FullConverter.TryConvert(octV2, buf, out int len2b, scratch, Tree64BuildOptions.SingleThreaded));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(len2, len2b);
        Assert.Equal(0L, allocAfter - allocBefore);

        // Shell with scratch
        Assert.True(Tree64ShellConverter.TryConvert(octV1, buf, out int shellLen, scratch, Tree64BuildOptions.SingleThreaded));
        var tShell = Tree64.FromEncoded(buf.AsSpan(0, shellLen));
        Assert.True(tShell.AsSpan().IsWellFormed());
        Assert.Equal(0u, tShell.Get(10, 5, 10)); // occluded interior culled

        // 2. ConvertBatch (Full & Shell, Octree v1 & Octree<T> v2)
        var chunksV1 = new Octree[8];
        var chunksV2 = new Octree<uint>[8];
        for (int i = 0; i < 8; i++)
        {
            chunksV1[i] = octV1;
            chunksV2[i] = octV2;
        }
        var batchFullV1 = Tree64FullConverter.ConvertBatch(chunksV1);
        var batchFullV2 = Tree64FullConverter.ConvertBatch<uint>(chunksV2);
        var batchShellV1 = Tree64ShellConverter.ConvertBatch(chunksV1);
        var batchShellV2 = Tree64ShellConverter.ConvertBatch<uint>(chunksV2);

        for (int i = 0; i < 8; i++)
        {
            Assert.True(batchFullV1[i].AsSpan().IsWellFormed());
            batchFullV1[i].CopyTo(unpacked);
            Assert.Equal(dense, unpacked);

            Assert.True(batchFullV2[i].AsSpan().IsWellFormed());
            batchFullV2[i].CopyTo(unpacked);
            Assert.Equal(dense, unpacked);

            Assert.True(batchShellV1[i].AsSpan().IsWellFormed());
            Assert.True(batchShellV2[i].AsSpan().IsWellFormed());
        }

        // 3. TryToOctree (zero-allocation direct Span<byte> + undersized rejection!)
        var expectedOct = t1.ToOctree();
        var octBuf = new byte[3 + count * sizeof(uint)];
        Assert.True(t1.TryToOctree(octBuf, out int octWritten));
        Assert.Equal(expectedOct.Data.ToArray(), octBuf.AsSpan(0, octWritten).ToArray());

        // Single-threaded TryToOctree allocates 0 bytes when buffer >= denseLength!
        Assert.True(t1.TryToOctree(octBuf, out int octWrittenSeq, Tree64BuildOptions.SingleThreaded));
        long octAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(t1.TryToOctree(octBuf, out int octWrittenSeq2, Tree64BuildOptions.SingleThreaded));
        long octAllocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(octWrittenSeq, octWrittenSeq2);
        Assert.Equal(0L, octAllocAfter - octAllocBefore);

        // Exact tight buffer and undersized rejection (must not corrupt sentinel)
        var exactBuf = new byte[octWritten];
        Assert.True(t1.AsSpan().TryToOctree(exactBuf, out int exactWritten));
        Assert.Equal(octWritten, exactWritten);
        Assert.Equal(expectedOct.Data.ToArray(), exactBuf);

        var tinyBuf = new byte[octWritten - 1];
        tinyBuf.AsSpan().Fill(0xAB);
        Assert.False(t1.TryToOctree(tinyBuf, out int failWritten));
        Assert.Equal(0, failWritten);
        Assert.All(tinyBuf, b => Assert.Equal((byte)0xAB, b));
    }

    [Fact]
    public void Phase4_TrustedAndZeroCopyWrappersValidateHeaderAndEliminateCopies()
    {
        const int levels = 6;
        var dense = CreateRichTerrain(levels);
        var tree = new Tree64(levels, dense);
        byte[] raw = tree.Data.ToArray();

        // 1. Tree64Span.CreateTrusted / TryCreateTrusted
        var span = Tree64Span.CreateTrusted(raw);
        Assert.True(span.IsValid);
        Assert.True(span.IsWellFormed());
        Assert.Equal(tree.Get(10, 10, 10), span.Get(10, 10, 10));

        Assert.True(Tree64Span.TryCreateTrusted(MemoryMarshal.Cast<byte, uint>(raw), out var wordSpan));
        Assert.Equal(tree.Get(31, 20, 31), wordSpan.Get(31, 20, 31));

        // 2. Zero-copy FromTrustedBuffer(byte[])
        var zeroCopyTree = Tree64.FromTrustedBuffer(raw);
        Assert.True(MemoryMarshal.TryGetArray(zeroCopyTree.Data, out var seg));
        Assert.Same(raw, seg.Array);
        Assert.Equal(tree.Get(15, 12, 20), zeroCopyTree.Get(15, 12, 20));

        // 3. Zero-copy FromTrustedMemory(ReadOnlyMemory<byte>) with non-zero slice offset
        var padded = new byte[raw.Length + 16];
        raw.CopyTo(padded.AsSpan(8));
        var sliceMem = new ReadOnlyMemory<byte>(padded, 8, raw.Length);
        var memTree = Tree64.FromTrustedMemory(sliceMem);
        Assert.Equal(tree.EncodedLength, memTree.EncodedLength);
        Assert.Equal(tree.Get(15, 12, 20), memTree.Get(15, 12, 20));
        var rayOrigin = new Vector3(-5f, 20f, 32f);
        var rayDir = Vector3.Normalize(new Vector3(1f, -0.1f, 0.05f));
        Assert.Equal(tree.Raycast(rayOrigin, rayDir, 200f, out var h1), memTree.Raycast(rayOrigin, rayDir, 200f, out var h2));
        Assert.Equal(h1.Value, h2.Value);
        Assert.Equal(h1.Distance, h2.Distance);

        // 4. Rejects corrupted header / truncated buffers in O(1)
        var truncated = raw.AsSpan(0, raw.Length - 4).ToArray();
        Assert.False(Tree64Span.TryCreateTrusted(truncated, out _));
        Assert.Throws<FormatException>(() => Tree64.FromTrustedBuffer(truncated));
        Assert.Throws<FormatException>(() => Tree64.FromTrustedMemory(truncated));

        var badMagic = (byte[])raw.Clone();
        badMagic[0] = 0x00;
        Assert.False(Tree64Span.TryCreateTrusted(badMagic, out _));
        Assert.Throws<FormatException>(() => Tree64Span.CreateTrusted(badMagic));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase5_Brick4x4x4LayoutMatchesLinearAcrossBuildShellLodAndCopyTo(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var linearU32 = CreateRichTerrain(levels);
        var brickU32 = new uint[count];
        DenseVoxel.Convert(linearU32, brickU32, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4);

        // Round-trip DenseVoxel.Convert back to Linear
        var roundTrip = new uint[count];
        DenseVoxel.Convert(brickU32, roundTrip, levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
        Assert.Equal(linearU32, roundTrip);

        // Full Build (sequential & parallel)
        var tLinear = new Tree64(levels, linearU32, DenseVoxelLayout.Linear);
        var tBrick = new Tree64(levels, brickU32, DenseVoxelLayout.Brick4x4x4);
        Assert.True(tBrick.AsSpan().IsWellFormed());
        Assert.Equal(tLinear.Data.ToArray(), tBrick.Data.ToArray());

        // CopyTo Brick4x4x4
        var unpackedBrick = new uint[count];
        tLinear.CopyTo(unpackedBrick, DenseVoxelLayout.Brick4x4x4);
        Assert.Equal(brickU32, unpackedBrick);

        // Shell 6-connected & 26-connected
        var sLin6 = Tree64ShellConverter.Convert<uint>(linearU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
        var sBrk6 = Tree64ShellConverter.Convert<uint>(brickU32, levels, DenseVoxelLayout.Brick4x4x4, Tree64ShellConnectivity.SixConnected);
        Assert.Equal(sLin6.Data.ToArray(), sBrk6.Data.ToArray());

        var sLin26 = Tree64ShellConverter.Convert<uint>(linearU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);
        var sBrk26 = Tree64ShellConverter.Convert<uint>(brickU32, levels, DenseVoxelLayout.Brick4x4x4, Tree64ShellConnectivity.TwentySixConnected);
        Assert.Equal(sLin26.Data.ToArray(), sBrk26.Data.ToArray());

        // Coarse LOD build
        if (levels >= 4)
        {
            var lodLin = new Tree64(levels, linearU32, DenseVoxelLayout.Linear, minLeafLevel: 2);
            var lodBrk = new Tree64(levels, brickU32, DenseVoxelLayout.Brick4x4x4, minLeafLevel: 2);
            Assert.Equal(lodLin.Data.ToArray(), lodBrk.Data.ToArray());
        }

        // Byte & Ushort SIMD paths
        if (levels >= 4)
        {
            var linB = Array.ConvertAll(linearU32, v => (byte)(v & 255u));
            var brkB = new byte[count];
            DenseVoxel<byte>.Convert(linB, brkB, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4);
            var tbLin = new Tree64<byte>(levels, linB, DenseVoxelLayout.Linear);
            var tbBrk = new Tree64<byte>(levels, brkB, DenseVoxelLayout.Brick4x4x4);
            Assert.Equal(tbLin.Data.ToArray(), tbBrk.Data.ToArray());
            var unB = new byte[count];
            tbBrk.CopyTo(unB, DenseVoxelLayout.Brick4x4x4);
            Assert.Equal(brkB, unB);

            var linS = Array.ConvertAll(linearU32, v => (ushort)(v & 65535u));
            var brkS = new ushort[count];
            DenseVoxel<ushort>.Convert(linS, brkS, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4);
            var tsLin = new Tree64<ushort>(levels, linS, DenseVoxelLayout.Linear);
            var tsBrk = new Tree64<ushort>(levels, brkS, DenseVoxelLayout.Brick4x4x4);
            Assert.Equal(tsLin.Data.ToArray(), tsBrk.Data.ToArray());
            var unS = new ushort[count];
            tsBrk.CopyTo(unS, DenseVoxelLayout.Brick4x4x4);
            Assert.Equal(brkS, unS);
        }
    }
}
