// DotNetLab 1.2.0 scaffold, net11.0, Tedd.Voxtree 2.0.39. Replace the scaffold's Program.cs.
// Each comparison uses 12 randomized pairs and four warmups. The CSV summarizes each arm.
using System.Runtime.CompilerServices;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Harness;
using Tedd.Voxtree;

var registry = new ScenarioRegistry();
foreach (int levels in new[] { 3, 5 })
{
    registry.Register(new MaskedScan(levels, false));
    registry.Register(new MaskedScan(levels, true));
}
registry.Register(new FluidSnapshots());

using var stop = new CancellationTokenSource();
var host = new HarnessHost(registry, args.Single());
var listen = host.ListenAsync(stop.Token);
Console.WriteLine(Wire.Serialize(new { pid = host.Target.ProcessId, target_id = host.Target.Id }));
Console.ReadLine();
stop.Cancel();
await listen;

sealed class MaskedScan : ISynchronousScenario
{
    readonly int side, width, expected;
    readonly uint[] data;
    readonly Octree tree;
    readonly Octree<uint> generic;
    readonly VoxelBox box;
    readonly VoxelFilter mask = VoxelFilter.Masked(15, 7);
    readonly VoxelFilter<uint> genericMask = VoxelFilter<uint>.Masked(15, 7);
    string variant = "";
    long total, target;

    public MaskedScan(int levels, bool strided)
    {
        side = 1 << levels;
        width = strided ? side - 1 : side;
        box = new VoxelBox(0, 0, 0, side, side, width);
        data = new uint[side * side * side];
        uint state = 0xA341316Cu ^ ((uint)levels * 0x9E3779B9u) ^ unchecked(2u * 0x85EBCA6Bu);
        for (int i = 0; i < data.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = i == 0 ? 7u : state & 0x3FFFFFFFu;
            if (i % side < width && data[i] % 16 == 7) expected++;
        }
        tree = new Octree(levels);
        tree.Build(data);
        generic = new Octree<uint>(levels, data);
        if (tree.EncodedLength != data.Length * 4 + 2 || generic.EncodedLength != data.Length * 4 + 3)
            throw new InvalidOperationException("Expected dense storage.");
    }

    public ScenarioDescriptor Describe() => new($"mask-{side}-{width}", "1", $"random30-{side}-{width}",
        ResetLevel.LogicalState, ThreadAffinity.Any, false, "One masked count.",
        ["array", "octree", "generic"]);
    public void Prepare(ScenarioContext context) => variant = context.Variant;
    public void Reset(ResetContext context) => total = 0;
    public void Cleanup() { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    int ArrayCount()
    {
        int count = 0;
        if (width == side)
        {
            foreach (uint value in data)
                if ((value & 15) == 7) count++;
        }
        else
        {
            for (int row = 0; row < data.Length; row += side)
                for (int z = 0; z < width; z++)
                    if ((data[row + z] & 15) == 7) count++;
        }
        return count;
    }

    public long ExecuteBatch(int operationCount)
    {
        long sum = 0;
        switch (variant)
        {
            case "array":
                for (int i = 0; i < operationCount; i++) sum += ArrayCount();
                break;
            case "octree":
                for (int i = 0; i < operationCount; i++) sum += tree.CountMatches(box, mask);
                break;
            case "generic":
                for (int i = 0; i < operationCount; i++) sum += generic.CountMatches(box, genericMask);
                break;
            default: throw new InvalidOperationException();
        }
        total = sum;
        target = (long)expected * operationCount;
        return operationCount;
    }

    public ValidationResult Validate() => total == target ? new(true) : new(false, "Count mismatch.");
}

sealed class FluidSnapshots : ISynchronousScenario
{
    const int Slots = 7, Channels = 9, Count = 32 * 32 * 32;
    const DenseVoxelLayout Layout = DenseVoxelLayout.Morton;
    readonly byte[][] original = new byte[Slots][], expected = new byte[Slots][], work = new byte[Slots][];
    readonly byte[][][] arrays = new byte[Slots][][], published = new byte[Slots][][];
    readonly OctreeChunk<byte>[] chunks = new OctreeChunk<byte>[Slots], result = new OctreeChunk<byte>[Slots];
    readonly byte[] decoded = new byte[Channels * Count];
    bool useArray;

    public FluidSnapshots()
    {
        for (int s = 0; s < Slots; s++)
        {
            var data = original[s] = new byte[Channels * Count];
            work[s] = new byte[data.Length];
            for (int x = 0; x < 32; x++)
            for (int y = 0; y < 32; y++)
            for (int z = 0; z < 32; z++)
            {
                int i = DenseVoxel.GetIndex(x, y, z, 5, Layout);
                int h = 10 + s + (x + z) / 8;
                data[i] = (byte)(y < h ? 255 : y == h ? 1 + (x * 17 + z * 31) % 254 : 0);
                data[Count + i] = (byte)(y > h ? 80 + y / 2 : 0);
            }
            arrays[s] = new byte[Channels][];
            for (int c = 0; c < Channels; c++) arrays[s][c] = data.AsSpan(c * Count, Count).ToArray();
            chunks[s] = OctreeChunk<byte>.FromDense(5, Channels, data, Layout);
            expected[s] = (byte[])data.Clone();
            int cell = DenseVoxel.GetIndex(0, 10 + s, 0, 5, Layout);
            expected[s][cell] = 0;
            expected[s][Count + cell] = 1;
        }
    }

    public ScenarioDescriptor Describe() => new("fluid-32", "1", "surface-seven-nine-two",
        ResetLevel.LogicalState, ThreadAffinity.Any, false, "One seven-chunk snapshot batch.",
        ["array", "voxtree"]);
    public void Prepare(ScenarioContext context) => useArray = context.Variant == "array";
    public void Reset(ResetContext context) { }
    public void Cleanup() { }

    public long ExecuteBatch(int operationCount)
    {
        for (int n = 0; n < operationCount; n++)
        for (int s = 0; s < Slots; s++)
        {
            var data = work[s];
            if (useArray)
            {
                for (int c = 0; c < Channels; c++) arrays[s][c].CopyTo(data, c * Count);
            }
            else chunks[s].CopyBlockTo(0, 0, 0, 5, data, Layout);

            int cell = DenseVoxel.GetIndex(0, 10 + s, 0, 5, Layout);
            data[cell] = 0;
            data[Count + cell] = 1;
            if (useArray)
            {
                var snapshot = (byte[][])arrays[s].Clone();
                snapshot[0] = data.AsSpan(0, Count).ToArray();
                snapshot[1] = data.AsSpan(Count, Count).ToArray();
                published[s] = snapshot;
            }
            else
            {
                result[s] = chunks[s].WithDenseChannel(0, data.AsSpan(0, Count), Layout)
                    .WithDenseChannel(1, data.AsSpan(Count, Count), Layout);
            }
        }
        return operationCount;
    }

    public ValidationResult Validate()
    {
        for (int s = 0; s < Slots; s++)
        {
            if (!work[s].AsSpan().SequenceEqual(expected[s])) return new(false, "Capture mismatch.");
            if (useArray)
            {
                for (int c = 0; c < Channels; c++)
                {
                    if (!arrays[s][c].AsSpan().SequenceEqual(original[s].AsSpan(c * Count, Count)) ||
                        !published[s][c].AsSpan().SequenceEqual(expected[s].AsSpan(c * Count, Count)))
                        return new(false, "Array snapshot mismatch.");
                }
            }
            else
            {
                chunks[s].CopyBlockTo(0, 0, 0, 5, decoded, Layout);
                if (!decoded.AsSpan().SequenceEqual(original[s])) return new(false, "Source changed.");
                result[s].CopyBlockTo(0, 0, 0, 5, decoded, Layout);
                if (!decoded.AsSpan().SequenceEqual(expected[s])) return new(false, "Snapshot mismatch.");
            }
        }
        return new(true);
    }
}
