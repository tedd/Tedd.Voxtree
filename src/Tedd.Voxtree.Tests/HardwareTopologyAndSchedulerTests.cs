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
}
