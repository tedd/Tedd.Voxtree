using System.Runtime.CompilerServices;

namespace Tedd.Voxtree.Benchmark;

// Keep the callers visible to DOTNET_JitDisasm while allowing the index itself to inline.
internal static class LayoutCodegen
{
    internal static void Run(int iterations)
    {
        var data = new byte[32 * 32 * 32];
        new Random(42).NextBytes(data);
        for (var i = 0; i < iterations; i++)
        {
            int x = i & 31, y = (i >> 5) & 31, z = (i >> 10) & 31;
            Check<LinearXYZ>(x, y, z, ProbeDirectXYZ(x, y, z, 32), ProbeConstXYZ(x, y, z));
            Check<LinearXZY>(x, y, z, ProbeDirectXZY(x, y, z, 32), ProbeConstXZY(x, y, z));
            Check<LinearYXZ>(x, y, z, ProbeDirectYXZ(x, y, z, 32), ProbeConstYXZ(x, y, z));
            Check<LinearYZX>(x, y, z, ProbeDirectYZX(x, y, z, 32), ProbeConstYZX(x, y, z));
            Check<LinearZXY>(x, y, z, ProbeDirectZXY(x, y, z, 32), ProbeConstZXY(x, y, z));
            Check<LinearZYX>(x, y, z, ProbeDirectZYX(x, y, z, 32), ProbeConstZYX(x, y, z));
            Check<MortonLayout>(x, y, z, ProbeDirectMorton(x, y, z, 32), ProbeConstMorton(x, y, z));
            if (ProbeDynamic(x, y, z, (DenseVoxelLayout)(i % 7)) >= data.Length)
                throw new InvalidOperationException("Index outside the block.");
            if ((i & 511) == 0 && ProbeFluidDirect(data, 1 + y % 30, 32) !=
                ProbeFluidTyped<LinearYXZ>(data, 1 + y % 30, 32))
                throw new InvalidOperationException("Neighbor sums differ.");
        }
    }

    private static void Check<TLayout>(int x, int y, int z, int direct, int constant)
        where TLayout : struct, IVoxelLayout
    {
        if (direct != constant || direct != ProbeTyped<TLayout>(x, y, z, 32) ||
            direct != ProbeChecked<TLayout>(x, y, z))
            throw new InvalidOperationException(typeof(TLayout).Name);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDynamic(int x, int y, int z, DenseVoxelLayout layout) =>
        DenseVoxel.GetIndex(x, y, z, 5, layout);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeTyped<TLayout>(int x, int y, int z, int side) where TLayout : struct, IVoxelLayout =>
        default(TLayout).Index(x, y, z, side);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeChecked<TLayout>(int x, int y, int z) where TLayout : struct, IVoxelLayout =>
        DenseVoxel.GetIndex<TLayout>(x, y, z, 5);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectXYZ(int x, int y, int z, int side) => (x * side + y) * side + z;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstXYZ(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearXYZ);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectXZY(int x, int y, int z, int side) => (x * side + z) * side + y;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstXZY(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearXZY);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectYXZ(int x, int y, int z, int side) => (y * side + x) * side + z;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstYXZ(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearYXZ);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectYZX(int x, int y, int z, int side) => (y * side + z) * side + x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstYZX(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearYZX);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectZXY(int x, int y, int z, int side) => (z * side + x) * side + y;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstZXY(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearZXY);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectZYX(int x, int y, int z, int side) => (z * side + y) * side + x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstZYX(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.LinearZYX);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeDirectMorton(int x, int y, int z, int side) => (int)global::Tedd.MortonEncoding.Encode((uint)x, (uint)y, (uint)z);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeConstMorton(int x, int y, int z) => DenseVoxel.GetIndex(x, y, z, 5, DenseVoxelLayout.Morton);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeFluidDirect(byte[] data, int y, int side)
    {
        var sum = 0;
        for (var x = 1; x < side - 1; x++)
        for (var z = 1; z < side - 1; z++)
            sum += data[(y * side + (x - 1)) * side + z] +
                   data[(y * side + (x + 1)) * side + z] +
                   data[((y - 1) * side + x) * side + z] +
                   data[((y + 1) * side + x) * side + z] +
                   data[(y * side + x) * side + (z - 1)] +
                   data[(y * side + x) * side + (z + 1)];
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeFluidTyped<TLayout>(byte[] data, int y, int side)
        where TLayout : struct, IVoxelLayout
    {
        var sum = 0;
        for (var x = 1; x < side - 1; x++)
        for (var z = 1; z < side - 1; z++)
            sum += data[default(TLayout).Index(x - 1, y, z, side)] +
                   data[default(TLayout).Index(x + 1, y, z, side)] +
                   data[default(TLayout).Index(x, y - 1, z, side)] +
                   data[default(TLayout).Index(x, y + 1, z, side)] +
                   data[default(TLayout).Index(x, y, z - 1, side)] +
                   data[default(TLayout).Index(x, y, z + 1, side)];
        return sum;
    }
}
