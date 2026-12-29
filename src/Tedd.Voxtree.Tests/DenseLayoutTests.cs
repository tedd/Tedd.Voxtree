namespace Tedd.Voxtree.Tests;

public class DenseLayoutTests
{
    private static readonly DenseVoxelLayout[] Layouts = Enum.GetValues<DenseVoxelLayout>().Distinct().ToArray();

    [Fact]
    public void LeafTokensRespectEveryStrideAndVarintBoundary()
    {
        uint[] values = [0, 1, 2, 3, 4, 5, 6, 127];
        for (var position = -1; position < values.Length; position++)
        {
            var source = (uint[])values.Clone();
            if (position >= 0)
                source[position] = 128;
            var tree = Octree.FromEncoded(new Octree(1, source).Data.Span);
            foreach (var layout in Layouts)
            {
                var output = new uint[9];
                Array.Fill(output, uint.MaxValue);
                tree.CopyTo(output, layout);
                for (var i = 0; i < 8; i++)
                    Assert.Equal(source[i], output[Offset(layout, i >> 2, (i >> 1) & 1, i & 1, 2)]);
                Assert.Equal(uint.MaxValue, output[8]);
            }
        }
    }

    [Fact]
    public void ExpandingSingleByteLeavesDoesNotAllocate()
    {
        var source = new uint[32 * 32 * 32];
        var random = new Random(912);
        for (var i = 0; i < source.Length; i++)
            source[i] = (uint)random.Next(16);

        var tree = new Octree(5, source);
        var output = new uint[source.Length];
        tree.CopyTo(output);
        var before = GC.GetAllocatedBytesForCurrentThread();
        tree.CopyTo(output);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(source, output);
    }

    [Fact]
    public void SingleByteLeafRejectsRedundantOrUnterminatedValues()
    {
        var encoded = new Octree(1, new uint[] { 0, 1, 2, 3, 4, 5, 6, 7 }).Data.ToArray();
        var tokens = encoded.AsSpan(3, 8);
        tokens.Fill(127);
        Assert.Throws<FormatException>(() => Octree.FromEncoded(encoded));
        tokens[7] = 128;
        Assert.Throws<FormatException>(() => Octree.FromEncoded(encoded));
    }

    [Fact]
    public void OmittedLayoutKeepsXYZAndExplicitXZYMakesYContiguous()
    {
        const int xyz = 1 * 16 + 2 * 4 + 3;
        const int xzy = 1 * 16 + 3 * 4 + 2;
        Assert.Equal(xyz, DenseVoxel.GetIndex(1, 2, 3, 2));
        Assert.Equal(xyz, DenseVoxel<byte>.GetIndex(1, 2, 3, 2));
        Assert.Equal(xzy, DenseVoxel.GetIndex(1, 2, 3, 2, DenseVoxelLayout.LinearXZY));
        Assert.Equal(xzy + 1, DenseVoxel<byte>.GetIndex(1, 3, 3, 2, DenseVoxelLayout.LinearXZY));

        var values = new uint[64];
        values[xyz] = 11;
        values[xzy] = 37;
        var bytes = Array.ConvertAll(values, v => (byte)v);
        Assert.Equal(11u, new Octree(2, values).Get(1, 2, 3));
        Assert.Equal((byte)11, new Octree<byte>(2, bytes).Get(1, 2, 3));
        var tree = new Octree(2, values, DenseVoxelLayout.LinearXZY);
        var typed = new Octree<byte>(2, bytes, DenseVoxelLayout.LinearXZY);
        Assert.Equal(37u, tree.Get(1, 2, 3));
        Assert.Equal((byte)37, typed.Get(1, 2, 3));
        var output = new uint[64];
        tree.CopyTo(output);
        Assert.Equal(37u, output[xyz]);
        tree.CopyBlockTo(0, 0, 0, 2, output, DenseVoxelLayout.LinearXZY);
        Assert.Equal(values, output);
    }

    // Independent coordinate oracle. The first axis has the largest stride.
    private static int Offset(DenseVoxelLayout layout, int x, int y, int z, int side)
    {
        int plane = side * side;
        return layout switch
        {
            DenseVoxelLayout.LinearXYZ => x * plane + y * side + z,
            DenseVoxelLayout.LinearXZY => x * plane + z * side + y,
            DenseVoxelLayout.LinearYXZ => y * plane + x * side + z,
            DenseVoxelLayout.LinearYZX => y * plane + z * side + x,
            DenseVoxelLayout.LinearZXY => z * plane + x * side + y,
            DenseVoxelLayout.LinearZYX => z * plane + y * side + x,
            DenseVoxelLayout.Morton => (int)global::Tedd.MortonEncoding.Encode((uint)x, (uint)y, (uint)z),
            DenseVoxelLayout.Brick4x4x4 => side < 4
                ? x * plane + y * side + z
                : ((((x >> 2) * (side >> 2) + (y >> 2)) * (side >> 2) + (z >> 2)) << 6) | ((x & 3) << 4) | ((y & 3) << 2) | (z & 3),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };
    }

    [Fact]
    public void TypedAndRuntimeIndexesAgreeWithTheAxisContract()
    {
        Assert.Equal(0, (int)DenseVoxelLayout.Linear);
        Assert.Equal(DenseVoxelLayout.Linear, DenseVoxelLayout.LinearXYZ);
        Assert.Equal(1, (int)DenseVoxelLayout.Morton);
        Assert.Equal(8, Layouts.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex(0, 0, 0, 0, (DenseVoxelLayout)8));
        Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex(0, 0, 0, 0, (DenseVoxelLayout)(-1)));
        Check<LinearXYZ>(DenseVoxelLayout.LinearXYZ);
        Check<LinearXZY>(DenseVoxelLayout.LinearXZY);
        Check<LinearYXZ>(DenseVoxelLayout.LinearYXZ);
        Check<LinearYZX>(DenseVoxelLayout.LinearYZX);
        Check<LinearZXY>(DenseVoxelLayout.LinearZXY);
        Check<LinearZYX>(DenseVoxelLayout.LinearZYX);
        Check<MortonLayout>(DenseVoxelLayout.Morton);
        Check<Brick4x4x4Layout>(DenseVoxelLayout.Brick4x4x4);

        static void Check<TLayout>(DenseVoxelLayout layout) where TLayout : struct, IVoxelLayout
        {
            var storage = new uint[1024];
            var block = new DenseVoxelBlockSpan(storage, 3, 2, layout);
            for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
            for (var z = 0; z < 8; z++)
            {
                var index = Offset(layout, x, y, z, 8);
                Assert.Equal(index, default(TLayout).Index(x, y, z, 8));
                Assert.Equal(index, DenseVoxel.GetIndex<TLayout>(x, y, z, 3));
                Assert.Equal(index, DenseVoxel<byte>.GetIndex<TLayout>(x, y, z, 3));
                Assert.Equal(index, DenseVoxel.GetIndex(x, y, z, 3, layout));
                block[1, x, y, z] = (uint)(index + 1);
                Assert.Equal((uint)(index + 1), storage[512 + index]);
            }
            Assert.Equal(Offset(layout, 511, 127, 63, 512), DenseVoxel.GetIndex<TLayout>(511, 127, 63, 9));
            Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex<TLayout>(-1, 0, 0, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex<TLayout>(0, 8, 0, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex<TLayout>(0, 0, 8, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => DenseVoxel.GetIndex<TLayout>(0, 0, 0, -1));
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(3)] [InlineData(5)]
    public void EveryConversionMatchesCoordinatesAndPreservesGuardValues(int levels)
    {
        var side = 1 << levels;
        var count = side * side * side;
        var buffers = new Dictionary<DenseVoxelLayout, uint[]>();
        foreach (var layout in Layouts)
        {
            var values = buffers[layout] = new uint[count];
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                values[Offset(layout, x, y, z, side)] = (uint)(1 + (x * side + y) * side + z);
        }
        var output = new uint[count + 2];
        foreach (var from in Layouts)
        foreach (var to in Layouts)
        {
            Array.Fill(output, uint.MaxValue);
            DenseVoxel.Convert(buffers[from], output.AsSpan(1), levels, from, to);
            Assert.True(buffers[to].AsSpan().SequenceEqual(output.AsSpan(1, count)));
            Assert.Equal(uint.MaxValue, output[0]);
            Assert.Equal(uint.MaxValue, output[^1]);
            if (from != to)
                Assert.Throws<ArgumentException>(() => DenseVoxel.Convert(buffers[from], buffers[from], levels, from, to));
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void CanonicalEncodingAndUnalignedBlocksAreLayoutIndependent(int pattern)
    {
        var linear = SpatialQueryTests.CreateValues(pattern, 16);
        var bytes = Array.ConvertAll(linear, v => (byte)v);
        var canonical = new Octree(4, linear).Data.ToArray();
        var canonicalBytes = new Octree<byte>(4, bytes).Data.ToArray();
        foreach (var layout in Layouts)
        {
            var source = new uint[4096];
            var small = new byte[4096];
            DenseVoxel.Convert(linear, source, 4, DenseVoxelLayout.Linear, layout);
            DenseVoxel<byte>.Convert(bytes, small, 4, DenseVoxelLayout.Linear, layout);
            var tree = new Octree(4);
            var generic = new Octree<byte>(4);
            tree.Build(source, layout);
            generic.Build(small, layout);
            Assert.Equal(canonical, tree.Data.ToArray());
            Assert.Equal(canonicalBytes, generic.Data.ToArray());
            var encoded = new byte[Octree.GetRequiredSize(source, 4, layout)];
            Assert.Equal(encoded.Length, Octree.Build(source, 4, encoded, layout));
            Assert.Equal(canonical, encoded);
            var output = new uint[4096];
            var byteOutput = new byte[4096];
            tree.CopyTo(output, layout);
            generic.CopyTo(byteOutput, layout);
            Assert.Equal(source, output);
            Assert.Equal(small, byteOutput);
            Array.Clear(output);
            Array.Clear(byteOutput);
            tree.CopyBlockTo(0, 0, 0, 4, output, layout);
            generic.CopyBlockTo(0, 0, 0, 4, byteOutput, layout);
            Assert.Equal(source, output);
            Assert.Equal(small, byteOutput);
            Array.Fill(output, uint.MaxValue);
            Array.Fill(byteOutput, byte.MaxValue);
            tree.CopyBlockTo(3, 5, 7, 3, output, layout);
            generic.CopyBlockTo(3, 5, 7, 3, byteOutput, layout);
            for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
            for (var z = 0; z < 8; z++)
            {
                var i = Offset(layout, x, y, z, 8);
                var j = ((x + 3) * 16 + y + 5) * 16 + z + 7;
                Assert.Equal(linear[j], output[i]);
                Assert.Equal(bytes[j], byteOutput[i]);
            }
            Assert.Equal(uint.MaxValue, output[512]);
            Assert.Equal(byte.MaxValue, byteOutput[512]);
        }
    }

    [Fact]
    public void WorldCopiesUseTheRequestedBlockOriginAcrossChunksAndChannels()
    {
        using var world = new OctreeWorld(4, 2, 2, 8, initiallyEmpty: true);
        using var generic = new OctreeWorld<ushort>(4, 2, 2, 8, initiallyEmpty: true);
        for (var cx = 1; cx <= 2; cx++)
        for (var cy = 1; cy <= 2; cy++)
        for (var cz = 1; cz <= 2; cz++)
        {
            var data = new uint[128];
            Array.Fill(data, 42u, 0, 64);
            for (var i = 64; i < data.Length; i++)
                data[i] = (uint)(cx * 10000 + cy * 1000 + cz * 100 + i);
            world.LoadChunk(cx, cy, cz, OctreeChunk.FromDense(2, 2, data));
            generic.LoadChunk(cx, cy, cz, OctreeChunk<ushort>.FromDense(2, 2, Array.ConvertAll(data, v => (ushort)v)));
        }
        foreach (var layout in Layouts)
        {
            var output = new uint[1024];
            var other = new ushort[1024];
            world.CopyBlockTo(3, 5, 6, 3, output, layout);
            generic.CopyBlockTo(3, 5, 6, 3, other, layout);
            for (var c = 0; c < 2; c++)
            for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
            for (var z = 0; z < 8; z++)
            {
                var i = c * 512 + Offset(layout, x, y, z, 8);
                var value = world.Get(c, 3 + x, 5 + y, 6 + z);
                Assert.Equal(value, output[i]);
                Assert.Equal(value, (uint)other[i]);
            }
        }
    }
}
