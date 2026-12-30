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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase6A_WithVoxelDifferentialFuzzAcrossLevelsAndTransitions(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var rng = new Random(6000 + levels);

        // 1. Empty -> single voxel -> restore to Empty
        var empty = new Tree64(levels, 0u);
        var one = empty.WithVoxel(side - 1, side / 2, 0, 77u);
        Assert.Equal(0u, empty.Get(side - 1, side / 2, 0)); // original unchanged
        Assert.True(one.AsSpan().IsWellFormed());
        Assert.Equal(77u, one.Get(side - 1, side / 2, 0));
        var backEmpty = one.WithVoxel(side - 1, side / 2, 0, 0u);
        Assert.True(backEmpty.AsSpan().IsWellFormed());
        Assert.Equal(Tree64StorageKind.Empty, backEmpty.AsSpan().StorageKind);

        // 2. Uniform -> single voxel -> restore to Uniform
        var unif = new Tree64(levels, 55u);
        var poked = unif.WithVoxel(0, side - 1, side / 2, 99u);
        Assert.True(poked.AsSpan().IsWellFormed());
        Assert.Equal(99u, poked.Get(0, side - 1, side / 2));
        if (count > 1) Assert.Equal(55u, poked.Get(side - 1, 0, 0));
        var backUnif = poked.WithVoxel(0, side - 1, side / 2, 55u);
        Assert.True(backUnif.AsSpan().IsWellFormed());
        Assert.Equal(Tree64StorageKind.Uniform, backUnif.AsSpan().StorageKind);
        Assert.Equal(55u, backUnif.Get(0, 0, 0));

        // 3. Rich terrain random differential edits (overwrite, toggle 0<->nz, split, collapse, no-op)
        var oracle = CreateRichTerrain(levels);
        var tree = new Tree64(levels, oracle);
        var actual = new uint[count];
        for (int step = 0; step < 48; step++)
        {
            int x = rng.Next(side);
            int y = rng.Next(side);
            int z = rng.Next(side);
            uint val = (step % 4) switch
            {
                0 => 0u,
                1 => (uint)(1 + rng.Next(12)),
                2 => oracle[(x * side + y) * side + z], // no-op
                _ => 42u
            };
            oracle[(x * side + y) * side + z] = val;
            tree = tree.WithVoxel(x, y, z, val);
            Assert.True(tree.AsSpan().IsWellFormed());
            Assert.Equal(val, tree.Get(x, y, z));
        }

        tree.CopyTo(actual);
        Assert.Equal(oracle, actual);

        var fresh = new Tree64(levels, oracle);
        Assert.Equal(fresh.AsSpan().StorageKind, tree.AsSpan().StorageKind);
        Assert.Equal(fresh.AsSpan().NodeCount, tree.AsSpan().NodeCount);
        Assert.Equal(fresh.AsSpan().ValueCount, tree.AsSpan().ValueCount);
    }

    [Fact]
    public void Phase6A_WithVoxelSparseLevel10AndGenericWidths()
    {
        // Level 10 (1024^3 = 1B voxels): O(depth) spine creation & collapse with zero dense allocation!
        var t10 = new Tree64(10, 0u);
        t10 = t10.WithVoxel(999, 513, 17, 12345u);
        Assert.True(t10.AsSpan().IsWellFormed());
        Assert.Equal(12345u, t10.Get(999, 513, 17));
        Assert.Equal(0u, t10.Get(998, 513, 17));
        t10 = t10.WithVoxel(999, 513, 17, 99999u);
        Assert.Equal(99999u, t10.Get(999, 513, 17));
        t10 = t10.WithVoxel(999, 513, 17, 0u);
        Assert.Equal(Tree64StorageKind.Empty, t10.AsSpan().StorageKind);

        // Byte & ulong widths
        var tb = new Tree64<byte>(4, (byte)3);
        tb = tb.WithVoxel(5, 6, 7, (byte)9).WithVoxel(0, 0, 0, (byte)0);
        Assert.True(tb.AsSpan().IsWellFormed());
        Assert.Equal((byte)9, tb.Get(5, 6, 7));
        Assert.Equal((byte)0, tb.Get(0, 0, 0));
        Assert.Equal((byte)3, tb.Get(1, 1, 1));

        var tu = new Tree64<ulong>(4, 0UL);
        tu = tu.WithVoxel(15, 14, 13, 0xDEAD_BEEF_CAFE_BABEUL);
        Assert.True(tu.AsSpan().IsWellFormed());
        Assert.Equal(0xDEAD_BEEF_CAFE_BABEUL, tu.Get(15, 14, 13));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase6A_WithBrick4x4x4DifferentialFuzz(int levels)
    {
        int side = 1 << levels;
        int brickSide = side >> 2;
        int count = 1 << (levels * 3);
        var oracle = CreateRichTerrain(levels);
        var tree = new Tree64(levels, oracle);
        var rng = new Random(6100 + levels);
        var brick = new uint[64];

        for (int step = 0; step < 30; step++)
        {
            int bx = rng.Next(brickSide);
            int by = rng.Next(brickSide);
            int bz = rng.Next(brickSide);

            switch (step % 4)
            {
                case 0:
                    Array.Clear(brick);
                    break;
                case 1:
                    Array.Fill(brick, (uint)(1 + (step % 7)));
                    break;
                case 2:
                    for (int i = 0; i < 64; i++) brick[i] = (uint)(rng.Next(3) == 0 ? 0 : 1 + rng.Next(20));
                    break;
                default:
                    for (int i = 0; i < 64; i++) brick[i] = (uint)(10 + (i % 5));
                    break;
            }

            for (int lx = 0; lx < 4; lx++)
            for (int ly = 0; ly < 4; ly++)
            for (int lz = 0; lz < 4; lz++)
                oracle[((bx * 4 + lx) * side + (by * 4 + ly)) * side + (bz * 4 + lz)] = brick[(lx << 4) | (ly << 2) | lz];

            tree = tree.WithBrick4x4x4(bx, by, bz, brick);
            Assert.True(tree.AsSpan().IsWellFormed());
        }

        var actual = new uint[count];
        tree.CopyTo(actual);
        Assert.Equal(oracle, actual);

        // Collapse entire L2 tree to uniform and empty via WithBrick4x4x4
        if (levels == 2)
        {
            Array.Fill(brick, 88u);
            var u = tree.WithBrick4x4x4(0, 0, 0, brick);
            Assert.Equal(Tree64StorageKind.Uniform, u.AsSpan().StorageKind);
            Array.Clear(brick);
            var e = u.WithBrick4x4x4(0, 0, 0, brick);
            Assert.Equal(Tree64StorageKind.Empty, e.AsSpan().StorageKind);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase6A_MutableTree64IncrementalFlushAndZeroAllocTryFlush(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var oracle = CreateRichTerrain(levels);
        var initial = new Tree64(levels, oracle);
        var rng = new Random(6200 + levels);

        using var mut = new MutableTree64(initial);
        Assert.False(mut.HasPendingChanges);
        Assert.Equal(0, mut.DirtyBrickCount);

        // No-op Flush returns cached snapshot directly
        var same = mut.Flush();
        Assert.Equal(initial.Data.ToArray(), same.Data.ToArray());

        // Apply incremental Set edits across multiple flush cycles
        var dst = new byte[Tree64.GetMaximumSize(levels)];
        var unpacked = new uint[count];
        for (int round = 0; round < 5; round++)
        {
            for (int e = 0; e < 16; e++)
            {
                int x = rng.Next(side);
                int y = rng.Next(side);
                int z = rng.Next(side);
                uint v = (e % 3 == 0) ? 0u : (uint)(1 + rng.Next(30));
                oracle[(x * side + y) * side + z] = v;
                mut.Set(x, y, z, v);
                Assert.Equal(v, mut.Get(x, y, z));
            }

            if (levels >= 2 && round == 2)
            {
                var brick = new uint[64];
                for (int i = 0; i < 64; i++) brick[i] = (i & 1) == 0 ? 77u : 0u;
                mut.SetBrick4x4x4(0, 0, 0, brick);
                for (int lx = 0; lx < 4; lx++)
                for (int ly = 0; ly < 4; ly++)
                for (int lz = 0; lz < 4; lz++)
                    oracle[(lx * side + ly) * side + lz] = brick[(lx << 4) | (ly << 2) | lz];
                Assert.Equal(brick, mut.GetBrick4x4x4Span(0, 0, 0).ToArray());
            }

            Assert.True(mut.TryFlush(dst, out int written));
            Assert.False(mut.HasPendingChanges);
            var span = Tree64Span.CreateTrusted(dst.AsSpan(0, written));
            Assert.True(new Tree64Span(dst.AsSpan(0, written)).IsWellFormed());
            span.CopyTo(unpacked);
            Assert.Equal(oracle, unpacked);

            var flushed = mut.Flush();
            Assert.Equal(dst.AsSpan(0, written).ToArray(), flushed.Data.ToArray());
        }

        // Steady-state 0 B/op GC allocation check on levels == 6 TryFlush!
        if (levels == 6)
        {
            // Warmup & grow slab first
            for (int w = 0; w < 4; w++)
            {
                mut.Set(10 + w, 20, 30, (uint)(w + 10));
                Assert.True(mut.TryFlush(dst, out _));
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int iter = 0; iter < 8; iter++)
            {
                mut.Set(10 + (iter & 3), 20, 30, (uint)(50 + iter));
                Assert.True(mut.TryFlush(dst, out _));
            }
            long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0L, alloc);
        }

        // Clear & Fill check
        mut.Fill(33u);
        Assert.Equal(Tree64StorageKind.Uniform, mut.Flush().AsSpan().StorageKind);
        Assert.Equal(33u, mut.Flush().Get(0, 0, 0));
        mut.Clear();
        Assert.Equal(Tree64StorageKind.Empty, mut.Flush().AsSpan().StorageKind);
    }

    [Theory]
    [InlineData(Tree64FormatVersion.V1)]
    [InlineData(Tree64FormatVersion.V2)]
    public void Phase6A_MutableTree64TryFlushInPlaceMatchesOracleAndAllocatesZero(Tree64FormatVersion format)
    {
        const int levels = 6;
        const int side = 1 << levels;
        const int count = 1 << (levels * 3);
        var opts = format == Tree64FormatVersion.V2 ? Tree64BuildOptions.FormatV2 : default;
        var oracle = CreateRichTerrain(levels);
        var initial = Tree64FullConverter.Convert<uint>(oracle, levels, opts);
        using var mut = new MutableTree64<uint>(initial);

        var buf = new byte[Tree64.GetMaximumSize(levels)];
        int bytesWritten = 0;

        // 1. Initial flush populates buffer & layout cache
        Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
        Assert.True(bytesWritten > 0);
        Assert.Equal(initial.Data.ToArray(), buf.AsSpan(0, bytesWritten).ToArray());

        // 2. Zero-dirty no-op stays valid and identical
        int prevLen = bytesWritten;
        Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
        Assert.Equal(prevLen, bytesWritten);

        // 3. Collect mixed-brick non-zero voxels & perform same-count material swaps (in-place fast path!)
        var rng = new Random(7001 + (int)format);
        var editCoords = new (int x, int y, int z)[16];
        int found = 0;
        for (int tries = 0; tries < 20000 && found < 16; tries++)
        {
            int x = rng.Next(side), y = 16 + rng.Next(24), z = rng.Next(side);
            if (oracle[(x * side + y) * side + z] != 0u)
                editCoords[found++] = (x, y, z);
        }
        Assert.Equal(16, found);

        var unpacked = new uint[count];
        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < 16; i++)
            {
                var (x, y, z) = editCoords[i];
                uint v = (uint)(100 + round * 20 + i);
                oracle[(x * side + y) * side + z] = v;
                mut.Set(x, y, z, v);
            }
            Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
            Assert.Equal(prevLen, bytesWritten); // Exact same size -> patched in-place!
            var span = new Tree64Span(buf.AsSpan(0, bytesWritten));
            Assert.True(span.IsWellFormed());
            Assert.Equal(format, span.EncodingVersion);
            span.CopyTo(unpacked);
            Assert.Equal(oracle, unpacked);
        }

        // 4. Same-popcount LeafMask shift inside a mixed brick (clear one solid voxel, set one air voxel in same brick)
        int shiftBrickX = -1, shiftBrickY = -1, shiftBrickZ = -1;
        int solidIdx = -1, airIdx = -1;
        for (int bx = 0; bx < 16 && shiftBrickX < 0; bx++)
        for (int by = 0; by < 16 && shiftBrickX < 0; by++)
        for (int bz = 0; bz < 16 && shiftBrickX < 0; bz++)
        {
            var brk = mut.GetBrick4x4x4Span(bx, by, bz);
            int s = -1, a = -1;
            for (int k = 0; k < 64; k++)
            {
                if (brk[k] != 0u && s < 0) s = k;
                else if (brk[k] == 0u && a < 0) a = k;
            }
            if (s >= 0 && a >= 0) { shiftBrickX = bx; shiftBrickY = by; shiftBrickZ = bz; solidIdx = s; airIdx = a; }
        }
        Assert.True(shiftBrickX >= 0);
        int sx = (shiftBrickX << 2) | ((solidIdx >> 4) & 3), sy = (shiftBrickY << 2) | ((solidIdx >> 2) & 3), sz = (shiftBrickZ << 2) | (solidIdx & 3);
        int ax = (shiftBrickX << 2) | ((airIdx >> 4) & 3), ay = (shiftBrickY << 2) | ((airIdx >> 2) & 3), az = (shiftBrickZ << 2) | (airIdx & 3);
        oracle[(sx * side + sy) * side + sz] = 0u;
        oracle[(ax * side + ay) * side + az] = 321u;
        mut.Set(sx, sy, sz, 0u);
        mut.Set(ax, ay, az, 321u);
        Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
        Assert.Equal(prevLen, bytesWritten);
        Assert.True(new Tree64Span(buf.AsSpan(0, bytesWritten)).IsWellFormed());
        new Tree64Span(buf.AsSpan(0, bytesWritten)).CopyTo(unpacked);
        Assert.Equal(oracle, unpacked);

        // 5. Strict 0 B steady-state allocation check on TryFlushInPlace!
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 8; iter++)
        {
            for (int i = 0; i < 16; i++)
            {
                var (x, y, z) = editCoords[i];
                uint v = (uint)(500 + iter * 16 + i);
                oracle[(x * side + y) * side + z] = v;
                mut.Set(x, y, z, v);
            }
            Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);

        // 6. Structural fallback (voxel added into air increases popcount -> seamless full rewrite!)
        oracle[(0 * side + 63) * side + 0] = 777u;
        mut.Set(0, 63, 0, 777u);
        Assert.True(mut.TryFlushInPlace(buf, ref bytesWritten, opts));
        Assert.NotEqual(prevLen, bytesWritten);
        Assert.True(new Tree64Span(buf.AsSpan(0, bytesWritten)).IsWellFormed());
        new Tree64Span(buf.AsSpan(0, bytesWritten)).CopyTo(unpacked);
        Assert.Equal(oracle, unpacked);

        // 7. Word-span overload + stale/mismatched buffer seamlessly rewrites
        var wordBuf = new uint[Tree64.GetMaximumWordCount(levels)];
        int wordsWritten = 0;
        Assert.True(mut.TryFlushInPlace(wordBuf, ref wordsWritten, opts));
        Assert.Equal(bytesWritten >> 2, wordsWritten);
        Assert.Equal(buf.AsSpan(0, bytesWritten).ToArray(), MemoryMarshal.AsBytes(wordBuf.AsSpan(0, wordsWritten)).ToArray());

        // 8. Undersized buffer returns false on structural expansion without throwing
        mut.Set(63, 63, 63, 888u);
        int smallLen = 16;
        Assert.False(mut.TryFlushInPlace(buf.AsSpan(0, 16), ref smallLen, opts));
        Assert.Equal(0, smallLen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Phase6B_FormatV2MatchesFormatV1AcrossAllApisAndLevels(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var dense = CreateRichTerrain(levels);

        var v1 = new Tree64(levels, dense);
        var v2 = Tree64FullConverter.Convert<uint>(dense, levels, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V1, v1.EncodingVersion);
        Assert.Equal(Tree64FormatVersion.V2, v2.EncodingVersion);

        byte[] v2Bytes = v2.Data.ToArray();
        Assert.True(new Tree64Span<uint>(v2Bytes).IsWellFormed());
        Assert.True(Tree64Span<uint>.TryCreate(v2Bytes, out var v2Span));
        Assert.Equal(Tree64FormatVersion.V2, v2Span.EncodingVersion);

        var v2Trusted = Tree64.FromTrustedBuffer(v2Bytes);
        Assert.Equal(Tree64FormatVersion.V2, v2Trusted.EncodingVersion);
        var v2FromEncoded = Tree64.FromEncoded(v2Bytes);
        Assert.Equal(Tree64FormatVersion.V2, v2FromEncoded.EncodingVersion);

        // TryBuild FormatV2 matches owned FormatV2 exactly
        var dstBuf = new byte[Tree64.GetMaximumSize(levels)];
        Assert.True(Tree64.TryBuild(dense, levels, dstBuf, out int v2Written, Tree64BuildOptions.FormatV2));
        Assert.Equal(v2Bytes, dstBuf.AsSpan(0, v2Written).ToArray());

        // Format v2 node section is significantly smaller on 64^3 terrain (~31% smaller node table!)
        if (levels == 6)
        {
            Assert.True(v2Span.LeafNodeCount > 0);
            Assert.True(v2Span.InternalNodeCount > 0);
            Assert.Equal(v1.AsSpan().NodeCount, v2Span.NodeCount);
            Assert.Equal(v1.AsSpan().ValueCount, v2Span.ValueCount);
            int v1NodeBytes = v1.AsSpan().NodeCount * Tree64Node.ByteSize;
            int v2NodeBytes = v2Span.InternalNodeCount * Tree64InternalNodeV2.ByteSize + v2Span.LeafNodeCount * Tree64LeafNodeV2.ByteSize;
            Assert.True(v2NodeBytes < v1NodeBytes, $"Expected v2 node bytes ({v2NodeBytes}) < v1 node bytes ({v1NodeBytes})");
            Assert.True(v2.EncodedLength < v1.EncodedLength, $"Expected v2 packet ({v2.EncodedLength}) < v1 packet ({v1.EncodedLength})");
        }

        // 1. CopyTo across Linear, Brick4x4x4, Morton, LinearZYX
        foreach (var layout in new[] { DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Morton, DenseVoxelLayout.LinearZYX })
        {
            var out1 = new uint[count];
            var out2 = new uint[count];
            v1.CopyTo(out1, layout);
            v2.CopyTo(out2, layout);
            Assert.Equal(out1, out2);
        }

        // 2. Get + GetBatch (coherent & random) + LOD
        var rng = new Random(6500 + levels);
        int qCount = Math.Min(count, 256);
        var xs = new int[qCount]; var ys = new int[qCount]; var zs = new int[qCount];
        for (int i = 0; i < qCount; i++)
        {
            xs[i] = rng.Next(side); ys[i] = rng.Next(side); zs[i] = rng.Next(side);
            Assert.Equal(v1.Get(xs[i], ys[i], zs[i], out int l1), v2.Get(xs[i], ys[i], zs[i], out int l2));
            Assert.Equal(l1, l2);
        }
        var bVal1 = new uint[qCount]; var bVal2 = new uint[qCount];
        var bLod1 = new int[qCount]; var bLod2 = new int[qCount];
        v1.GetBatch(xs, ys, zs, bVal1, bLod1);
        v2.GetBatch(xs, ys, zs, bVal2, bLod2);
        Assert.Equal(bVal1, bVal2);
        Assert.Equal(bLod1, bLod2);

        // Coherent GetBatch
        var cXs = new int[qCount]; var cYs = new int[qCount]; var cZs = new int[qCount];
        for (int i = 0; i < qCount; i++) { cXs[i] = (i >> 4) & (side - 1); cYs[i] = (i >> 2) & (side - 1); cZs[i] = i & (side - 1); }
        v1.GetBatch(cXs, cYs, cZs, bVal1, bLod1);
        v2.GetBatch(cXs, cYs, cZs, bVal2, bLod2);
        Assert.Equal(bVal1, bVal2);
        Assert.Equal(bLod1, bLod2);

        // 3. CopyRegion
        int rMin = side > 2 ? 1 : 0;
        int rSize = Math.Max(1, side - rMin - (side > 4 ? 1 : 0));
        var reg1 = new uint[rSize * rSize * rSize];
        var reg2 = new uint[rSize * rSize * rSize];
        v1.CopyRegion(rMin, rMin, rMin, rSize, rSize, rSize, reg1);
        v2.CopyRegion(rMin, rMin, rMin, rSize, rSize, rSize, reg2);
        Assert.Equal(reg1, reg2);

        // 4. Raycast (single + AoS batch + SoA batch)
        const int rayN = 64;
        var origins = new Vector3[rayN]; var dirs = new Vector3[rayN];
        var ox = new float[rayN]; var oy = new float[rayN]; var oz = new float[rayN];
        var dx = new float[rayN]; var dy = new float[rayN]; var dz = new float[rayN];
        for (int i = 0; i < rayN; i++)
        {
            origins[i] = new Vector3(-2f, (float)rng.NextDouble() * side, (float)rng.NextDouble() * side);
            dirs[i] = Vector3.Normalize(new Vector3(1f, ((float)rng.NextDouble() - 0.5f) * 0.4f, ((float)rng.NextDouble() - 0.5f) * 0.4f));
            ox[i] = origins[i].X; oy[i] = origins[i].Y; oz[i] = origins[i].Z;
            dx[i] = dirs[i].X; dy[i] = dirs[i].Y; dz[i] = dirs[i].Z;
        }
        var h1 = new Tree64RayHit<uint>[rayN]; var h2 = new Tree64RayHit<uint>[rayN];
        var m1 = new bool[rayN]; var m2 = new bool[rayN];
        Assert.Equal(v1.RaycastBatch(origins, dirs, 200f, h1, m1), v2.RaycastBatch(origins, dirs, 200f, h2, m2));
        Assert.Equal(m1, m2);
        for (int i = 0; i < rayN; i++)
        {
            if (!m1[i]) continue;
            Assert.Equal(h1[i].X, h2[i].X); Assert.Equal(h1[i].Y, h2[i].Y); Assert.Equal(h1[i].Z, h2[i].Z);
            Assert.Equal(h1[i].Value, h2[i].Value); Assert.Equal(h1[i].LodLevel, h2[i].LodLevel);
            Assert.Equal(h1[i].NormalX, h2[i].NormalX); Assert.Equal(h1[i].NormalY, h2[i].NormalY); Assert.Equal(h1[i].NormalZ, h2[i].NormalZ);
        }
        Assert.Equal(v1.RaycastBatch(ox, oy, oz, dx, dy, dz, 200f, h1, m1), v2.RaycastBatch(ox, oy, oz, dx, dy, dz, 200f, h2, m2));
        Assert.Equal(m1, m2);

        // 5. ToOctree & TryToOctree
        var oct1 = v1.ToOctree();
        var oct2 = v2.ToOctree();
        Assert.Equal(oct1.Data.ToArray(), oct2.Data.ToArray());
        var octBuf = new byte[oct1.EncodedLength + count * 4 + 16];
        Assert.True(v2.TryToOctree(octBuf, out int octWritten));
        Assert.Equal(oct1.Data.ToArray(), octBuf.AsSpan(0, octWritten).ToArray());

        // 6. Shell + Octree Convert + Batch Convert + MutableTree64 Flush in Format v2
        var shellV1 = Tree64ShellConverter.Convert<uint>(dense, levels);
        var shellV2 = Tree64ShellConverter.Convert(oct1, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V2, shellV2.EncodingVersion);
        var shOut1 = new uint[count]; var shOut2 = new uint[count];
        shellV1.CopyTo(shOut1); shellV2.CopyTo(shOut2);
        Assert.Equal(shOut1, shOut2);

        var batchV2 = Tree64FullConverter.ConvertBatch<uint>(new[] { oct1, oct2 }, Tree64BuildOptions.FormatV2);
        Assert.All(batchV2, t => Assert.Equal(Tree64FormatVersion.V2, t.EncodingVersion));

        using var mut = new MutableTree64<uint>(v2);
        mut.Set(0, 0, 0, 999u);
        var mutV2 = mut.Flush(Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V2, mutV2.EncodingVersion);
        Assert.Equal(999u, mutV2.Get(0, 0, 0));
        Assert.True(mutV2.AsSpan().IsWellFormed());

        // 7. WithVoxel & WithBrick4x4x4 preserve Format v2!
        var patchedV2 = v2.WithVoxel(0, 0, 0, 777u);
        Assert.Equal(Tree64FormatVersion.V2, patchedV2.EncodingVersion);
        Assert.True(new Tree64Span(patchedV2.Data.Span).IsWellFormed());
        Assert.Equal(777u, patchedV2.Get(0, 0, 0));
        if (levels >= 2)
        {
            var brk = new uint[64]; Array.Fill(brk, 44u); brk[7] = 55u;
            var bPatched = v2.WithBrick4x4x4(0, 0, 0, brk);
            Assert.Equal(Tree64FormatVersion.V2, bPatched.EncodingVersion);
            Assert.True(new Tree64Span(bPatched.Data.Span).IsWellFormed());
            Assert.Equal(55u, bPatched.Get(0, 1, 3));
        }

        // 8. Empty & Uniform V2
        var emptyV2 = Tree64FullConverter.Convert<uint>(new uint[count], levels, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V2, emptyV2.EncodingVersion);
        Assert.Equal(Tree64StorageKind.Empty, emptyV2.AsSpan().StorageKind);
        Assert.True(new Tree64Span(emptyV2.Data.Span).IsWellFormed());

        var unifArr = new uint[count]; Array.Fill(unifArr, 12u);
        var unifV2 = Tree64FullConverter.Convert<uint>(unifArr, levels, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V2, unifV2.EncodingVersion);
        Assert.Equal(Tree64StorageKind.Uniform, unifV2.AsSpan().StorageKind);
        Assert.Equal(12u, unifV2.Get(side - 1, 0, side - 1));
    }

    [Fact]
    public void Phase6B_FormatV2AllValueWidthsAndCorruptionRejection()
    {
        const int levels = 4;
        const int count = 16 * 16 * 16;
        var baseU32 = CreateRichTerrain(levels);

        // 1B, 2B, 4B, 8B, 16B (Guid)
        var bArr = Array.ConvertAll(baseU32, v => (byte)(v & 0xFF));
        var sArr = Array.ConvertAll(baseU32, v => (ushort)(v & 0xFFFF));
        var lArr = Array.ConvertAll(baseU32, v => v == 0 ? 0UL : ((ulong)v << 32) | v);
        var gArr = Array.ConvertAll(baseU32, v => v == 0 ? Guid.Empty : new Guid((int)v, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));

        var tb = Tree64FullConverter.Convert<byte>(bArr, levels, Tree64BuildOptions.FormatV2);
        var ts = Tree64FullConverter.Convert<ushort>(sArr, levels, Tree64BuildOptions.FormatV2);
        var tl = Tree64FullConverter.Convert<ulong>(lArr, levels, Tree64BuildOptions.FormatV2);
        var tg = Tree64FullConverter.Convert<Guid>(gArr, levels, Tree64BuildOptions.FormatV2);

        Assert.True(new Tree64Span<byte>(tb.Data.Span).IsWellFormed());
        Assert.True(new Tree64Span<ushort>(ts.Data.Span).IsWellFormed());
        Assert.True(new Tree64Span<ulong>(tl.Data.Span).IsWellFormed());
        Assert.True(new Tree64Span<Guid>(tg.Data.Span).IsWellFormed());

        var bOut = new byte[count]; tb.CopyTo(bOut); Assert.Equal(bArr, bOut);
        var sOut = new ushort[count]; ts.CopyTo(sOut); Assert.Equal(sArr, sOut);
        var lOut = new ulong[count]; tl.CopyTo(lOut); Assert.Equal(lArr, lOut);
        var gOut = new Guid[count]; tg.CopyTo(gOut); Assert.Equal(gArr, gOut);

        // Corruption rejection on Format v2
        var raw = Tree64FullConverter.Convert<uint>(baseU32, levels, Tree64BuildOptions.FormatV2).Data.ToArray();
        Assert.True(new Tree64Span(raw).IsWellFormed());

        // 1) Non-zero reserved header byte
        var badRes = (byte[])raw.Clone();
        badRes[24] = 1;
        Assert.False(new Tree64Span(badRes).IsWellFormed());

        // 2) Truncated buffer
        Assert.False(Tree64Span.TryCreateTrusted(raw.AsSpan(0, raw.Length - 4), out _));

        // 3) Bad leaf ValuePopCount
        int leafOff = BitConverter.ToInt32(raw, 20);
        var badPop = (byte[])raw.Clone();
        badPop[leafOff + 12] ^= 1;
        Assert.False(new Tree64Span(badPop).IsWellFormed());

        // 4) Bad internal Reserved word
        var badIntRes = (byte[])raw.Clone();
        badIntRes[32 + 28] = 1;
        Assert.False(new Tree64Span(badIntRes).IsWellFormed());
    }

    private struct SphereBatchSampler<T> : ITree64Sampler<T>, ITree64BatchSampler<T>
        where T : unmanaged
    {
        public float CenterX, CenterY, CenterZ, Radius;
        public T InsideMaterial;
        public bool ForceLeafMixed;

        public Tree64SubcubeClassification TryClassifySubcube(int x, int y, int z, int shift, out T uniformValue)
        {
            float half = (1 << shift) * 0.5f;
            float diag = half * MathF.Sqrt(3f);
            float dx = (x + half) - CenterX;
            float dy = (y + half) - CenterY;
            float dz = (z + half) - CenterZ;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

            if (dist - diag > Radius)
            {
                uniformValue = default;
                return Tree64SubcubeClassification.Empty;
            }
            if (dist + diag <= Radius)
            {
                uniformValue = InsideMaterial;
                return Tree64SubcubeClassification.Uniform;
            }
            uniformValue = default;
            return Tree64SubcubeClassification.Mixed;
        }

        public void ClassifyNode(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<T> slotValues)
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
                if (childShift == 0)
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

        public void ClassifyInternalNode(
            int parentX, int parentY, int parentZ, int childShift, ulong activeSlotsMask,
            out ulong subdivideMask, out ulong leafMask, Span<T> slotValues) =>
            ClassifyNode(parentX, parentY, parentZ, childShift, activeSlotsMask, out subdivideMask, out leafMask, slotValues);

        public Tree64SubcubeClassification FillLeafBrick4x4x4(
            int baseX, int baseY, int baseZ, Span<T> brick64, out T uniformValue)
        {
            if (!ForceLeafMixed)
            {
                var coarse = TryClassifySubcube(baseX, baseY, baseZ, 2, out uniformValue);
                if (coarse != Tree64SubcubeClassification.Mixed)
                    return coarse;
            }
            uniformValue = default;
            float rSq = Radius * Radius;
            for (int lx = 0; lx < 4; lx++)
            {
                float dx = (baseX + lx + 0.5f) - CenterX;
                float dx2 = dx * dx;
                for (int ly = 0; ly < 4; ly++)
                {
                    float dy = (baseY + ly + 0.5f) - CenterY;
                    float dx2y2 = dx2 + dy * dy;
                    int baseSlot = (lx << 4) | (ly << 2);
                    for (int lz = 0; lz < 4; lz++)
                    {
                        float dz = (baseZ + lz + 0.5f) - CenterZ;
                        brick64[baseSlot | lz] = (dx2y2 + dz * dz <= rSq) ? InsideMaterial : default;
                    }
                }
            }
            return Tree64SubcubeClassification.Mixed;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void BatchSampler_MatchesScalarSamplerAcrossAllLevelsAndFormats(int levels)
    {
        int side = 1 << levels;
        int count = side * side * side;
        var sampler = new SphereBatchSampler<ushort>
        {
            CenterX = side * 0.5f,
            CenterY = side * 0.5f,
            CenterZ = side * 0.5f,
            Radius = MathF.Max(0.75f, side * 0.37f),
            InsideMaterial = 42,
            ForceLeafMixed = false
        };

        var refTree = new Tree64<ushort>(levels);
        refTree.BuildTopDown(ref sampler);
        var refDense = new ushort[count];
        refTree.CopyTo(refDense);

        // Sequential V1 & V2
        var seqV1 = new Tree64<ushort>(levels); seqV1.BuildTopDownBatch(ref sampler);
        var seqV2 = new Tree64<ushort>(levels); seqV2.BuildTopDownBatch(ref sampler, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V1, seqV1.EncodingVersion);
        Assert.Equal(Tree64FormatVersion.V2, seqV2.EncodingVersion);
        Assert.True(seqV1.AsSpan().IsWellFormed());
        Assert.True(seqV2.AsSpan().IsWellFormed());

        var d1 = new ushort[count]; seqV1.CopyTo(d1); Assert.Equal(refDense, d1);
        var d2 = new ushort[count]; seqV2.CopyTo(d2); Assert.Equal(refDense, d2);

        // Parallel V1 & V2 (value + factory)
        var parV1 = new Tree64<ushort>(levels); parV1.BuildTopDownBatchParallel(sampler);
        var parV2 = new Tree64<ushort>(levels); parV2.BuildTopDownBatchParallel(() => sampler, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64FormatVersion.V1, parV1.EncodingVersion);
        Assert.Equal(Tree64FormatVersion.V2, parV2.EncodingVersion);
        Assert.True(parV1.AsSpan().IsWellFormed());
        Assert.True(parV2.AsSpan().IsWellFormed());

        var dp1 = new ushort[count]; parV1.CopyTo(dp1); Assert.Equal(refDense, dp1);
        var dp2 = new ushort[count]; parV2.CopyTo(dp2); Assert.Equal(refDense, dp2);

        // TryBuildTopDownBatch & TryBuildTopDownBatchParallel (byte + uint spans, undersized false)
        var buf = new byte[Math.Max(seqV1.EncodedLength, seqV2.EncodedLength) + 1024];
        Assert.True(Tree64<ushort>.TryBuildTopDownBatch(levels, ref sampler, buf, out int wSeq1));
        Assert.True(new Tree64Span<ushort>(buf.AsSpan(0, wSeq1)).IsWellFormed());
        new Tree64Span<ushort>(buf.AsSpan(0, wSeq1)).CopyTo(d1);
        Assert.Equal(refDense, d1);

        Assert.True(Tree64<ushort>.TryBuildTopDownBatchParallel(levels, sampler, buf, out int wPar2, Tree64BuildOptions.FormatV2));
        Assert.Equal(Tree64FormatVersion.V2, new Tree64Span<ushort>(buf.AsSpan(0, wPar2)).EncodingVersion);
        Assert.True(new Tree64Span<ushort>(buf.AsSpan(0, wPar2)).IsWellFormed());
        new Tree64Span<ushort>(buf.AsSpan(0, wPar2)).CopyTo(d2);
        Assert.Equal(refDense, d2);

        var wordBuf = new uint[(buf.Length + 3) / 4];
        Assert.True(Tree64<ushort>.TryBuildTopDownBatch(levels, ref sampler, wordBuf.AsSpan(), out int ww1, Tree64BuildOptions.FormatV2));
        Assert.True(new Tree64Span<ushort>(MemoryMarshal.AsBytes(wordBuf.AsSpan(0, ww1))).IsWellFormed());
        Assert.True(Tree64<ushort>.TryBuildTopDownBatchParallel(levels, () => sampler, wordBuf.AsSpan(), out int ww2, Tree64BuildOptions.FormatV2));
        Assert.True(new Tree64Span<ushort>(MemoryMarshal.AsBytes(wordBuf.AsSpan(0, ww2))).IsWellFormed());

        // Undersized destination must return false
        Assert.False(Tree64<ushort>.TryBuildTopDownBatch(levels, ref sampler, buf.AsSpan(0, 8), out int wSmall));
        Assert.Equal(0, wSmall);
        Assert.False(Tree64<ushort>.TryBuildTopDownBatchParallel(levels, sampler, buf.AsSpan(0, 8), out int wSmallPar, Tree64BuildOptions.FormatV2));
        Assert.Equal(0, wSmallPar);

        // ForceLeafMixed: verify BuildBrick4x4x4Leaf collapses empty & uniform bricks automatically
        var forcedSampler = sampler;
        forcedSampler.ForceLeafMixed = true;
        var forced = new Tree64<ushort>(levels);
        forced.BuildTopDownBatchParallel(forcedSampler, Tree64BuildOptions.FormatV2);
        Assert.True(forced.AsSpan().IsWellFormed());
        forced.CopyTo(d2);
        Assert.Equal(refDense, d2);
    }

    [Fact]
    public void BatchSampler_ByteUIntEmptyUniformAndZeroSteadyStateAlloc()
    {
        // Byte & UInt (including non-generic Tree64 overloads)
        var byteSampler = new SphereBatchSampler<byte>
        {
            CenterX = 8f, CenterY = 8f, CenterZ = 8f, Radius = 5.5f, InsideMaterial = 7
        };
        var tb = new Tree64<byte>(4); tb.BuildTopDownBatchParallel(byteSampler, Tree64BuildOptions.FormatV2);
        var tbRef = new Tree64<byte>(4); tbRef.BuildTopDown(ref byteSampler);
        var bOut = new byte[4096]; var bRef = new byte[4096];
        tb.CopyTo(bOut); tbRef.CopyTo(bRef);
        Assert.Equal(bRef, bOut);

        var u32Sampler = new SphereBatchSampler<uint>
        {
            CenterX = 32f, CenterY = 32f, CenterZ = 32f, Radius = 21.5f, InsideMaterial = 0x12345678u
        };
        var tu = new Tree64(6); tu.BuildTopDownBatchParallel(u32Sampler, Tree64BuildOptions.FormatV2);
        var tuRef = new Tree64(6); tuRef.BuildTopDown(ref u32Sampler);
        Assert.Equal(Tree64FormatVersion.V2, tu.EncodingVersion);
        Assert.True(tu.AsSpan().IsWellFormed());
        var uOut = new uint[64 * 64 * 64]; var uRef = new uint[64 * 64 * 64];
        tu.CopyTo(uOut); tuRef.CopyTo(uRef);
        Assert.Equal(uRef, uOut);

        // Empty & Uniform roots
        var emptySampler = new SphereBatchSampler<uint> { CenterX = -100f, CenterY = -100f, CenterZ = -100f, Radius = 1f, InsideMaterial = 9u };
        var te = new Tree64(6); te.BuildTopDownBatchParallel(emptySampler, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64StorageKind.Empty, te.AsSpan().StorageKind);
        Assert.True(te.AsSpan().IsWellFormed());

        var unifSampler = new SphereBatchSampler<uint> { CenterX = 32f, CenterY = 32f, CenterZ = 32f, Radius = 200f, InsideMaterial = 99u };
        var tun = new Tree64(6); tun.BuildTopDownBatchParallel(unifSampler, Tree64BuildOptions.FormatV2);
        Assert.Equal(Tree64StorageKind.Uniform, tun.AsSpan().StorageKind);
        Assert.Equal(99u, tun.Get(12, 34, 56));
        Assert.True(tun.AsSpan().IsWellFormed());

        // Zero steady-state allocation on sequential TryBuildTopDownBatch
        var s16 = new SphereBatchSampler<ushort> { CenterX = 32f, CenterY = 32f, CenterZ = 32f, Radius = 24f, InsideMaterial = 11 };
        var dst = new byte[512 * 1024];
        Assert.True(Tree64<ushort>.TryBuildTopDownBatch(6, ref s16, dst, out _));
        Assert.True(Tree64<ushort>.TryBuildTopDownBatch(6, ref s16, dst, out _));
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = Tree64<ushort>.TryBuildTopDownBatch(6, ref s16, dst, out int written);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ok);
        Assert.True(written > 0);
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void GpuShaders_FormatV2PacketLengthAndGlslExports()
    {
        // Verify all GLSL 4.60 compute shader sources are exported and well-tagged
        string[] shaders =
        {
            Tree64GpuShaders.DecodeV2ToDenseLinearGlsl,
            Tree64GpuShaders.DecodeV2ToBrick4x4x4Glsl,
            Tree64GpuShaders.BuildV2Dense64Pass1BricksGlsl,
            Tree64GpuShaders.BuildV2ProceduralSphere64Pass1Glsl,
            Tree64GpuShaders.BuildV2FromBricks64Pass2PackGlsl,
            Tree64GpuShaders.BuildV2Dense64Pass3ScatterValuesGlsl,
            Tree64GpuShaders.BuildV2ProceduralSphere64Pass3ScatterValuesGlsl,
            Tree64GpuShaders.RaycastV2BatchGlsl
        };
        foreach (string src in shaders)
        {
            Assert.Contains("#version 460", src, StringComparison.Ordinal);
            Assert.Contains("layout(local_size_x = 64", src, StringComparison.Ordinal);
            Assert.Contains("void main()", src, StringComparison.Ordinal);
        }

        // Verify layout constants match Format v2 types
        Assert.Equal(8, Tree64GpuShaders.FormatV2HeaderWordCount);
        Assert.Equal(Tree64InternalNodeV2.WordCount, Tree64GpuShaders.FormatV2InternalNodeWordCount);
        Assert.Equal(Tree64LeafNodeV2.WordCount, Tree64GpuShaders.FormatV2LeafNodeWordCount);
        Assert.Equal(65536, Tree64GpuShaders.Build64BrickMetaBytesPerChunk);
        Assert.Equal(16384, Tree64GpuShaders.Build64BrickValOffsetBytesPerChunk);

        // Verify GetEncodedByteLengthV2UInt32 / WordCount across Empty, Uniform, Tree, and V1 rejection
        var empty = new Tree64(6);
        empty.Build(new uint[64 * 64 * 64], Tree64BuildOptions.FormatV2);
        Assert.Equal(empty.EncodedLength, Tree64GpuShaders.GetEncodedByteLengthV2UInt32(empty.AsWords()));
        Assert.Equal(empty.AsWords().Length, Tree64GpuShaders.GetEncodedWordCountV2UInt32(empty.AsWords()));

        var unifArr = new uint[64 * 64 * 64]; Array.Fill(unifArr, 42u);
        var unif = new Tree64(6);
        unif.Build(unifArr, Tree64BuildOptions.FormatV2);
        Assert.Equal(unif.EncodedLength, Tree64GpuShaders.GetEncodedByteLengthV2UInt32(unif.AsWords()));

        var rich = Tree64FullConverter.Convert<uint>(CreateRichTerrain(4), 4, Tree64BuildOptions.FormatV2);
        var paddedSlot = new uint[rich.AsWords().Length + 128];
        rich.AsWords().CopyTo(paddedSlot);
        Assert.Equal(rich.EncodedLength, Tree64GpuShaders.GetEncodedByteLengthV2UInt32(paddedSlot));
        Assert.Equal(rich.AsWords().Length, Tree64GpuShaders.GetEncodedWordCountV2UInt32(paddedSlot));

        // Format v1 packets and truncated buffers must return 0
        var v1 = Tree64FullConverter.Convert<uint>(CreateRichTerrain(4), 4, Tree64BuildOptions.Default);
        Assert.Equal(0, Tree64GpuShaders.GetEncodedByteLengthV2UInt32(v1.AsWords()));
        Assert.Equal(0, Tree64GpuShaders.GetEncodedByteLengthV2UInt32(paddedSlot.AsSpan(0, 4)));
    }
}
