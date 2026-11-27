namespace Tedd.Voxtree.Tests;

public class DenseNearestSearchTests
{
    [Theory]
    [InlineData(16, 16, 16, 0, -1, -1, -1)]
    [InlineData(16, 16, 16, 1, 15, 16, 16)]
    [InlineData(16, 16, 16, int.MaxValue, 15, 16, 16)]
    [InlineData(0, 0, 0, 4, -1, -1, -1)]
    [InlineData(0, 0, 0, 5, 0, 5, 0)]
    [InlineData(31, 31, 30, int.MaxValue, 31, 31, 31)]
    [InlineData(0, 5, 0, 0, 0, 5, 0)]
    public void DenseNearestPreservesTiesRadiusAndRawValues(int x, int y, int z, int radius,
        int expectedX, int expectedY, int expectedZ)
    {
        const int side = 32;
        var values = new uint[side * side * side];
        for (var i = 0; i < values.Length; i++)
            values[i] = 0xe0000000u | (uint)i << 1;
        foreach (var (xx, yy, zz) in new[] { (16, 16, 17), (16, 16, 15), (16, 15, 16),
                     (15, 16, 16), (4, 3, 0), (0, 5, 0), (31, 31, 31) })
            values[(xx * side + yy) * side + zz] |= 1;

        var tree = new Octree(5, values);
        var wide = Array.ConvertAll(values, value => (ulong)value << 32 | value);
        var generic = new Octree<ulong>(5, wide);
        Assert.Equal(2 + values.Length * sizeof(uint), tree.AsSpan().Data.Length);
        Assert.Equal(3 + wide.Length * sizeof(ulong), generic.AsSpan().Data.Length);
        var found = tree.TryFindNearest(x, y, z, radius, VoxelFilter.Masked(1, 1), out var hit);
        var genericFound = generic.TryFindNearest(x, y, z, radius,
            VoxelFilter<ulong>.Masked(1UL << 32, 1UL << 32), out var genericHit);
        Assert.Equal(expectedX >= 0, found);
        Assert.Equal(found, genericFound);
        if (found)
        {
            var index = (expectedX * side + expectedY) * side + expectedZ;
            Assert.Equal((expectedX, expectedY, expectedZ, values[index]), (hit.X, hit.Y, hit.Z, hit.Value));
            Assert.Equal((expectedX, expectedY, expectedZ, wide[index]),
                (genericHit.X, genericHit.Y, genericHit.Z, genericHit.Value));
        }
        else
        {
            Assert.Equal(default(VoxelHit), hit);
            Assert.Equal(default(VoxelHit<ulong>), genericHit);
        }
        Assert.False(tree.TryFindNearest(x, y, z, int.MaxValue, VoxelFilter.EqualTo(0), out _));
    }
}
