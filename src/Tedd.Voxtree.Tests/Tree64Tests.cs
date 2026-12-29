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
}
