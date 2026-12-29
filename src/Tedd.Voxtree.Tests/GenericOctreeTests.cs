using System.Runtime.InteropServices;

namespace Tedd.Voxtree.Tests;

public class GenericOctreeTests
{
    [Fact]
    public void FixedWidthBinaryIntegers_RoundTripWithoutNumericConversion()
    {
        AssertRoundTrip(new sbyte[] { -1, 0, 1, sbyte.MinValue, sbyte.MaxValue, 7, -7, 42 });
        AssertRoundTrip(new ushort[] { 0, 1, ushort.MaxValue, 42, 7, 9, 11, 13 });
        AssertRoundTrip(new int[] { int.MinValue, -1, 0, 1, int.MaxValue, 7, -7, 42 });
        AssertRoundTrip(new ulong[] { 0, 1, ulong.MaxValue, 42, 7, 9, 11, 13 });
        AssertRoundTrip(new Int128[] { Int128.MinValue, -1, 0, 1, Int128.MaxValue, 7, -7, 42 });
        AssertRoundTrip(new UInt128[] { 0, 1, UInt128.MaxValue, 42, 7, 9, 11, 13 });
    }

    [Fact]
    public void ExactWidthCustomStructs_RoundTripAtEverySupportedSize()
    {
        AssertRoundTrip(CreateValues(i => new Struct8((byte)i)));
        AssertRoundTrip(CreateValues(i => new Struct16((ushort)(i * 257))));
        AssertRoundTrip(CreateValues(i => new Struct32((uint)i * 0x0101_0101u)));
        AssertRoundTrip(CreateValues(i => new Struct64((ulong)i * 0x0101_0101_0101_0101ul)));
        AssertRoundTrip(CreateValues(i => new Struct128((ulong)i, ulong.MaxValue - (ulong)i)));
    }

    [Fact]
    public void NonPrimaryStructWidths_AreRejectedAtInitialization()
    {
        Assert.Throws<NotSupportedException>(() => new Octree<Struct24>(0));
        Assert.Throws<NotSupportedException>(() => new Octree<Struct96>(0));
        Assert.Throws<NotSupportedException>(() => new Octree<Struct192>(0));
    }

    [Fact]
    public void HeaderRejectsAReaderWithAnotherValueWidth()
    {
        var encoded = new Octree<uint>(1, new uint[] { 0, 1, 2, 3, 4, 5, 6, 7 }).Data.ToArray();

        Assert.False(OctreeSpan<ulong>.TryCreate(encoded, out _));
        Assert.Throws<FormatException>(() => new OctreeSpan<ulong>(encoded));
        Assert.Throws<FormatException>(() => Octree<ulong>.FromEncoded(encoded));
    }

    [Fact]
    public void UniformTreeAndDenseRepresentations_RoundTripCustom128BitValues()
    {
        var uniform = new Struct128[64];
        Array.Fill(uniform, new Struct128(ulong.MaxValue, 0x0123_4567_89ab_cdef));
        AssertRoundTrip(uniform);

        var sparse = new Struct128[64];
        sparse[^1] = new Struct128(1, ulong.MaxValue);
        AssertRoundTrip(sparse);

        var dense = CreateValues(i => new Struct128((ulong)i, ~(ulong)i));
        AssertRoundTrip(dense);
    }

    [Fact]
    public void PointReadsAndViewCreation_AllocateNothingAfterWarmup()
    {
        var values = Enumerable.Range(0, 64).Select(i => (ulong)i).ToArray();
        var tree = new Octree<ulong>(2, values);
        var encoded = tree.Data.ToArray();
        _ = tree.Get(1, 1, 1);
        _ = new OctreeSpan<ulong>(encoded).Get(1, 1, 1);

        var before = GC.GetAllocatedBytesForCurrentThread();
        ulong sum = 0;
        for (var i = 0; i < 10_000; i++)
        {
            sum += tree.Get(i & 3, (i >> 2) & 3, (i >> 4) & 3);
            sum += new OctreeSpan<ulong>(encoded).Get(i & 3, (i >> 2) & 3, (i >> 4) & 3);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotEqual(0ul, sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ParallelDepth6GenericBuildDecodeAndCount_AreBitExactAcrossAllWidthsAndLayouts()
    {
        AssertDepth6Parity<byte>(v => (byte)(v == 0 ? 0 : (v % 3 == 0 ? 200 + (v & 31) : 1 + (v & 63))));
        AssertDepth6Parity<ushort>(v => (ushort)(v == 0 ? 0 : (v % 5 == 0 ? 40_000 + (v & 1023) : 1 + (v & 63))));
        AssertDepth6Parity<uint>(v => v == 0 ? 0u : (v % 7 == 0 ? 100_000u + (uint)(v & 255) : 1u + (uint)(v & 63)));
        AssertDepth6Parity<ulong>(v => v == 0 ? 0ul : ((ulong)v << 24) | (uint)(v & 127));
        AssertDepth6Parity<Struct128>(v => v == 0 ? default : new Struct128((ulong)v, (ulong)(v & 3)));
    }

    [Fact]
    public void UntrustedGenericSpanCopyTo_RejectsMalformedDataWithoutModifyingDestination()
    {
        var values = new byte[64 * 64 * 64];
        for (int i = 0; i < values.Length; i += 97) values[i] = (byte)(1 + (i & 127));
        var valid = new Octree<byte>(6, values);
        var corrupted = valid.Data.ToArray();
        // Corrupt a body byte inside the tree payload so header stays valid but tree structure fails.
        corrupted[corrupted.Length - 2] ^= 0xFF;

        Assert.True(OctreeSpan<byte>.TryCreate(corrupted, out var untrusted));
        Assert.False(untrusted.IsWellFormed());

        var dst = Enumerable.Repeat((byte)0xA5, values.Length).ToArray();
        Assert.False(untrusted.TryCopyTo(dst, DenseVoxelLayout.Linear));
        Assert.All(dst, b => Assert.Equal((byte)0xA5, b));
        Assert.False(untrusted.TryCopyTo(dst, DenseVoxelLayout.Morton));
        Assert.All(dst, b => Assert.Equal((byte)0xA5, b));
    }

    private static void AssertDepth6Parity<T>(Func<int, T> map) where T : unmanaged, IEquatable<T>
    {
        const int levels = 6;
        const int side = 1 << levels;
        var linear = new T[side * side * side];
        int nonZero = 0;
        for (int x = 0; x < side; x++)
        for (int y = 0; y < side; y++)
        for (int z = 0; z < side; z++)
        {
            int h = 18 + (((x * 3 + z * 5) >> 2) & 11);
            int raw = y < h - 3 ? 1 : y < h ? 2 + ((x + z) & 15) : 0;
            T v = map(raw);
            linear[(x * side + y) * side + z] = v;
            if (!v.Equals(default)) nonZero++;
        }

        // Parallel BuildOwned must produce byte-for-byte identical version-2 output as sequential TryBuild.
        var parallelTree = new Octree<T>(levels, linear, DenseVoxelLayout.Linear);
        Assert.True(parallelTree.AsSpan().IsWellFormed());
        var seqBuf = new byte[Octree<T>.GetMaximumSize(levels)];
        Assert.True(Octree<T>.TryBuild(linear, levels, seqBuf, out int seqWritten, DenseVoxelLayout.Linear));
        Assert.True(parallelTree.Data.Span.SequenceEqual(seqBuf.AsSpan(0, seqWritten)));

        // Linear, LinearXZY, and Morton CopyTo must match exact source values.
        var decoded = new T[linear.Length];
        parallelTree.CopyTo(decoded, DenseVoxelLayout.Linear);
        Assert.Equal(linear, decoded);

        var xzy = new T[linear.Length];
        parallelTree.CopyTo(xzy, DenseVoxelLayout.LinearXZY);
        var xzyTree = new Octree<T>(levels, xzy, DenseVoxelLayout.LinearXZY);
        Assert.True(parallelTree.Data.Span.SequenceEqual(xzyTree.Data.Span));

        var morton = new T[linear.Length];
        parallelTree.CopyTo(morton, DenseVoxelLayout.Morton);
        var mortonTree = new Octree<T>(levels, morton, DenseVoxelLayout.Morton);
        Assert.True(parallelTree.Data.Span.SequenceEqual(mortonTree.Data.Span));
        Array.Clear(decoded);
        mortonTree.CopyTo(decoded, DenseVoxelLayout.Linear);
        Assert.Equal(linear, decoded);

        // 64-way GenericOctreeQueries<T>.CountMatches must match exact ground truth.
        var fullBox = new VoxelBox(0, 0, 0, side, side, side);
        Assert.Equal(nonZero, parallelTree.CountMatches(fullBox, VoxelFilter<T>.NonZero));
        Assert.Equal(linear.Length - nonZero, parallelTree.CountMatches(fullBox, VoxelFilter<T>.EqualTo(default)));
    }

    private static T[] CreateValues<T>(Func<int, T> factory) where T : unmanaged =>
        Enumerable.Range(0, 8).Select(factory).ToArray();

    private static void AssertRoundTrip<T>(T[] values) where T : unmanaged
    {
        var levels = values.Length == 8 ? 1 : 2;
        var tree = new Octree<T>(levels, values);
        var decoded = new T[values.Length];
        tree.CopyTo(decoded);

        Assert.Equal(values, decoded);
        Assert.True(tree.AsSpan().IsWellFormed());
        Assert.Equal(values[0], tree[0, 0, 0]);
        Assert.Equal(values[^1], tree[tree.SideLength - 1, tree.SideLength - 1, tree.SideLength - 1]);

        var restored = Octree<T>.FromEncoded(tree.Data.Span);
        Array.Clear(decoded);
        restored.CopyTo(decoded);
        Assert.Equal(values, decoded);

        var required = Octree<T>.GetRequiredSize(values, levels);
        var destination = new byte[required];
        Assert.True(Octree<T>.TryBuild(values, levels, destination, out var written));
        Assert.Equal(required, written);
        Assert.True(new OctreeSpan<T>(destination).IsWellFormed());
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct8(byte Value);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct16(ushort Value);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct32(uint Value);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct64(ulong Value);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct128(ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct24(byte A, byte B, byte C);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct96(ulong A, uint B);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly record struct Struct192(ulong A, ulong B, ulong C);
}
