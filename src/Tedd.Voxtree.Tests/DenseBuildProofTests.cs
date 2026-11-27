using System.Buffers.Binary;

namespace Tedd.Voxtree.Tests;

public sealed class DenseBuildProofTests
{
    [Theory]
    [InlineData(DenseVoxelLayout.Linear)]
    [InlineData(DenseVoxelLayout.Morton)]
    public void DenseSelectionAgreesWithTheBoundedTreeWriter(DenseVoxelLayout layout)
    {
        const int levels = 3;
        const int count = 512;
        const int denseBodySize = count * sizeof(uint);
        // At 204 and 205 unequal five-byte pairs, their contribution alone
        // crosses the 2,048-byte dense payload. Four-byte pairs land on a tie.
        foreach (int unequalPairs in new[] { 2, 204, 205, 256 })
        {
            var source = new uint[count];
            Array.Fill(source, 1u << 28);
            for (int i = 0; i < unequalPairs; i++)
            {
                // Ensure the probe at the midpoint also sees unequal siblings.
                int pair = i == 1 ? 128 : i == 128 ? 1 : i;
                uint minimum = unequalPairs == 256 ? 1u << 21 : 1u << 28;
                source[2 * pair] = minimum;
                source[2 * pair + 1] = minimum + 1;
            }

            var tree = new Octree(levels);
            tree.Build(source, layout);
            var generic = new Octree<uint>(levels);
            generic.Build(source, layout);
            var packet = tree.Data.ToArray();
            var typedPacket = generic.Data.ToArray();
            Assert.Equal(Octree.GetRequiredSize(source, levels, layout), packet.Length);
            Assert.Equal(Octree<uint>.GetRequiredSize(source, levels, layout), typedPacket.Length);

            // One byte below the dense maximum exercises the bounded writer.
            var buffer = new byte[denseBodySize + 2];
            bool fits = Octree.TryBuild(source, levels, buffer.AsSpan(0, buffer.Length - 1), out int size, layout);
            Assert.Equal(packet.Length < buffer.Length, fits);
            Assert.Equal(fits ? packet.Length : 0, size);
            Assert.True(Octree.TryBuild(source, levels, buffer, out size, layout));
            Assert.Equal(packet, buffer[..size]);

            var typedBuffer = new byte[denseBodySize + 3];
            bool typedFits = Octree<uint>.TryBuild(source, levels, typedBuffer.AsSpan(0, typedBuffer.Length - 1), out size, layout);
            Assert.Equal(fits, typedFits);
            Assert.Equal(typedFits ? typedPacket.Length : 0, size);
            Assert.True(Octree<uint>.TryBuild(source, levels, typedBuffer, out size, layout));
            Assert.Equal(typedPacket, typedBuffer[..size]);
            Assert.True(packet.AsSpan(2).SequenceEqual(typedPacket.AsSpan(3)));

            if (unequalPairs == 2) Assert.True(fits);
            if (unequalPairs >= 205) Assert.False(fits);
            if (!fits)
            {
                var linear = new uint[count];
                DenseVoxel.Convert(source, linear, levels, layout, DenseVoxelLayout.Linear);
                for (int i = 0; i < count; i++)
                    Assert.Equal(linear[i], BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(2 + i * sizeof(uint))));
            }
        }
    }
}
