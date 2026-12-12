using BenchmarkDotNet.Attributes;

namespace Tedd.Voxtree.Benchmark.Tests;

/// <summary>Snapshot I/O for a center chunk and its six face neighbors.</summary>
[MemoryDiagnoser]
public class FluidChannelBatch
{
    private const int Levels = 5;
    private const int Side = 1 << Levels;
    private const int Count = Side * Side * Side;
    private const int Channels = 9;
    private const DenseVoxelLayout Layout = DenseVoxelLayout.Morton;
    private readonly OctreeChunk<byte>[] _source = new OctreeChunk<byte>[7];
    private readonly OctreeChunk<byte>[] _published = new OctreeChunk<byte>[7];
    private readonly byte[][] _work = new byte[7][];

    [GlobalSetup]
    public void Setup()
    {
        for (var slot = 0; slot < _source.Length; slot++)
        {
            var data = new byte[Count * Channels];
            _work[slot] = new byte[data.Length];
            for (var x = 0; x < Side; x++)
            for (var y = 0; y < Side; y++)
            for (var z = 0; z < Side; z++)
            {
                var index = DenseVoxel.GetIndex(x, y, z, Levels, Layout);
                var height = 10 + slot + (x + z) / 8;
                data[index] = (byte)(y < height ? 255 : y == height ? 1 + (x * 17 + z * 31) % 254 : 0);
                data[Count + index] = (byte)(y > height ? 80 + y / 2 : 0);
            }
            _source[slot] = OctreeChunk<byte>.FromDense(Levels, Channels, data, Layout);
        }
    }

    [Benchmark]
    public void CaptureAndPublish()
    {
        for (var slot = 0; slot < _source.Length; slot++)
        {
            var source = _source[slot];
            var data = _work[slot];
            source.CopyBlockTo(0, 0, 0, Levels, data, Layout);
            var index = DenseVoxel.GetIndex(0, 10 + slot, 0, Levels, Layout);
            data[index] = 0;
            data[Count + index] = 1;
            _published[slot] = source.WithDenseChannel(0, data.AsSpan(0, Count), Layout)
                .WithDenseChannel(1, data.AsSpan(Count, Count), Layout);
        }
    }
}
