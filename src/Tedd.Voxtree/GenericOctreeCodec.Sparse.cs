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

    internal static byte[]? TryPatchTree<T>(ReadOnlySpan<byte> source, int headerSize, int levels,
        SparseVoxelEdits<T> edits, int channel) where T : unmanaged
    {
        if ((StorageKind)(source[1] & StorageKindMask) != StorageKind.Tree ||
            levels < 3 || edits.Count == 0 || edits.Count > 256 ||
            edits.Count > OctreeCodec.GetVoxelCount(levels) / 32)
            return null;

        Span<int> paths = stackalloc int[edits.Count];
        Span<TStorage> values = stackalloc TStorage[edits.Count];
        var spread = OctreeCodec.Spread3;
        int mask = (1 << levels) - 1;
        int shiftX = levels * 2;
        int count = 0;
        for (int i = 0; i < edits.Count; i++)
        {
            if (!edits.HasValue(channel, i)) continue;
            var raw = edits.Value(channel, i);
            var value = Unsafe.As<T, TStorage>(ref raw);
            int key = edits.Key(i);
            int path = (int)((spread[key >> shiftX] << 2) | (spread[(key >> levels) & mask] << 1) | spread[key & mask]);
            int j = count++;
            while (j > 0 && paths[j - 1] > path)
            {
                paths[j] = paths[j - 1];
                values[j] = values[j - 1];
                j--;
            }
            paths[j] = path;
            values[j] = value;
        }
        if (count == 0) return null;

        long denseLength = headerSize + (long)OctreeCodec.GetVoxelCount(levels) * ValueSize;
        int cap = (int)Math.Min(denseLength, (long)source.Length + (long)count * levels * MaximumNodeSize + 64);
        byte[]? rented = null;
        Span<byte> scratch = cap <= 1024 ? stackalloc byte[cap] : (rented = ArrayPool<byte>.Shared.Rent(cap));
        try
        {
            var body = source[..^1];
            int rootOffset = body.Length - source[^1];
            var writer = new OctreeWriter(scratch.Slice(0, cap), measureOnly: false, limit: cap);
            writer.Rewind(headerSize);
            if (!PatchTreeSubtree(body, rootOffset, headerSize, levels, paths[..count], values[..count],
                    ref writer, out var root))
                return null;

            if (root.IsUniform)
            {
                if (!writer.WriteValue(root.Value) || writer.Position >= denseLength) return null;
            }
            else
            {
                int rootLen = writer.Position - root.NodeOffset;
                if (rootLen < MinimumNodeSize || rootLen > MaximumNodeSize || rootLen > byte.MaxValue ||
                    !writer.WriteByte((byte)rootLen) || writer.Position >= denseLength)
                    return null;
            }

            int total = writer.Position;
            var encoded = scratch[..total];
            source[..headerSize].CopyTo(encoded);
            encoded[1] = (byte)((encoded[1] & ~StorageKindMask) |
                (byte)(root.IsUniform ? StorageKind.Uniform : StorageKind.Tree));
#if NET10_0_OR_GREATER
            var output = GC.AllocateUninitializedArray<byte>(total);
#else
            var output = new byte[total];
#endif
            encoded.CopyTo(output);
            return output;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int SkipGenericNodeHeader(ReadOnlySpan<byte> body, int nodeOffset)
    {
        int cursor = nodeOffset + 1;
        for (int c = 0; c < 8; c++)
        {
            while ((sbyte)body[cursor++] < 0) { }
        }
        return cursor;
    }

    private static bool PatchTreeSubtree(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int subtreeStart,
        int level,
        scoped ReadOnlySpan<int> paths,
        scoped ReadOnlySpan<TStorage> values,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        int cursor = nodeOffset;
        byte uniformMask = body[cursor++];
        Span<TStorage> leafValues = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
        for (int c = 0; c < 8; c++)
        {
            if ((uniformMask & (1 << c)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out leafValues[c])) { result = default; return false; }
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[c])) { result = default; return false; }
        }

        int outStart = writer.Position;
        int childStart = subtreeStart;
        int editCursor = 0;
        int shift = (level - 1) * 3;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];

        for (int c = 0; c < 8; c++)
        {
            int editStart = editCursor;
            while (editCursor < paths.Length && ((paths[editCursor] >> shift) & 7) == c)
                editCursor++;
            int editLen = editCursor - editStart;

            if ((uniformMask & (1 << c)) != 0)
            {
                if (editLen == 0)
                    children[c] = SubtreeResult.Uniform(leafValues[c]);
                else if (level == 1)
                    children[c] = SubtreeResult.Uniform(values[editStart]);
                else if (!TryBuildSparseSubtree(paths.Slice(editStart, editLen), values.Slice(editStart, editLen),
                             leafValues[c], level - 1, ref writer, out children[c]))
                {
                    result = default;
                    return false;
                }
                continue;
            }

            int childNodeOffset = nodeOffset - (int)distances[c];
            int childEnd = SkipGenericNodeHeader(body, childNodeOffset);

            if (editLen == 0)
            {
                int sliceLen = childEnd - childStart;
                int dstSubStart = writer.Position;
                if (!writer.WriteBytes(body.Slice(childStart, sliceLen)))
                {
                    result = default;
                    return false;
                }
                children[c] = SubtreeResult.Node(dstSubStart + (childNodeOffset - childStart));
            }
            else if (!PatchTreeSubtree(body, childNodeOffset, childStart, level - 1,
                         paths.Slice(editStart, editLen), values.Slice(editStart, editLen),
                         ref writer, out children[c]))
            {
                result = default;
                return false;
            }

            childStart = childEnd;
        }

        if (children[0].IsUniform)
        {
            var v0 = children[0].Value;
            bool allSame = true;
            for (int c = 1; c < 8; c++)
                if (!children[c].IsUniform || !children[c].Value.Equals(v0)) { allSame = false; break; }
            if (allSame)
            {
                writer.Rewind(outStart);
                result = SubtreeResult.Uniform(v0);
                return true;
            }
        }

        return WriteNode(children, ref writer, out result);
    }

    private static bool TryBuildSparseSubtree(
        scoped ReadOnlySpan<int> paths,
        scoped ReadOnlySpan<TStorage> values,
        TStorage background,
        int level,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        if (paths.IsEmpty) { result = SubtreeResult.Uniform(background); return true; }
        if (level == 0) { result = SubtreeResult.Uniform(values[0]); return true; }

        bool anyDiff = false;
        for (int i = 0; i < values.Length; i++)
            if (!values[i].Equals(background)) { anyDiff = true; break; }
        if (!anyDiff) { result = SubtreeResult.Uniform(background); return true; }

        int outStart = writer.Position;
        int shift = (level - 1) * 3;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        children.Fill(SubtreeResult.Uniform(background));
        int start = 0;
        while (start < paths.Length)
        {
            int c = (paths[start] >> shift) & 7;
            int end = start + 1;
            while (end < paths.Length && ((paths[end] >> shift) & 7) == c) end++;
            if (!TryBuildSparseSubtree(paths.Slice(start, end - start), values.Slice(start, end - start),
                    background, level - 1, ref writer, out children[c]))
            {
                result = default;
                return false;
            }
            start = end;
        }

        if (children[0].IsUniform)
        {
            var v0 = children[0].Value;
            bool allSame = true;
            for (int c = 1; c < 8; c++)
                if (!children[c].IsUniform || !children[c].Value.Equals(v0)) { allSame = false; break; }
            if (allSame)
            {
                writer.Rewind(outStart);
                result = SubtreeResult.Uniform(v0);
                return true;
            }
        }

        return WriteNode(children, ref writer, out result);
    }
}
