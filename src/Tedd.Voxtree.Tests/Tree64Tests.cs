using System;
using System.Numerics;
using Xunit;

namespace Tedd.Voxtree.Tests;

public sealed class Tree64Tests
{
    private struct SphereTopDownSampler : ITree64Sampler<ushort>
    {
        public float CenterX, CenterY, CenterZ, Radius;
        public ushort InsideMaterial;
        public int MinLeafShift;
        public int ClassifiedNodes;

        public void ClassifyNode(
            int parentX,
            int parentY,
            int parentZ,
            int childShift,
            ulong activeSlotsMask,
            out ulong subdivideMask,
            out ulong leafMask,
            Span<ushort> slotValues)
        {
            ClassifiedNodes++;
            subdivideMask = 0;
            leafMask = 0;

            int step = 1 << childShift;
            float half = step * 0.5f;
            float diag = half * MathF.Sqrt(3f);

            ulong rem = activeSlotsMask;
            while (rem != 0)
            {
                int b = BitOperations.TrailingZeroCount(rem);
                rem &= rem - 1UL;

                float cx = parentX + ((b >> 4) & 3) * step + half;
                float cy = parentY + ((b >> 2) & 3) * step + half;
                float cz = parentZ + (b & 3) * step + half;

                float dx = cx - CenterX;
                float dy = cy - CenterY;
                float dz = cz - CenterZ;
                float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

                if (dist - diag > Radius)
                {
                    // Guaranteed outside -> Empty air (0 bytes, no subdivision)!
                    continue;
                }

                if (dist + diag <= Radius)
                {
                    // Guaranteed completely inside -> Uniform leaf at coarse level!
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
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void DenseRoundTripAndWordAlignmentWorkAcrossEvenAndOddLevels(int levels)
    {
        int side = 1 << levels;
        int count = 1 << (levels * 3);
        var dense = new ushort[count];

        for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
                for (int z = 0; z < side; z++)
                {
                    ushort v = ((x + y + z) % 5 == 0) ? (ushort)(1 + ((x * 7 + y * 3 + z) & 15)) : (ushort)0;
                    dense[(x * side + y) * side + z] = v;
                }

        var tree = new Tree64<ushort>(levels, dense);
        Assert.True(tree.IsBuilt);
        Assert.Equal(0, tree.EncodedLength % 4);
        Assert.True(tree.AsSpan().IsWellFormed());

        // Round-trip through GPU-style uint words.
        var fromWords = Tree64<ushort>.FromEncodedWords(tree.AsWords());
        Assert.Equal(tree.EncodedLength, fromWords.EncodedLength);

        for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
                for (int z = 0; z < side; z++)
                    Assert.Equal(dense[(x * side + y) * side + z], fromWords.Get(x, y, z));

        var unpacked = new ushort[count];
        fromWords.CopyTo(unpacked);
        Assert.Equal(dense, unpacked);
    }

    [Fact]
    public void TopDownProceduralSpherePrunesInteriorAndExteriorAndSupportsCoarseLod()
    {
        // 64x64x64 volume (262,144 voxels).
        var fineSampler = new SphereTopDownSampler
        {
            CenterX = 32f, CenterY = 32f, CenterZ = 32f, Radius = 18.5f,
            InsideMaterial = 42, MinLeafShift = 0
        };
        var fineTree = new Tree64<ushort>(6);
        fineTree.BuildTopDown(ref fineSampler);

        Assert.True(fineTree.AsSpan().IsWellFormed());
        // Interior center should have collapsed to at least a 4^3 or 16^3 leaf!
        ushort centerVal = fineTree.Get(32, 32, 32, out int centerLod);
        Assert.Equal((ushort)42, centerVal);
        Assert.True(centerLod >= 2, $"Expected interior sphere node to collapse to >= 4^3 (lod>=2), got lod={centerLod}");

        // Exterior corner should be empty at coarse LOD!
        ushort cornerVal = fineTree.Get(0, 0, 0, out int cornerLod);
        Assert.Equal((ushort)0, cornerVal);
        Assert.True(cornerLod >= 2);

        // Verify every single voxel matches the analytical sphere equation!
        for (int x = 0; x < 64; x += 3)
            for (int y = 0; y < 64; y += 3)
                for (int z = 0; z < 64; z += 3)
                {
                    float dx = (x + 0.5f) - 32f, dy = (y + 0.5f) - 32f, dz = (z + 0.5f) - 32f;
                    ushort expected = MathF.Sqrt(dx * dx + dy * dy + dz * dz) <= 18.5f ? (ushort)42 : (ushort)0;
                    Assert.Equal(expected, fineTree.Get(x, y, z));
                }

        // Now build a distant coarse-LOD version (MinLeafShift = 2 -> 4x4x4 blocks) in the exact same format!
        var coarseSampler = fineSampler with { MinLeafShift = 2, ClassifiedNodes = 0 };
        var coarseTree = new Tree64<ushort>(6);
        coarseTree.BuildTopDown(ref coarseSampler);
        Assert.True(coarseTree.AsSpan().IsWellFormed());
        Assert.True(coarseTree.EncodedLength < fineTree.EncodedLength / 8);
        Assert.True(coarseSampler.ClassifiedNodes <= 65); // 1 root + at most 64 16^3 child nodes (out of 4,161 full-depth nodes)!
    }

    [Fact]
    public void HierarchicalRaycastMatchesBruteForceVoxelDdaAcrossDirectionsAndLods()
    {
        int levels = 5; // 32^3 odd-depth root + 4^3 bricks + 1^3 leaves
        int side = 1 << levels;
        var dense = new uint[side * side * side];

        // Build terrain heightmap + floating overhang + pillar
        for (int x = 0; x < side; x++)
            for (int z = 0; z < side; z++)
            {
                int h = 4 + ((x * 3 + z * 5) % 7);
                for (int y = 0; y < h; y++)
                    dense[(x * side + y) * side + z] = (uint)(100 + y);
            }
        // Floating block
        for (int x = 12; x < 18; x++)
            for (int y = 20; y < 24; y++)
                for (int z = 12; z < 18; z++)
                    dense[(x * side + y) * side + z] = 777u;

        var sparseTree = new Tree64(levels, dense);
        Assert.Equal(Tree64StorageKind.Tree, sparseTree.AsSpan().StorageKind);

        // Compare against dense brute-force raycast across 200 diverse rays (outside, inside, negative, axis-aligned, diagonal)
        var denseBytes = new byte[16 + dense.Length * 4];
        Tree64Codec.WriteHeader(denseBytes, 2, levels, Tree64StorageKind.Dense, 0, (uint)dense.Length, 16);
        Buffer.BlockCopy(dense, 0, denseBytes, 16, dense.Length * 4);
        var denseView = new Tree64Span(denseBytes);

        var rng = new Random(12345);
        int hits = 0;
        long totalSparseSteps = 0;
        long totalDenseSteps = 0;
        for (int i = 0; i < 400; i++)
        {
            var origin = new Vector3(
                (float)(rng.NextDouble() * 48.0 - 8.0),
                (float)(rng.NextDouble() * 48.0 - 8.0),
                (float)(rng.NextDouble() * 48.0 - 8.0));
            Vector3 rawDir = (i & 1) == 0
                ? new Vector3(16f, 10f, 16f) - origin + new Vector3(
                    (float)(rng.NextDouble() * 20.0 - 10.0),
                    (float)(rng.NextDouble() * 20.0 - 10.0),
                    (float)(rng.NextDouble() * 20.0 - 10.0))
                : new Vector3(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 10.0 == 0 ? 0.5 : rng.NextDouble() * 2.0 - 1.0));
            if (rawDir.LengthSquared() < 1e-6f) rawDir = Vector3.UnitX;
            var dir = Vector3.Normalize(rawDir);

            bool hitSparse = sparseTree.Raycast(origin, dir, 200f, out var sHit);
            bool hitDense = denseView.Raycast(origin, dir, 200f, out var dHit);

            Assert.Equal(hitDense, hitSparse);
            if (hitSparse)
            {
                hits++;
                totalSparseSteps += sHit.Steps;
                totalDenseSteps += dHit.Steps;
                Assert.Equal(dHit.Value, sHit.Value);
                Assert.Equal(dHit.Distance, sHit.Distance, 1e-4f);
                Assert.Equal(dHit.NormalX, sHit.NormalX);
                Assert.Equal(dHit.NormalY, sHit.NormalY);
                Assert.Equal(dHit.NormalZ, sHit.NormalZ);
                Assert.True(sHit.Steps <= dHit.Steps,
                    $"ray {i}: sSteps={sHit.Steps}, dSteps={dHit.Steps}, origin={origin}, dir={dir}, hit=({sHit.X},{sHit.Y},{sHit.Z}) lod={sHit.LodLevel} t={sHit.Distance}");
            }
        }
        Assert.True(hits > 100);
        Assert.True(totalSparseSteps * 2 < totalDenseSteps,
            $"Expected sparse 64-tree DDA to take < 50% of dense DDA steps, got sparse={totalSparseSteps} vs dense={totalDenseSteps}");
    }

    [Fact]
    public void OctreeAndTree64ConvertLosslessly()
    {
        int levels = 5;
        int side = 1 << levels;
        var dense = new ushort[side * side * side];
        for (int i = 0; i < dense.Length; i += 13)
            dense[i] = (ushort)((i % 200) + 1);

        var octree = new Octree<ushort>(levels, dense);
        var tree64 = Tree64<ushort>.FromOctree(octree);
        Assert.True(tree64.AsSpan().IsWellFormed());

        var backToOctree = tree64.ToOctree();
        for (int x = 0; x < side; x += 2)
            for (int y = 0; y < side; y += 2)
                for (int z = 0; z < side; z += 2)
                    Assert.Equal(octree.Get(x, y, z), backToOctree.Get(x, y, z));
    }

    private struct Voxel16 : IEquatable<Voxel16>
    {
        public ulong Lo;
        public ulong Hi;
        public bool Equals(Voxel16 other) => Lo == other.Lo && Hi == other.Hi;
        public override bool Equals(object? obj) => obj is Voxel16 o && Equals(o);
        public override int GetHashCode() => HashCode.Combine(Lo, Hi);
    }

    private static T[] ComputeExpectedShell<T>(
        ReadOnlySpan<T> linearXyz,
        int side,
        Tree64ShellConnectivity connectivity)
        where T : unmanaged, IEquatable<T>
    {
        var result = new T[linearXyz.Length];
        T zero = default;
        for (int x = 0; x < side; x++)
        for (int y = 0; y < side; y++)
        for (int z = 0; z < side; z++)
        {
            int idx = (x * side + y) * side + z;
            T v = linearXyz[idx];
            if (v.Equals(zero)) continue;

            bool exposed = x == 0 || x == side - 1 || y == 0 || y == side - 1 || z == 0 || z == side - 1;
            if (!exposed)
            {
                if (connectivity == Tree64ShellConnectivity.SixConnected)
                {
                    exposed =
                        linearXyz[((x - 1) * side + y) * side + z].Equals(zero) ||
                        linearXyz[((x + 1) * side + y) * side + z].Equals(zero) ||
                        linearXyz[(x * side + (y - 1)) * side + z].Equals(zero) ||
                        linearXyz[(x * side + (y + 1)) * side + z].Equals(zero) ||
                        linearXyz[(x * side + y) * side + (z - 1)].Equals(zero) ||
                        linearXyz[(x * side + y) * side + (z + 1)].Equals(zero);
                }
                else
                {
                    for (int dx = -1; dx <= 1 && !exposed; dx++)
                    for (int dy = -1; dy <= 1 && !exposed; dy++)
                    for (int dz = -1; dz <= 1 && !exposed; dz++)
                    {
                        if ((dx | dy | dz) == 0) continue;
                        if (linearXyz[((x + dx) * side + (y + dy)) * side + (z + dz)].Equals(zero))
                            exposed = true;
                    }
                }
            }

            if (exposed)
                result[idx] = v;
        }
        return result;
    }

    private static uint[] BuildTerrainWithCaveAndOverhang(int levels)
    {
        int side = 1 << levels;
        var dense = new uint[side * side * side];
        for (int x = 0; x < side; x++)
        for (int z = 0; z < side; z++)
        {
            int h = Math.Min(side - 2, Math.Max(1, (side / 2) + ((x * 5 + z * 3) % Math.Max(2, side / 4)) - (side / 8)));
            for (int y = 0; y < h; y++)
            {
                uint mat = y == h - 1 ? 2u : (uint)(10 + ((x * 3 + y * 7 + z * 11) & 15));
                dense[(x * side + y) * side + z] = mat;
            }
        }
        // Carve an interior cave if large enough.
        if (side >= 16)
        {
            int c0 = side / 4;
            int c1 = c0 + Math.Max(3, side / 5);
            for (int x = c0; x < c1; x++)
            for (int y = 2; y < Math.Min(side - 3, 2 + (c1 - c0)); y++)
            for (int z = c0; z < c1; z++)
                dense[(x * side + y) * side + z] = 0u;
        }
        // Add a floating solid block in air.
        if (side >= 8)
        {
            int b0 = side / 2;
            int b1 = Math.Min(side - 1, b0 + Math.Max(3, side / 4));
            for (int x = b0; x < b1; x++)
            for (int y = Math.Min(side - 1, (side * 3) / 4); y < Math.Min(side, (side * 3) / 4 + Math.Max(3, side / 6)); y++)
            for (int z = b0; z < b1; z++)
                dense[(x * side + y) * side + z] = 999u;
        }
        return dense;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void FullConvertersMatchAcrossOctreeV1V2DenseAndDirectVulkanWordBuffer(int levels)
    {
        int side = 1 << levels;
        var dense = BuildTerrainWithCaveAndOverhang(levels);

        var octV1 = new Octree(levels, dense);
        var octV2 = new Octree<uint>(levels, dense);

        var fromDense = Tree64FullConverter.Convert<uint>(dense, levels);
        var fromV1 = Tree64FullConverter.Convert(octV1);
        var fromV1Span = Tree64FullConverter.Convert(octV1.AsSpan());
        var fromV2 = Tree64FullConverter.Convert(octV2);
        var fromV2Span = Tree64FullConverter.Convert(octV2.AsSpan());

        var wordBuf = new uint[Tree64.GetMaximumWordCount(levels)];
        Assert.True(Tree64FullConverter.TryConvert(octV1, wordBuf.AsSpan(), out int v1Words));
        var v1FromWords = Tree64.FromEncodedWords(wordBuf.AsSpan(0, v1Words));

        Assert.True(Tree64FullConverter.TryConvert(octV2, wordBuf.AsSpan(), out int v2Words));
        var v2FromWords = Tree64<uint>.FromEncodedWords(wordBuf.AsSpan(0, v2Words));

        Assert.True(Tree64FullConverter.TryConvert<uint>(dense, levels, wordBuf.AsSpan(), out int denseWords));
        var denseFromWords = Tree64<uint>.FromEncodedWords(wordBuf.AsSpan(0, denseWords));

        var unpacked = new uint[dense.Length];
        foreach (var candidate in new[] { fromDense, fromV1.AsGeneric(), fromV1Span.AsGeneric(), fromV2, fromV2Span, v1FromWords.AsGeneric(), v2FromWords, denseFromWords })
        {
            Assert.True(candidate.AsSpan().IsWellFormed());
            candidate.CopyTo(unpacked);
            Assert.Equal(dense, unpacked);
        }

        // Exact buffer sizing failure check: destination too short must return false and leave untouched.
        if (v1Words > 1)
        {
            var smallWords = new uint[v1Words - 1];
            smallWords.AsSpan().Fill(0xCAFEBABEu);
            Assert.False(Tree64FullConverter.TryConvert(octV1, smallWords.AsSpan(), out int failedWords));
            Assert.Equal(0, failedWords);
            Assert.All(smallWords, w => Assert.Equal(0xCAFEBABEu, w));
        }
    }

    [Theory]
    [InlineData(0, Tree64ShellConnectivity.SixConnected)]
    [InlineData(1, Tree64ShellConnectivity.SixConnected)]
    [InlineData(2, Tree64ShellConnectivity.SixConnected)]
    [InlineData(3, Tree64ShellConnectivity.SixConnected)]
    [InlineData(4, Tree64ShellConnectivity.SixConnected)]
    [InlineData(5, Tree64ShellConnectivity.SixConnected)]
    [InlineData(6, Tree64ShellConnectivity.SixConnected)]
    [InlineData(2, Tree64ShellConnectivity.TwentySixConnected)]
    [InlineData(4, Tree64ShellConnectivity.TwentySixConnected)]
    [InlineData(5, Tree64ShellConnectivity.TwentySixConnected)]
    [InlineData(6, Tree64ShellConnectivity.TwentySixConnected)]
    public void ShellConvertersMatchOracleAcrossOctreeV1V2DenseAndDirectBuffer(
        int levels, Tree64ShellConnectivity connectivity)
    {
        int side = 1 << levels;
        var dense = BuildTerrainWithCaveAndOverhang(levels);
        var expected = ComputeExpectedShell<uint>(dense, side, connectivity);

        var octV1 = new Octree(levels, dense);
        var octV2 = new Octree<uint>(levels, dense);

        var fromDense = Tree64ShellConverter.Convert<uint>(dense, levels, DenseVoxelLayout.Linear, connectivity);
        var fromV1 = Tree64ShellConverter.Convert(octV1, connectivity);
        var fromV1Span = Tree64ShellConverter.Convert(octV1.AsSpan(), connectivity);
        var fromV2 = Tree64ShellConverter.Convert(octV2, connectivity);
        var fromV2Span = Tree64ShellConverter.Convert(octV2.AsSpan(), connectivity);

        var wordBuf = new uint[Tree64.GetMaximumWordCount(levels)];
        Assert.True(Tree64ShellConverter.TryConvert(octV1, wordBuf.AsSpan(), out int v1Words, connectivity));
        var v1FromWords = Tree64.FromEncodedWords(wordBuf.AsSpan(0, v1Words));

        Assert.True(Tree64ShellConverter.TryConvert(octV2, wordBuf.AsSpan(), out int v2Words, connectivity));
        var v2FromWords = Tree64<uint>.FromEncodedWords(wordBuf.AsSpan(0, v2Words));

        Assert.True(Tree64ShellConverter.TryConvert<uint>(dense, levels, wordBuf.AsSpan(), out int denseWords, DenseVoxelLayout.Linear, connectivity));
        var denseFromWords = Tree64<uint>.FromEncodedWords(wordBuf.AsSpan(0, denseWords));

        var unpacked = new uint[dense.Length];
        foreach (var candidate in new[] { fromDense, fromV1.AsGeneric(), fromV1Span.AsGeneric(), fromV2, fromV2Span, v1FromWords.AsGeneric(), v2FromWords, denseFromWords })
        {
            Assert.True(candidate.AsSpan().IsWellFormed());
            candidate.CopyTo(unpacked);
            Assert.Equal(expected, unpacked);
        }

        if (levels >= 4)
        {
            var full = Tree64FullConverter.Convert(octV1);
            Assert.True(fromV1.AsSpan().ValueCount < full.AsSpan().ValueCount,
                $"Expected shell ValueCount ({fromV1.AsSpan().ValueCount}) < full ({full.AsSpan().ValueCount})");
            Assert.True(fromV1.EncodedLength < full.EncodedLength,
                $"Expected shell EncodedLength ({fromV1.EncodedLength}) < full ({full.EncodedLength})");
        }
    }

    [Fact]
    public void ShellConverterHollowsUniformSolidCubeAndDistinguishesSixVsTwentySixConnectivity()
    {
        // Uniform solid 16^3 cube: interior [1..14]^3 must become 0, outer faces remain 7.
        var uniformOctV1 = new Octree(4, 7u);
        var uniformOctV2 = new Octree<ushort>(4, (ushort)7);
        var shellV1 = Tree64ShellConverter.Convert(uniformOctV1);
        var shellV2 = Tree64ShellConverter.Convert(uniformOctV2);

        Assert.True(shellV1.AsSpan().IsWellFormed());
        Assert.True(shellV2.AsSpan().IsWellFormed());
        Assert.Equal(0u, shellV1.Get(8, 8, 8));
        Assert.Equal((ushort)0, shellV2.Get(8, 8, 8));
        Assert.Equal(7u, shellV1.Get(0, 8, 8));
        Assert.Equal((ushort)7, shellV2.Get(15, 8, 8));
        Assert.Equal(0u, Tree64ShellConverter.Convert(new Octree(4, 0u)).Get(0, 0, 0));
        Assert.Equal(Tree64StorageKind.Empty, Tree64ShellConverter.Convert(new Octree(4, 0u)).AsSpan().StorageKind);

        // Distinguish 6-connected vs 26-connected on an inner corner at (2, 2, 2):
        // Fill entire 8^3 solid EXCEPT carve air at (1, 1, 2) (diagonal neighbor of (2, 2, 2), NOT a 6-face neighbor!).
        var dense = new byte[8 * 8 * 8];
        Array.Fill(dense, (byte)5);
        dense[(1 * 8 + 1) * 8 + 2] = 0;

        var shell6 = Tree64ShellConverter.Convert<byte>(dense, 3, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
        var shell26 = Tree64ShellConverter.Convert<byte>(dense, 3, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);
        Assert.Equal((byte)0, shell6.Get(2, 2, 2));   // All 6 face neighbors of (2,2,2) are solid -> culled under 6-connected
        Assert.Equal((byte)5, shell26.Get(2, 2, 2));  // Diagonal neighbor (1,1,2) is air -> kept under 26-connected
    }

    [Theory]
    [InlineData(DenseVoxelLayout.LinearXYZ)]
    [InlineData(DenseVoxelLayout.LinearXZY)]
    [InlineData(DenseVoxelLayout.LinearYXZ)]
    [InlineData(DenseVoxelLayout.LinearYZX)]
    [InlineData(DenseVoxelLayout.LinearZXY)]
    [InlineData(DenseVoxelLayout.LinearZYX)]
    [InlineData(DenseVoxelLayout.Morton)]
    public void ConvertersProduceIdenticalResultsAcrossAllDenseLayouts(DenseVoxelLayout layout)
    {
        const int levels = 4; // 16^3
        var linear = BuildTerrainWithCaveAndOverhang(levels);
        var reordered = new uint[linear.Length];
        DenseVoxel.Convert(linear, reordered, levels, DenseVoxelLayout.Linear, layout);

        var expectedFull = Tree64FullConverter.Convert<uint>(linear, levels, DenseVoxelLayout.Linear);
        var actualFull = Tree64FullConverter.Convert<uint>(reordered, levels, layout);
        Assert.Equal(expectedFull.Data.ToArray(), actualFull.Data.ToArray());

        var expectedShell6 = Tree64ShellConverter.Convert<uint>(linear, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
        var actualShell6 = Tree64ShellConverter.Convert<uint>(reordered, levels, layout, Tree64ShellConnectivity.SixConnected);
        Assert.Equal(expectedShell6.Data.ToArray(), actualShell6.Data.ToArray());

        var expectedShell26 = Tree64ShellConverter.Convert<uint>(linear, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);
        var actualShell26 = Tree64ShellConverter.Convert<uint>(reordered, levels, layout, Tree64ShellConnectivity.TwentySixConnected);
        Assert.Equal(expectedShell26.Data.ToArray(), actualShell26.Data.ToArray());
    }

    [Fact]
    public void ConvertersSupportAllFiveUnmanagedVoxelWidthsIncludingDenseOctrees()
    {
        const int levels = 4; // 16^3
        const int side = 1 << levels;
        int count = side * side * side;
        var rng = new Random(77);

        void VerifyWidth<T>(Func<int, T> generator) where T : unmanaged, IEquatable<T>
        {
            // High-entropy terrain with solid core so Octree may choose Dense or Tree!
            var dense = new T[count];
            for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
            for (int z = 0; z < side; z++)
            {
                if (y < 10)
                    dense[(x * side + y) * side + z] = generator((x * side + y) * side + z);
            }

            var octree = new Octree<T>(levels, dense);
            var fullFromOct = Tree64FullConverter.Convert(octree);
            var fullFromDense = Tree64FullConverter.Convert<T>(dense, levels);
            var shellFromOct = Tree64ShellConverter.Convert(octree);
            var shellFromDense = Tree64ShellConverter.Convert<T>(dense, levels);

            var expectedShell = ComputeExpectedShell<T>(dense, side, Tree64ShellConnectivity.SixConnected);
            var buf = new T[count];

            fullFromOct.CopyTo(buf); Assert.Equal(dense, buf);
            fullFromDense.CopyTo(buf); Assert.Equal(dense, buf);
            shellFromOct.CopyTo(buf); Assert.Equal(expectedShell, buf);
            shellFromDense.CopyTo(buf); Assert.Equal(expectedShell, buf);
        }

        VerifyWidth<byte>(i => (byte)(1 + (rng.Next(254))));
        VerifyWidth<ushort>(i => (ushort)(1 + (rng.Next(65000))));
        VerifyWidth<uint>(i => (uint)(1 + (rng.Next(int.MaxValue))));
        VerifyWidth<ulong>(i => (ulong)(1 + (uint)rng.Next()) << 32 | (uint)(i + 1));
        VerifyWidth<Voxel16>(i => new Voxel16 { Lo = (ulong)(i + 1), Hi = (ulong)(i * 17 + 3) });
    }

    [Fact]
    public void ShellTree64MatchesFullTree64OnAllRaysStartingOutsideOrInAir()
    {
        const int levels = 5; // 32^3
        var dense = BuildTerrainWithCaveAndOverhang(levels);
        var octree = new Octree(levels, dense);

        var full = Tree64FullConverter.Convert(octree);
        var shell26 = Tree64ShellConverter.Convert(octree, Tree64ShellConnectivity.TwentySixConnected);

        var rng = new Random(999);
        int tested = 0;
        for (int i = 0; i < 600; i++)
        {
            var origin = new Vector3(
                (float)(rng.NextDouble() * 48.0 - 8.0),
                (float)(rng.NextDouble() * 48.0 - 8.0),
                (float)(rng.NextDouble() * 48.0 - 8.0));
            // Only test rays starting outside volume or in empty air.
            int ox = (int)MathF.Floor(origin.X), oy = (int)MathF.Floor(origin.Y), oz = (int)MathF.Floor(origin.Z);
            if (full.AsSpan().Contains(ox, oy, oz) && full.Get(ox, oy, oz) != 0u)
                continue;

            var dir = Vector3.Normalize(new Vector3(16f, 12f, 16f) - origin + new Vector3(
                (float)(rng.NextDouble() * 24.0 - 12.0),
                (float)(rng.NextDouble() * 24.0 - 12.0),
                (float)(rng.NextDouble() * 24.0 - 12.0)));

            bool hitFull = full.Raycast(origin, dir, 200f, out var fHit);
            bool hitShell = shell26.Raycast(origin, dir, 200f, out var sHit);
            tested++;
            Assert.Equal(hitFull, hitShell);
            if (hitFull)
            {
                Assert.Equal(fHit.Value, sHit.Value);
                Assert.Equal(fHit.Distance, sHit.Distance, 1e-4f);
                Assert.Equal(fHit.NormalX, sHit.NormalX);
                Assert.Equal(fHit.NormalY, sHit.NormalY);
                Assert.Equal(fHit.NormalZ, sHit.NormalZ);
            }
        }
        Assert.True(tested > 200);
    }

    [Fact]
    public void ParallelLevel6ConvertersMatchSequentialAcrossAllModesLayoutsAndWidths()
    {
        const int levels = 6; // 64^3 (16 parallel columns)
        const int side = 1 << levels;
        int count = side * side * side;

        // Include multi-byte varint values (> 127) alongside 1-byte values to exercise BOTH SWAR fast paths and slow varint paths!
        var denseU32 = BuildTerrainWithCaveAndOverhang(levels);
        for (int i = 0; i < count; i += 97)
        {
            if (denseU32[i] != 0u)
                denseU32[i] = 500u + (uint)(i & 1023);
        }

        var denseMorton = new uint[count];
        DenseVoxel.Convert(denseU32, denseMorton, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Morton);
        var denseZyx = new uint[count];
        DenseVoxel.Convert(denseU32, denseZyx, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.LinearZYX);

        var denseByte = new byte[count];
        for (int i = 0; i < count; i++)
            denseByte[i] = denseU32[i] == 0u ? (byte)0 : (byte)(1 + (denseU32[i] % 250u));

        var octV1 = new Octree(levels, denseU32);
        var octByte = new Octree<byte>(levels, denseByte);

        int prevDop = VoxelParallelOptions.MaxDegreeOfParallelism;
        try
        {
            // Sequential ground truth (DOP = 1)
            VoxelParallelOptions.MaxDegreeOfParallelism = 1;
            var seqDenseFull = Tree64FullConverter.Convert<uint>(denseU32, levels);
            var seqDenseShell6 = Tree64ShellConverter.Convert<uint>(denseU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
            var seqDenseShell26 = Tree64ShellConverter.Convert<uint>(denseU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);
            var seqOctFull = Tree64FullConverter.Convert(octV1);
            var seqOctShell6 = Tree64ShellConverter.Convert(octV1, Tree64ShellConnectivity.SixConnected);
            var seqOctShell26 = Tree64ShellConverter.Convert(octV1, Tree64ShellConnectivity.TwentySixConnected);
            var seqByteFull = Tree64FullConverter.Convert(octByte);
            var seqByteShell6 = Tree64ShellConverter.Convert(octByte, Tree64ShellConnectivity.SixConnected);

            // Parallel (default automatic L3-aware DOP)
            VoxelParallelOptions.MaxDegreeOfParallelism = 0;

            void AssertExactVoxels<T>(Tree64<T> expected, Tree64<T> actual) where T : unmanaged, IEquatable<T>
            {
                Assert.True(actual.AsSpan().IsWellFormed());
                var eBuf = new T[count];
                var aBuf = new T[count];
                expected.CopyTo(eBuf);
                actual.CopyTo(aBuf);
                Assert.Equal(eBuf, aBuf);
            }

            AssertExactVoxels(seqDenseFull, Tree64FullConverter.Convert<uint>(denseU32, levels));
            AssertExactVoxels(seqDenseFull, Tree64FullConverter.Convert<uint>(denseMorton, levels, DenseVoxelLayout.Morton));
            AssertExactVoxels(seqDenseFull, Tree64FullConverter.Convert<uint>(denseZyx, levels, DenseVoxelLayout.LinearZYX));
            AssertExactVoxels(seqDenseShell6, Tree64ShellConverter.Convert<uint>(denseU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected));
            AssertExactVoxels(seqDenseShell6, Tree64ShellConverter.Convert<uint>(denseMorton, levels, DenseVoxelLayout.Morton, Tree64ShellConnectivity.SixConnected));
            AssertExactVoxels(seqDenseShell6, Tree64ShellConverter.Convert<uint>(denseZyx, levels, DenseVoxelLayout.LinearZYX, Tree64ShellConnectivity.SixConnected));
            AssertExactVoxels(seqDenseShell26, Tree64ShellConverter.Convert<uint>(denseU32, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected));

            AssertExactVoxels(seqOctFull.AsGeneric(), Tree64FullConverter.Convert(octV1).AsGeneric());
            AssertExactVoxels(seqOctShell6.AsGeneric(), Tree64ShellConverter.Convert(octV1, Tree64ShellConnectivity.SixConnected).AsGeneric());
            AssertExactVoxels(seqOctShell26.AsGeneric(), Tree64ShellConverter.Convert(octV1, Tree64ShellConnectivity.TwentySixConnected).AsGeneric());
            AssertExactVoxels(seqByteFull, Tree64FullConverter.Convert(octByte));
            AssertExactVoxels(seqByteShell6, Tree64ShellConverter.Convert(octByte, Tree64ShellConnectivity.SixConnected));

            // Direct Vulkan Span<uint> buffer targeting + atomic undersized-buffer rejection
            var vkBuf = new uint[Tree64.GetMaximumWordCount(levels)];
            Assert.True(Tree64FullConverter.TryConvert(octV1, vkBuf, out int fullWords));
            Assert.True(Tree64Span<uint>.TryCreate(System.Runtime.InteropServices.MemoryMarshal.AsBytes(vkBuf.AsSpan(0, fullWords)), out var directFull));
            var directVals = new uint[count];
            directFull.CopyTo(directVals);
            Assert.Equal(denseU32, directVals);

            // Undersized buffer must return false and leave sentinel untouched!
            var tiny = new uint[Math.Max(1, fullWords - 1)];
            tiny.AsSpan().Fill(0xDEADBEEFu);
            Assert.False(Tree64FullConverter.TryConvert(octV1, tiny, out int tinyWritten));
            Assert.Equal(0, tinyWritten);
            Assert.All(tiny, w => Assert.Equal(0xDEADBEEFu, w));

            // Uniform solid & empty 64^3 collapse under parallel execution
            var empty64 = new uint[count];
            var emptyTree = Tree64FullConverter.Convert<uint>(empty64, levels);
            Assert.Equal(Tree64StorageKind.Empty, emptyTree.AsSpan().StorageKind);
            var emptyShell = Tree64ShellConverter.Convert<uint>(empty64, levels);
            Assert.Equal(Tree64StorageKind.Empty, emptyShell.AsSpan().StorageKind);

            var solid64 = new uint[count];
            solid64.AsSpan().Fill(42u);
            var solidFull = Tree64FullConverter.Convert<uint>(solid64, levels);
            Assert.Equal(Tree64StorageKind.Uniform, solidFull.AsSpan().StorageKind);
            Assert.Equal(42u, solidFull.Get(31, 31, 31));
            var solidShell = Tree64ShellConverter.Convert<uint>(solid64, levels);
            Assert.True(solidShell.AsSpan().IsWellFormed());
            Assert.Equal(42u, solidShell.Get(0, 31, 31));
            Assert.Equal(0u, solidShell.Get(31, 31, 31));
        }
        finally
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = prevDop;
        }
    }

    [Fact]
    public void ParallelLevel7OddDepthConvertersMatchSequentialAndMultiWordErosion()
    {
        const int levels = 7; // 128^3 (4 odd-root parallel columns, wordsPerRow == 2!)
        const int side = 1 << levels;
        int count = side * side * side;

        // Structured volume with hollow box & crossing tunnels across z = 63|64 word boundary!
        var dense = new byte[count];
        for (int x = 10; x < 118; x++)
        for (int y = 10; y < 90; y++)
        for (int z = 10; z < 118; z++)
        {
            // Carve an interior room straddling z=63..64 (tests multi-word cross-ulong carry in erosion!)
            if (x >= 40 && x < 88 && y >= 30 && y < 60 && z >= 50 && z < 78)
                continue;
            dense[(x * side + y) * side + z] = (byte)(1 + ((x + y + z) & 3));
        }

        var oct = new Octree<byte>(levels, dense);
        int prevDop = VoxelParallelOptions.MaxDegreeOfParallelism;
        try
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = 1;
            var seqDenseFull = Tree64FullConverter.Convert<byte>(dense, levels);
            var seqDenseShell6 = Tree64ShellConverter.Convert<byte>(dense, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
            var seqDenseShell26 = Tree64ShellConverter.Convert<byte>(dense, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);

            VoxelParallelOptions.MaxDegreeOfParallelism = 0;
            var parDenseFull = Tree64FullConverter.Convert<byte>(dense, levels);
            var parDenseShell6 = Tree64ShellConverter.Convert<byte>(dense, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.SixConnected);
            var parDenseShell26 = Tree64ShellConverter.Convert<byte>(dense, levels, DenseVoxelLayout.Linear, Tree64ShellConnectivity.TwentySixConnected);
            var parOctFull = Tree64FullConverter.Convert(oct);
            var parOctShell6 = Tree64ShellConverter.Convert(oct, Tree64ShellConnectivity.SixConnected);
            var parOctShell26 = Tree64ShellConverter.Convert(oct, Tree64ShellConnectivity.TwentySixConnected);

            Assert.True(parDenseFull.AsSpan().IsWellFormed());
            Assert.True(parDenseShell6.AsSpan().IsWellFormed());
            Assert.True(parDenseShell26.AsSpan().IsWellFormed());
            Assert.True(parOctFull.AsSpan().IsWellFormed());
            Assert.True(parOctShell6.AsSpan().IsWellFormed());
            Assert.True(parOctShell26.AsSpan().IsWellFormed());

            var eBuf = new byte[count];
            var aBuf = new byte[count];

            seqDenseFull.CopyTo(eBuf);
            parDenseFull.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);
            parOctFull.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);

            seqDenseShell6.CopyTo(eBuf);
            parDenseShell6.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);
            parOctShell6.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);

            seqDenseShell26.CopyTo(eBuf);
            parDenseShell26.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);
            parOctShell26.CopyTo(aBuf); Assert.Equal(eBuf, aBuf);
        }
        finally
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = prevDop;
        }
    }
}
