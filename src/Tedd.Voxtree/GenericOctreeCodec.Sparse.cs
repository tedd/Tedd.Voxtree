using System.Buffers;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

internal static partial class GenericOctreeCodec<TStorage>
{
    // The v1 uint and v2 generic formats share a tree body and use different headers.
    internal static byte[]? BuildSparse<T>(ReadOnlySpan<byte> source, int headerSize, int levels,
        SparseVoxelEdits<T> edits, int channel) where T : unmanaged
    {
        var cursor = headerSize;
        if (!TryReadValue(source, ref cursor, out var background)) return null;
        Span<int> paths = stackalloc int[edits.Count];
        Span<TStorage> values = stackalloc TStorage[edits.Count];
        var side = 1 << levels;
        var mask = side - 1;
        var count = 0;
        for (var i = 0; i < edits.Count; i++)
        {
            if (!edits.HasValue(channel, i)) continue;
            var raw = edits.Value(channel, i);
            var value = Unsafe.As<T, TStorage>(ref raw);
            if (value.Equals(background)) continue;
            var key = edits.Key(i);
            // Tree children are numbered (x << 2) | (y << 1) | z.
            var path = DenseVoxel.Index(key & mask, (key >> levels) & mask,
                key >> (levels * 2), side, DenseVoxelLayout.Morton);
            var j = count++;
            while (j > 0 && paths[j - 1] > path)
            {
                paths[j] = paths[j - 1];
                values[j] = values[j - 1];
                j--;
            }
            paths[j] = path;
            values[j] = value;
        }

        // Each changed voxel can introduce at most one node per level.
        var capacity = headerSize + 1 + Math.Max(StorageInteger<TStorage>.MaximumVarIntBytes,
            count * levels * MaximumNodeSize);
        byte[]? rented = null;
        Span<byte> scratch = capacity <= 1024 ? stackalloc byte[capacity] :
            (rented = ArrayPool<byte>.Shared.Rent(capacity));
        try
        {
            var writer = new OctreeWriter(scratch, measureOnly: false);
            writer.Rewind(headerSize);
            var root = BuildSparseSubtree(paths[..count], values[..count], background, levels, ref writer);
            if (root.IsUniform) writer.WriteValue(root.Value);
            else writer.WriteByte((byte)(writer.Position - root.NodeOffset));
            if (writer.Position >= headerSize + (long)OctreeCodec.GetVoxelCount(levels) * ValueSize)
                return null;

            var encoded = scratch[..writer.Position];
            source[..headerSize].CopyTo(encoded);
            encoded[1] = (byte)((encoded[1] & ~StorageKindMask) |
                (byte)(root.IsUniform ? StorageKind.Uniform : StorageKind.Tree));
            return encoded.ToArray();
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static SubtreeResult BuildSparseSubtree(scoped ReadOnlySpan<int> paths,
        scoped ReadOnlySpan<TStorage> values, TStorage background, int level, ref OctreeWriter writer)
    {
        if (paths.IsEmpty) return SubtreeResult.Uniform(background);
        if (level == 0) return SubtreeResult.Uniform(values[0]);
        var shift = (level - 1) * 3;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        children.Fill(SubtreeResult.Uniform(background));
        var start = 0;
        while (start < paths.Length)
        {
            var prefix = paths[start] >> shift;
            var end = start + 1;
            while (end < paths.Length && paths[end] >> shift == prefix) end++;
            children[prefix & 7] = BuildSparseSubtree(paths[start..end], values[start..end],
                background, level - 1, ref writer);
            start = end;
        }

        // All non-background edits are distinct. A subtree can only collapse when
        // every voxel was replaced with the same storage value.
        if (paths.Length == OctreeCodec.GetVoxelCount(level))
        {
            var uniform = true;
            for (var i = 0; i < children.Length; i++)
                uniform &= children[i].IsUniform && children[i].Value.Equals(children[0].Value);
            if (uniform) return children[0];
        }
        if (!WriteNode(children, ref writer, out var result))
            throw new InvalidOperationException("The sparse octree exceeded its maximum encoded size.");
        return result;
    }
}
