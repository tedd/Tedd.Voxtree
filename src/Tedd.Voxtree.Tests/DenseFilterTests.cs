using System.Runtime.InteropServices;

namespace Tedd.Voxtree.Tests;

public class DenseFilterTests
{
    [Fact]
    public void MaskedCountsIncludeBothVectorGroupsAndTheLastPlane()
    {
        const int levels = 4, side = 1 << levels;
        var data = TestData.XorShift(levels);
        const uint mask = 0x80000001;
        for (var i = 0; i < data.Length; i++)
        {
            data[i] &= ~mask;
            if (i % 16 < 8 || i % 31 == 0) data[i] |= mask;
        }

        var tree = new Octree(levels, data);
        Assert.Equal(2, tree.Data.Span[1] & 3);
        var filter = VoxelFilter.Masked(mask, mask);
        for (var x = 0; x < side; x++)
        {
            var box = new VoxelBox(x, 0, 0, side, side, side);
            var expected = data.Skip(x * side * side).Count(v => (v & mask) == mask);
            Assert.Equal(expected, tree.CountMatches(box, filter));
        }
    }

    [Fact]
    public void ExactCollectionAcrossWholePlanesPreservesOffsetsAndRawBits()
    {
        const int levels = 4, side = 1 << levels;
        const uint needle = 0x7fc00031;
        var source = TestData.XorShift(levels);
        source[0] = needle;
        source[side * side] = needle;
        source[2 * side * side + 19] = needle;
        var box = new VoxelBox(1, 0, 0, 3, side, side);
        var tree = new Octree(levels, source);
        Assert.Equal(2, tree.Data.Span[1] & 3);
        Span<VoxelHit> hits = stackalloc VoxelHit[2];
        Assert.True(tree.Query(box, VoxelFilter.EqualTo(needle), hits, out var count));
        Assert.Equal(2, count);
        Assert.Equal((1, 0, 0, needle), (hits[0].X, hits[0].Y, hits[0].Z, hits[0].Value));
        Assert.Equal((2, 1, 3, needle), (hits[1].X, hits[1].Y, hits[1].Z, hits[1].Value));
        Assert.False(tree.Query(box, VoxelFilter.EqualTo(needle), hits[..1], out count));
        Assert.Equal(1, count);

        var floats = Array.ConvertAll(source, value => BitConverter.Int32BitsToSingle((int)value));
        var generic = new Octree<float>(levels, floats);
        Assert.Equal(2, generic.Data.Span[1] & 3);
        Span<VoxelHit<float>> typedHits = stackalloc VoxelHit<float>[2];
        var filter = VoxelFilter<float>.EqualTo(BitConverter.Int32BitsToSingle((int)needle));
        Assert.True(generic.Query(box, filter, typedHits, out count));
        Assert.Equal(2, count);
        Assert.Equal((2, 1, 3), (typedHits[1].X, typedHits[1].Y, typedHits[1].Z));
        Assert.Equal(needle, (uint)BitConverter.SingleToInt32Bits(typedHits[1].Value));
        Assert.False(generic.Query(box, filter, Span<VoxelHit<float>>.Empty, out count));
        Assert.Equal(0, count);
    }

    [Fact]
    public void DenseQueryPreservesRawValuesOrderAndTruncationAcrossRows()
    {
        const int side = 16;
        var values = Enumerable.Range(0, side * side * side).Select(i => 0x80000000u + (uint)i).ToArray();
        const uint nan = 0x7fc00001;
        var box = new VoxelBox(1, 2, 3, 15, 14, 13);
        var matches = new[] { (1, 2, 3), (1, 2, 12), (9, 4, 5), (14, 13, 12) };
        foreach (var (x, y, z) in matches)
            values[(x * side + y) * side + z] = nan;
        values[0] = nan;
        var plain = new Octree(4, values);
        var generic = new Octree<float>(4, MemoryMarshal.Cast<uint, float>(values.AsSpan()));
        Assert.Equal(2, plain.Data.Span[1] & 3);
        Assert.Equal(2, generic.Data.Span[1] & 3);
        var expected = BitConverter.Int32BitsToSingle((int)nan);
        for (var capacity = 0; capacity <= matches.Length + 1; capacity++)
        {
            var hits = new VoxelHit[capacity];
            var floats = new VoxelHit<float>[capacity];
            Assert.Equal(capacity >= matches.Length, plain.Query(box, VoxelFilter.EqualTo(nan), hits, out var written));
            Assert.Equal(capacity >= matches.Length, generic.Query(box, VoxelFilter<float>.EqualTo(expected), floats, out var genericWritten));
            Assert.Equal(Math.Min(capacity, matches.Length), written);
            Assert.Equal(written, genericWritten);
            for (var i = 0; i < written; i++)
            {
                Assert.Equal(matches[i], (hits[i].X, hits[i].Y, hits[i].Z));
                Assert.Equal(matches[i], (floats[i].X, floats[i].Y, floats[i].Z));
                Assert.Equal(nan, hits[i].Value);
                Assert.Equal((int)nan, BitConverter.SingleToInt32Bits(floats[i].Value));
            }
        }
        Assert.True(plain.Query(box, VoxelFilter.EqualTo(0), Span<VoxelHit>.Empty, out var noHits));
        Assert.Equal(0, noHits);
    }

    [Fact]
    public void DenseQueriesMatchScalarRawBitsAcrossWidthsAndTails()
    {
        Check<byte>();
        Check<ushort>();
        Check<uint>();
        Check<ulong>();
        Check<float>();
        Check<double>();
        Check<Raw32>();
        Check<Raw128>();
    }

    private static void Check<T>() where T : unmanaged
    {
        const int side = 8;
        var values = new T[side * side * side];
        var bytes = MemoryMarshal.AsBytes(values.AsSpan());
        new Random(9182).NextBytes(bytes);
        for (var i = 0; i < bytes.Length; i++) bytes[i] &= 0x7f;
        // Exercise zero, signed zero and NaN payloads without numeric equality.
        bytes[..Math.Min(16, bytes.Length)].Clear();
        if (typeof(T) == typeof(float))
        {
            var bits = MemoryMarshal.Cast<T, uint>(values.AsSpan());
            bits[0] = 0x80000000;
            bits[1] = 0x7fc00001;
            bits[2] = 0x7fc00002;
        }
        if (typeof(T) == typeof(double))
        {
            var bits = MemoryMarshal.Cast<T, ulong>(values.AsSpan());
            bits[0] = 0x8000000000000000;
            bits[1] = 0x7ff8000000000001;
            bits[2] = 0x7ff8000000000002;
        }
        var tree = new Octree<T>(3, values);
        Assert.Equal(2, tree.Data.Span[1] & 3); // Force coverage of the dense scan, not leaf collapse.
        var maskBytes = new byte[Marshal.SizeOf<T>()];
        Array.Fill(maskBytes, (byte)0x55);
        var mask = MemoryMarshal.Read<T>(maskBytes);
        Array.Fill(maskBytes, (byte)0xff);
        var missing = MemoryMarshal.Read<T>(maskBytes);
        var filters = new[]
        {
            VoxelFilter<T>.Any, VoxelFilter<T>.NonZero, VoxelFilter<T>.EqualTo(missing),
            VoxelFilter<T>.EqualTo(values[0]), VoxelFilter<T>.EqualTo(values[1]),
            VoxelFilter<T>.EqualTo(values[^1]), VoxelFilter<T>.NotEqualTo(values[2]),
            VoxelFilter<T>.Masked(mask, values[17]), VoxelFilter<T>.Masked(default, values[17])
        };
        for (var width = 0; width <= side; width++)
        {
            CheckBox(new VoxelBox(0, 0, 0, side, side, width)); // contiguous/full and strided
            CheckBox(new VoxelBox(1, 2, 0, 6, 7, width)); // multiple slabs and offset starts
            if (width < side) CheckBox(new VoxelBox(2, 1, 1, 5, 6, width + 1));
        }

        void CheckBox(VoxelBox box)
        {
            foreach (var filter in filters)
            {
                var count = 0;
                for (var x = box.MinX; x < box.MaxX; x++)
                for (var y = box.MinY; y < box.MaxY; y++)
                for (var z = box.MinZ; z < box.MaxZ; z++)
                    if (filter.Matches(values[(x * side + y) * side + z])) count++;
                Assert.Equal(count, tree.CountMatches(box, filter));
                Assert.Equal(count != 0, tree.Any(box, filter));
            }
        }
    }

    [Fact]
    public void UInt32QueriesMatchScalarIncludingAbsentAndLastMatches()
    {
        const int side = 8;
        var data = Enumerable.Range(0, 512).Select(i => (uint)(i * 7919 + 0x10000000)).ToArray();
        var tree = new Octree(3, data);
        Assert.Equal(2, tree.Data.Span[1] & 3);
        var filters = new[]
        {
            VoxelFilter.Any, VoxelFilter.NonZero, VoxelFilter.EqualTo(uint.MaxValue),
            VoxelFilter.NotEqualTo(data[0]), VoxelFilter.Masked(15, 7),
            VoxelFilter.Masked(0, 1), VoxelFilter.EqualTo(data[^1])
        };
        for (var width = 0; width <= side; width++)
        foreach (var filter in filters)
        {
            var box = new VoxelBox(1, 2, 0, side, side, width);
            var count = 0;
            for (var x = box.MinX; x < box.MaxX; x++)
            for (var y = box.MinY; y < box.MaxY; y++)
            for (var z = box.MinZ; z < box.MaxZ; z++)
                if (filter.Matches(data[(x * side + y) * side + z])) count++;
            Assert.Equal(count, tree.CountMatches(box, filter));
            Assert.Equal(count != 0, tree.Any(box, filter));
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Raw32 { public uint Bits; }
    [StructLayout(LayoutKind.Sequential)] private struct Raw128 { public ulong Low, High; }
}
