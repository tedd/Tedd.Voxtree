using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Tedd.Voxtree.Tests;

public sealed class HardwareTopologyAndSchedulerTests
{
    [Fact]
    public void HardwareTopologyDiscoversUsableCoresAndValidL3Domains()
    {
        var topo = VoxelHardwareTopology.Current;
        Assert.True(topo.LogicalProcessorCount >= 1);
        Assert.True(topo.PhysicalCoreCount >= 1);
        Assert.True(topo.PhysicalCoreCount <= topo.LogicalProcessorCount);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && topo.L3Domains.Count > 0)
        {
            Assert.Equal(topo.L3Domains.Count - 1, topo.LastL3DomainIndex);
            foreach (var d in topo.L3Domains)
            {
                Assert.NotEqual(0UL, d.LogicalMask);
                Assert.True(d.LogicalThreadCount >= d.PhysicalCoreCount);
                Assert.True(d.PhysicalCoreCount >= 1);
                Assert.Equal(BitOperations.PopCount(d.LogicalMask), d.LogicalThreadCount);
            }

            var last = topo.L3Domains[topo.LastL3DomainIndex];
            Assert.True(topo.TryGetLastL3Confinement(last.LogicalThreadCount, out ushort group, out ulong mask));
            Assert.Equal(last.ProcessorGroup, group);
            Assert.True(BitOperations.PopCount(mask) >= last.LogicalThreadCount);
            if (topo.L3Domains.Count > 1 && last.ProcessorGroup == 0)
            {
                // Multi-CCD host: last L3 domain avoids logical CPU 0 (Core 0 DPCs).
                Assert.Equal(0UL, mask & 1UL);
            }

            // Exceeding last L3 domain capacity must report false so caller spills across L3 domains.
            Assert.False(topo.TryGetLastL3Confinement(last.LogicalThreadCount + 1, out _, out _));
        }
    }

    [Fact]
    public void PlacementModeAndDynamicLoadOptionsValidateAndRoundTrip()
    {
        var origMode = VoxelParallelOptions.PlacementMode;
        var origDop = VoxelParallelOptions.MaxDegreeOfParallelism;
        var origDyn = VoxelParallelOptions.DynamicLoadAdaptation;
        try
        {
            VoxelParallelOptions.PlacementMode = VoxelThreadPlacementMode.LastL3Confined;
            Assert.Equal(VoxelThreadPlacementMode.LastL3Confined, VoxelParallelOptions.PlacementMode);
            VoxelParallelOptions.PlacementMode = VoxelThreadPlacementMode.Unpinned;
            Assert.Equal(VoxelThreadPlacementMode.Unpinned, VoxelParallelOptions.PlacementMode);
            VoxelParallelOptions.PlacementMode = VoxelThreadPlacementMode.Adaptive;
            Assert.Equal(VoxelThreadPlacementMode.Adaptive, VoxelParallelOptions.PlacementMode);

            VoxelParallelOptions.MaxDegreeOfParallelism = 4;
            Assert.Equal(4, VoxelParallelOptions.MaxDegreeOfParallelism);
            VoxelParallelOptions.MaxDegreeOfParallelism = 0;
            Assert.Equal(0, VoxelParallelOptions.MaxDegreeOfParallelism);

            VoxelParallelOptions.DynamicLoadAdaptation = false;
            Assert.False(VoxelParallelOptions.DynamicLoadAdaptation);
            VoxelParallelOptions.DynamicLoadAdaptation = true;
            Assert.True(VoxelParallelOptions.DynamicLoadAdaptation);

            Assert.Throws<ArgumentOutOfRangeException>(() => VoxelParallelOptions.MaxDegreeOfParallelism = -1);
            Assert.Throws<ArgumentOutOfRangeException>(() => VoxelParallelOptions.PlacementMode = (VoxelThreadPlacementMode)99);
        }
        finally
        {
            VoxelParallelOptions.PlacementMode = origMode;
            VoxelParallelOptions.MaxDegreeOfParallelism = origDop;
            VoxelParallelOptions.DynamicLoadAdaptation = origDyn;
        }
    }

    [Fact]
    public void BuildWorkerAffinitiesRespectsLastL3FirstL3UnpinnedAndSpillover()
    {
        var topo = VoxelHardwareTopology.Current;
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || topo.L3Domains.Count == 0)
            return;

        var first = topo.L3Domains[0];
        var last = topo.L3Domains[topo.LastL3DomainIndex];
        int totalWorkers = Math.Max(1, topo.LogicalProcessorCount - 1);

        var unpinned = topo.BuildWorkerAffinities(totalWorkers, VoxelThreadPlacementMode.Unpinned);
        Assert.All(unpinned, slot => Assert.Equal(0UL, slot.Mask));

        var lastConfined = topo.BuildWorkerAffinities(totalWorkers, VoxelThreadPlacementMode.LastL3Confined);
        int expectedLastCount = Math.Min(totalWorkers, topo.IsHybrid ? last.HighEfficiencyThreadCount : last.LogicalThreadCount);
        for (int i = 0; i < expectedLastCount; i++)
        {
            Assert.Equal(last.ProcessorGroup, lastConfined[i].Group);
            if (topo.L3Domains.Count > 1 && last.ProcessorGroup == 0)
                Assert.Equal(0UL, lastConfined[i].Mask & 1UL);
        }

        var firstConfined = topo.BuildWorkerAffinities(totalWorkers, VoxelThreadPlacementMode.FirstL3Confined);
        int expectedFirstCount = Math.Min(totalWorkers, first.LogicalThreadCount);
        for (int i = 0; i < expectedFirstCount; i++)
        {
            Assert.Equal(first.ProcessorGroup, firstConfined[i].Group);
            Assert.Equal(first.LogicalMask, firstConfined[i].Mask);
        }

        // Adaptive places primary workers on last L3 first and spills across earlier domains when exceeding last L3.
        var adaptive = topo.BuildWorkerAffinities(totalWorkers, VoxelThreadPlacementMode.Adaptive);
        int primaryLast = Math.Min(totalWorkers, last.PhysicalCoreCount);
        for (int i = 0; i < primaryLast; i++)
        {
            Assert.Equal(last.ProcessorGroup, adaptive[i].Group);
            if (topo.L3Domains.Count > 1 && last.ProcessorGroup == 0)
                Assert.Equal(0UL, adaptive[i].Mask & 1UL);
        }
    }

    [Fact]
    public void ParallelOctreeBuildAndDenseConvertAreBitExactVsSequential()
    {
        const int levels = 6;
        int side = 1 << levels;
        var dense = new uint[side * side * side];
        for (int x = 0; x < side; x++)
        for (int y = 0; y < side; y++)
        for (int z = 0; z < side; z++)
            dense[(x * side + y) * side + z] = (uint)((x < 24 && y < 24) ? 5 : ((x ^ y ^ z) & 15));

        var origDop = VoxelParallelOptions.MaxDegreeOfParallelism;
        try
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = 1;
            var seqTree = new Octree(levels, dense, DenseVoxelLayout.Linear);
            var seqMorton = new uint[dense.Length];
            DenseVoxel.Convert(dense, seqMorton, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Morton);
            var seqTreeMorton = new Octree(levels, seqMorton, DenseVoxelLayout.Morton);
            var seqDecoded = new uint[dense.Length];
            seqTree.CopyTo(seqDecoded, DenseVoxelLayout.Linear);

            VoxelParallelOptions.MaxDegreeOfParallelism = 0;
            var parTree = new Octree(levels, dense, DenseVoxelLayout.Linear);
            var parMorton = new uint[dense.Length];
            DenseVoxel.Convert(dense, parMorton, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Morton);
            var parTreeMorton = new Octree(levels, parMorton, DenseVoxelLayout.Morton);
            var parDecoded = new uint[dense.Length];
            parTree.CopyTo(parDecoded, DenseVoxelLayout.Linear);

            Assert.True(seqTree.Data.Span.SequenceEqual(parTree.Data.Span));
            Assert.True(seqTreeMorton.Data.Span.SequenceEqual(parTreeMorton.Data.Span));
            Assert.True(seqMorton.AsSpan().SequenceEqual(parMorton.AsSpan()));
            Assert.True(seqDecoded.AsSpan().SequenceEqual(parDecoded.AsSpan()));
        }
        finally
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = origDop;
        }
    }

    [Fact]
    public void SchedulerHandlesNestedParallelWorkAndPropagatesExceptionsCleanly()
    {
        var origDop = VoxelParallelOptions.MaxDegreeOfParallelism;
        try
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = 0;
            var src = new uint[64 * 64 * 64];
            for (int i = 0; i < src.Length; i++) src[i] = (uint)(i & 31);

            // Nested invocation from ThreadPool / parallel callers must never deadlock.
            Parallel.For(0, 4, _ =>
            {
                var dst = new uint[src.Length];
                DenseVoxel.Convert(src, dst, 6, DenseVoxelLayout.Linear, DenseVoxelLayout.LinearXZY);
                Assert.Equal(src[0], dst[0]);
            });

            // Exception propagation inside VoxelWorkScheduler must surface cleanly and leave pool healthy.
            Assert.Throws<InvalidOperationException>(() =>
                VoxelWorkScheduler.Execute(8, VoxelWorkProfile.ComputeHeavy, idx =>
                {
                    if (idx == 5) throw new InvalidOperationException("intentional test error");
                }));

            int sum = 0;
            VoxelWorkScheduler.Execute(16, VoxelWorkProfile.ComputeHeavy, idx => Interlocked.Add(ref sum, idx));
            Assert.Equal(120, sum);
        }
        finally
        {
            VoxelParallelOptions.MaxDegreeOfParallelism = origDop;
        }
    }

    [Fact]
    public async Task OctreeWorldAndDeferredStoreConcurrentStressPreservesConsistency()
    {
        using var world = new OctreeWorld(10, 5, 1, 16, initiallyEmpty: true);
        var chunkA = OctreeChunk.FromUniform(5, [13u]);
        var chunkB = OctreeChunk.FromUniform(5, [29u]);
        for (int x = 0; x < 2; x++)
        for (int y = 0; y < 2; y++)
        for (int z = 0; z < 2; z++)
            world.LoadChunk(x, y, z, chunkA);

        int failures = 0;
        var tasks = new Task[12];
        for (int r = 0; r < 10; r++)
        {
            int rid = r;
            tasks[r] = Task.Run(() =>
            {
                for (int i = 0; i < 4000; i++)
                {
                    uint v = world.Get(0, (i + rid) & 63, (i * 3) & 63, (i * 7) & 63);
                    if (v != 13u && v != 29u) Interlocked.Increment(ref failures);
                }
            });
        }
        for (int w = 0; w < 2; w++)
        {
            int wid = w;
            tasks[10 + w] = Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                    world.LoadChunk((i + wid) & 1, (i >> 1) & 1, wid & 1, (i & 1) == 0 ? chunkA : chunkB);
            });
        }
        await Task.WhenAll(tasks);
        Assert.Equal(0, failures);

        using var store = new DeferredChunkStore(capacity: 256);
        var baseChunk = OctreeChunk.FromUniform(5, [1u, 2u]);
        for (int i = 0; i < 32; i++)
            store.SetChunk(new ChunkAddress(0, i, 0, 0), baseChunk);

        Parallel.For(0, 32, chunkIdx =>
        {
            var addr = new ChunkAddress(0, chunkIdx, 0, 0);
            for (int k = 0; k < 64; k++)
            {
                uint val = (uint)(100 + chunkIdx * 7 + k);
                store.Set(addr, 0, k & 31, (k >> 3) & 31, 0, val);
                Assert.Equal(val, store.Get(addr, 0, k & 31, (k >> 3) & 31, 0));
            }
        });
        Assert.Equal(32, store.PendingRepackageCount);
        Assert.Equal(32, store.Repackage());
        Assert.Equal(0, store.PendingRepackageCount);
    }
}
