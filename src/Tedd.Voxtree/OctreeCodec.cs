using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd.Voxtree;

internal static class OctreeCodec
{
    internal const byte Magic = 0x4f; // 'O'
    internal const int HeaderSize = 2;
    internal const int MaximumNodeSize = 1 + (8 * 5);
    internal const int MinimumNodeSize = 1 + 8;

    private const int VersionShift = 6;
    private const byte VersionMask = 0xc0;
    private const int LevelShift = 2;
    private const byte LevelMask = 0x3c;
    private const byte StorageKindMask = 0x03;

    internal static void ValidateLevels(int levels)
    {
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(
                nameof(levels),
                levels,
                $"Levels must be in the inclusive range 0 through {Octree.MaxLevels}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetVoxelCount(int levels) => 1 << (levels * 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StorageKind GetStorageKindUnchecked(ReadOnlySpan<byte> data) =>
        (StorageKind)(data[1] & StorageKindMask);

    internal static int GetUniformSize(uint value, int levels)
    {
        ValidateLevels(levels);
        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true);
        writer.WriteVarUInt(value);
        return levels == 0 ? Math.Min(writer.Position, GetDenseSize(1)) : writer.Position;
    }

    internal static byte[] BuildUniformOwned(uint value, int levels)
    {
        var encoded = new byte[GetUniformSize(value, levels)];
        if (!TryBuildUniform(value, levels, encoded, out _))
            throw new InvalidOperationException("The octree encoder produced an inconsistent uniform result.");
        return encoded;
    }

    internal static bool TryBuildUniform(uint value, int levels, Span<byte> destination, out int bytesWritten)
    {
        var required = GetUniformSize(value, levels);
        bytesWritten = 0;
        if (destination.Length < required) return false;

        // At depth zero, a fixed-width cell can be smaller than its varint.
        // Preserve the dense builder's canonical choice, including equal sizes.
        if (levels == 0 && required == GetDenseSize(1))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination[HeaderSize..], value);
            WriteHeader(destination, levels, StorageKind.Dense);
        }
        else
        {
            var writer = new OctreeWriter(destination[..required], measureOnly: false);
            writer.WriteVarUInt(value);
            WriteHeader(destination, levels, StorageKind.Uniform);
        }
        bytesWritten = required;
        return true;
    }

    internal static int GetRequiredSize(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        CreateBuildPlan(source, levels, layout).EncodedLength;

    internal static byte[] BuildOwned(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        var plan = CreateBuildPlan(source, levels, layout);
#if NET10_0_OR_GREATER
        // Every byte is written before publication; avoid clearing a large dense payload twice.
        var encoded = GC.AllocateUninitializedArray<byte>(plan.EncodedLength);
#else
        var encoded = new byte[plan.EncodedLength];
#endif

        if (plan.StorageKind == StorageKind.Uniform)
        {
            var writer = new OctreeWriter(encoded, measureOnly: false);
            if (!writer.WriteVarUInt(plan.UniformValue) || writer.Position != encoded.Length)
                throw new InvalidOperationException("The octree encoder produced an inconsistent uniform result.");

            WriteHeader(encoded, levels, StorageKind.Uniform);
            return encoded;
        }

        if (plan.StorageKind == StorageKind.Dense)
        {
            WriteDense(source, encoded.AsSpan(HeaderSize), levels, layout);
            WriteHeader(encoded, levels, StorageKind.Dense);
            return encoded;
        }

        if (!TryBuild(source, levels, encoded, out var written, layout) || written != encoded.Length)
            throw new InvalidOperationException("The octree encoder produced an inconsistent tree result.");

        return encoded;
    }

    private static BuildPlan CreateBuildPlan(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);
        var denseLength = GetDenseSize(source.Length);
        if (ProvesDense32(source))
            return BuildPlan.Dense(denseLength);

        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true, denseLength);
        if (!BuildRoot(source, levels, layout, ref writer, out var root))
        {
            return BuildPlan.Dense(denseLength);
        }

        if (root.IsUniform)
        {
            if (!writer.WriteVarUInt(root.Value))
                return BuildPlan.Dense(denseLength);

            return writer.Position < denseLength
                ? BuildPlan.Uniform(writer.Position, root.Value)
                : BuildPlan.Dense(denseLength);
        }

        var rootLength = writer.Position - root.NodeOffset;
        if ((uint)(rootLength - MinimumNodeSize) > MaximumNodeSize - MinimumNodeSize)
            throw new InvalidOperationException("The octree encoder produced an invalid root node.");
        if (!writer.WriteByte((byte)rootLength))
            return BuildPlan.Dense(denseLength);

        return writer.Position < denseLength
            ? BuildPlan.Tree(writer.Position)
            : BuildPlan.Dense(denseLength);
    }

    internal static int GetMaximumSize(int levels)
    {
        ValidateLevels(levels);
        return GetDenseSize(GetVoxelCount(levels));
    }

    internal static bool TryBuild(
        ReadOnlySpan<uint> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);

        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
            throw new ArgumentException("Source and destination must not overlap.", nameof(destination));

        bytesWritten = 0;
        if (destination.Length < HeaderSize + 1)
            return false;

        var denseLength = GetDenseSize(source.Length);
        if (destination.Length >= denseLength && ProvesDense32(source))
        {
            WriteDense(source, destination[HeaderSize..denseLength], levels, layout);
            WriteHeader(destination, levels, StorageKind.Dense);
            bytesWritten = denseLength;
            return true;
        }
        var speculativeLength = Math.Min(destination.Length, denseLength);
        var writer = new OctreeWriter(destination[..speculativeLength], measureOnly: false);
        var treeCompleted = BuildRoot(source, levels, layout, ref writer, out var root);

        if (treeCompleted && root.IsUniform)
        {
            if (!writer.WriteVarUInt(root.Value))
                treeCompleted = false;
        }
        else if (treeCompleted)
        {
            var rootLength = writer.Position - root.NodeOffset;
            if ((uint)(rootLength - MinimumNodeSize) > MaximumNodeSize - MinimumNodeSize)
                treeCompleted = false;
            else if (!writer.WriteByte((byte)rootLength))
                treeCompleted = false;
        }

        if (!treeCompleted || writer.Position >= denseLength)
        {
            if (destination.Length < denseLength)
                return false;

            WriteDense(source, destination[HeaderSize..denseLength], levels, layout);
            WriteHeader(destination, levels, StorageKind.Dense);
            bytesWritten = denseLength;
            return true;
        }

        WriteHeader(destination, levels, root.IsUniform ? StorageKind.Uniform : StorageKind.Tree);
        bytesWritten = writer.Position;
        return true;
    }

    internal static bool ProvesDense32(ReadOnlySpan<uint> source)
    {
        // Adjacent pairs are siblings in both input layouts. If they differ,
        // both terminal varints must be written, regardless of their ancestors.
        const uint fourByteMinimum = 1u << 21;
        const uint fiveByteMinimum = 1u << 28;
        if (source.Length < 512 || source[0] == source[1] ||
            Math.Min(source[0], source[1]) < fourByteMinimum)
            return false;
        int middle = source.Length / 2;
        if (source[middle] == source[middle + 1] ||
            Math.Min(source[middle], source[middle + 1]) < fourByteMinimum)
            return false;

        long minimumBytes = 0;
#if NET10_0_OR_GREATER
        if (Vector.IsHardwareAccelerated)
        {
            var packed = MemoryMarshal.Cast<uint, Vector<ulong>>(source);
            var lowMask = new Vector<ulong>(uint.MaxValue);
            var fourBytes = new Vector<ulong>(fourByteMinimum);
            var fiveBytes = new Vector<ulong>(fiveByteMinimum);
            var countFour = Vector<ulong>.Zero;
            var countFive = Vector<ulong>.Zero;
            foreach (var pairVector in packed)
            {
                var first = pairVector & lowMask;
                var second = pairVector >>> 32;
                var minimum = Vector.Min(first, second);
                var different = ~Vector.Equals(first, second);
                // Subtracting a true comparison mask increments the lane.
                countFour -= different & Vector.GreaterThanOrEqual(minimum, fourBytes);
                countFive -= different & Vector.GreaterThanOrEqual(minimum, fiveBytes);
            }
            minimumBytes = (long)(8 * Vector.Sum(countFour) + 2 * Vector.Sum(countFive));
            return minimumBytes >= (long)source.Length * sizeof(uint);
        }
#endif
        for (int i = 0; i < source.Length; i += 2)
        {
            uint a = source[i], b = source[i + 1];
            if (a != b)
            {
                var minimum = Math.Min(a, b);
                if (minimum >= fourByteMinimum) minimumBytes += 8;
                if (minimum >= fiveByteMinimum) minimumBytes += 2;
            }
        }
        return minimumBytes >= (long)source.Length * sizeof(uint);
    }

    internal static bool TryReadHeader(
        ReadOnlySpan<byte> data,
        out int levels,
        out StorageKind storageKind)
    {
        levels = default;
        storageKind = default;

        if (data.Length < HeaderSize + 1 || data[0] != Magic)
            return false;

        var metadata = data[1];
        var version = (metadata & VersionMask) >> VersionShift;
        if (version != Octree.FormatVersion)
            return false;

        levels = (metadata & LevelMask) >> LevelShift;
        if ((uint)levels > Octree.MaxLevels)
            return false;

        storageKind = (StorageKind)(metadata & StorageKindMask);
        if (storageKind > StorageKind.Dense)
            return false;

        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            return TryReadVarUInt(data, ref cursor, out _) && cursor == data.Length;
        }

        if (storageKind == StorageKind.Dense)
            return data.Length == GetDenseSize(GetVoxelCount(levels));

        if (levels == 0 || data.Length < HeaderSize + MinimumNodeSize + 1)
            return false;

        var rootLength = data[^1];
        return rootLength is >= MinimumNodeSize and <= MaximumNodeSize &&
               data.Length - 1 - rootLength >= HeaderSize;
    }

    internal static bool IsWellFormed(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind)
    {
        if (!TryReadHeader(data, out var encodedLevels, out var encodedKind) ||
            encodedLevels != levels ||
            encodedKind != storageKind)
        {
            return false;
        }

        if (storageKind is StorageKind.Uniform or StorageKind.Dense)
            return true;

        var bodyEnd = data.Length - 1;
        var rootLength = data[^1];
        var rootOffset = bodyEnd - rootLength;

        return TryValidateNode(
                   data[..bodyEnd],
                   rootOffset,
                   levels,
                   out var subtreeStart,
                   out var nodeEnd) &&
               subtreeStart == HeaderSize &&
               nodeEnd == bodyEnd &&
               nodeEnd - rootOffset == rootLength;
    }

    internal static bool IsEmpty(ReadOnlySpan<byte> data, StorageKind storageKind)
    {
        // A validated tree is canonical: an all-zero subtree collapses to a
        // uniform encoding, so any surviving tree contains a nonzero leaf.
        if (storageKind == StorageKind.Tree)
            return false;

        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            return TryReadVarUInt(data, ref cursor, out var value) && value == 0;
        }

        var dense = data[HeaderSize..];
#if NET10_0_OR_GREATER
        return dense.IndexOfAnyExcept((byte)0) < 0;
#else
        for (var index = 0; index < dense.Length; index++)
            if (dense[index] != 0) return false;
        return true;
#endif
    }

    internal static bool TryGet(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
    {
        value = default;
        var sideLength = 1 << levels;
        if ((uint)x >= (uint)sideLength ||
            (uint)y >= (uint)sideLength ||
            (uint)z >= (uint)sideLength)
        {
            return false;
        }

        return TryGetUnchecked(data, levels, storageKind, x, y, z, out value);
    }

    internal static bool TryGetUnchecked(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
        => TryGetUnchecked(data, levels, storageKind, x, y, z, out value, out _);

    internal static bool TryGetUnchecked(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;

        if (storageKind != StorageKind.Tree)
        {
            if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
            {
                byte b = data[HeaderSize];
                if ((sbyte)b >= 0) { value = b; lodLevel = levels; return true; }
            }
            return TryGetNonTreeSlow(data, levels, storageKind, x, y, z, out value, out lodLevel);
        }

        int bodyLen = data.Length - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return false;

        ref byte bodyRef = ref MemoryMarshal.GetReference(data);
        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if ((uint)(rootLength - MinimumNodeSize) > (uint)(MaximumNodeSize - MinimumNodeSize) ||
            nodeOffset < HeaderSize)
        {
            return false;
        }

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            int nodeStart = nodeOffset;
            if ((uint)nodeStart >= (uint)bodyLen)
                return false;

            int cursor = nodeStart + 1;
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeStart);
            int child = (((x >> bit) & 1) << 2) |
                        (((y >> bit) & 1) << 1) |
                        ((z >> bit) & 1);

            uint token;
            if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                int shift = child << 3;
                if ((packed & (0x8080808080808080UL >> (56 - shift))) == 0)
                {
                    token = (byte)(packed >> shift);
                    goto HaveToken;
                }
            }

            long slow = ReadChildTokenValidatedSlow(ref bodyRef, bodyLen, cursor, child);
            if (slow < 0) return false;
            token = (uint)slow;

        HaveToken:
            if ((uniformMask & (1 << child)) != 0)
            {
                value = token;
                lodLevel = bit;
                return true;
            }

            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize))
                return false;

            nodeOffset = nodeStart - (int)token;
        }

        return false;
    }

    internal static bool TryGetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value)
        => TryGetTrusted(data, levels, storageKind, x, y, z, out value, out _);

    internal static bool TryGetTrusted(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;

        if (storageKind != StorageKind.Tree)
        {
            if (storageKind == StorageKind.Uniform && data.Length == HeaderSize + 1)
            {
                byte b = data[HeaderSize];
                if ((sbyte)b >= 0) { value = b; lodLevel = levels; return true; }
            }
            return TryGetNonTreeSlow(data, levels, storageKind, x, y, z, out value, out lodLevel);
        }

        int bodyLen = data.Length - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return false;

        ref byte bodyRef = ref MemoryMarshal.GetReference(data);
        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if ((uint)(rootLength - MinimumNodeSize) > (uint)(MaximumNodeSize - MinimumNodeSize) ||
            nodeOffset < HeaderSize)
        {
            return false;
        }

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            int nodeStart = nodeOffset;
            if ((uint)nodeStart >= (uint)bodyLen)
                return false;

            int cursor = nodeStart + 1;
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeStart);
            int child = (((x >> bit) & 1) << 2) |
                        (((y >> bit) & 1) << 1) |
                        ((z >> bit) & 1);

            uint token;
            if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                int shift = child << 3;
                if ((packed & (0x8080808080808080UL >> (56 - shift))) == 0)
                {
                    token = (byte)(packed >> shift);
                    goto HaveToken;
                }
            }

#if NET10_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                int avail = bodyLen - cursor;
                uint termMask;
                if (avail >= 16)
                {
                    termMask = (~Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)cursor).ExtractMostSignificantBits()) & 0xFFFFu;
                }
                else if (bodyLen >= 16)
                {
                    uint cont = Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)(bodyLen - 16)).ExtractMostSignificantBits() >> (16 - avail);
                    termMask = (~cont) & ((1u << avail) - 1u);
                }
                else
                {
                    termMask = 0;
                }

                if (BitOperations.PopCount(termMask) > child)
                {
                    int tokOff = cursor;
                    if (child != 0)
                    {
                        uint m = termMask;
                        for (int s = child - 1; s > 0; s--)
                            m &= m - 1;
                        tokOff += BitOperations.TrailingZeroCount(m) + 1;
                    }
                    byte b0 = Unsafe.Add(ref bodyRef, (nuint)(uint)tokOff);
                    if ((sbyte)b0 >= 0)
                    {
                        token = b0;
                        goto HaveToken;
                    }
                    byte b1 = Unsafe.Add(ref bodyRef, (nuint)(uint)(tokOff + 1));
                    if ((sbyte)b1 >= 0)
                    {
                        token = (uint)(b0 & 0x7f) | ((uint)b1 << 7);
                        goto HaveToken;
                    }
                    long wide = ReadVarUIntAtSlow(ref bodyRef, bodyLen, tokOff);
                    if (wide < 0) return false;
                    token = (uint)wide;
                    goto HaveToken;
                }
            }
#endif

            long slow = ReadChildTokenTrustedSlow(ref bodyRef, bodyLen, cursor, child);
            if (slow < 0) return false;
            token = (uint)slow;

        HaveToken:
            if ((uniformMask & (1 << child)) != 0)
            {
                value = token;
                lodLevel = bit;
                return true;
            }

            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize))
                return false;

            nodeOffset = nodeStart - (int)token;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryGetNonTreeSlow(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        int x,
        int y,
        int z,
        out uint value,
        out int lodLevel)
    {
        value = default;
        lodLevel = 0;
        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            if (!TryReadVarUInt(data, ref cursor, out value) || cursor != data.Length)
                return false;
            lodLevel = levels;
            return true;
        }

        var flatIndex = (((x << levels) + y) << levels) + z;
        var byteOffset = HeaderSize + (flatIndex << 2);
        value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(byteOffset, sizeof(uint)));
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadVarUIntAtSlow(ref byte bodyRef, int bodyLen, int offset)
    {
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        return TryReadVarUInt(body, ref offset, out var value) ? value : -1L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadChildTokenTrustedSlow(ref byte bodyRef, int bodyLen, int cursor, int child)
    {
        for (int index = 0; index < child; index++)
        {
            if ((uint)cursor >= (uint)bodyLen) return -1L;
            byte b = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);
            if ((sbyte)b < 0)
            {
                while (true)
                {
                    if ((uint)cursor >= (uint)bodyLen) return -1L;
                    if ((sbyte)Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++) >= 0) break;
                }
            }
        }
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        return TryReadVarUInt(body, ref cursor, out var token) ? token : -1L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadChildTokenValidatedSlow(ref byte bodyRef, int bodyLen, int cursor, int child)
    {
        var body = MemoryMarshal.CreateReadOnlySpan(ref bodyRef, bodyLen);
        for (int index = 0; index < child; index++)
        {
            if (!TryReadVarUInt(body, ref cursor, out _)) return -1L;
        }
        return TryReadVarUInt(body, ref cursor, out var token) ? token : -1L;
    }

    // A uniform child at the final level represents exactly one voxel. Its
    // varint can be replaced without changing any node offsets when widths match.
    internal static bool TryPatchSingleLeaf(ReadOnlySpan<byte> data, Span<byte> destination,
        int levels, int x, int y, int z, uint value)
    {
        if (levels == 0 || GetStorageKindUnchecked(data) != StorageKind.Tree) return false;
        var body = (ReadOnlySpan<byte>)data[..^1];
        var nodeOffset = body.Length - data[^1];
        for (var bit = levels - 1; bit >= 0; bit--)
        {
            var nodeStart = nodeOffset;
            var cursor = nodeStart;
            var mask = body[cursor++];
            var child = (((x >> bit) & 1) << 2) | (((y >> bit) & 1) << 1) | ((z >> bit) & 1);
            for (var index = 0; index < child; index++)
                if (!TryReadVarUInt(body, ref cursor, out _)) return false;
            var valueOffset = cursor;
            if (!TryReadVarUInt(body, ref cursor, out var token)) return false;
            if ((mask & (1 << child)) != 0)
            {
                if (bit != 0) return false;
                var width = cursor - valueOffset;
                var remaining = value;
                var newWidth = 1;
                while (remaining >= 0x80) { remaining >>= 7; newWidth++; }
                if (newWidth != width) return false;
                if (destination.IsEmpty) return true;
                for (var index = 0; index < width - 1; index++)
                {
                    destination[valueOffset + index] = (byte)(value | 0x80);
                    value >>= 7;
                }
                destination[valueOffset + width - 1] = (byte)value;
                return true;
            }
            if (bit == 0 || token == 0 || token > (uint)(nodeStart - HeaderSize)) return false;
            nodeOffset = nodeStart - (int)token;
        }
        return false;
    }

    internal static bool TryCopyTo(
        ReadOnlySpan<byte> data,
        int levels,
        StorageKind storageKind,
        Span<uint> destination,
        DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        DenseVoxel.Validate(layout);
        var count = GetVoxelCount(levels);
        if (destination.Length < count ||
            MemoryMarshal.AsBytes(destination[..count]).Overlaps(data) ||
            !IsWellFormed(data, levels, storageKind))
            return false;

        destination = destination[..count];
        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            if (!TryReadVarUInt(data, ref cursor, out var value))
                return false;
            destination.Fill(value);
            return true;
        }

        if (storageKind == StorageKind.Dense)
        {
            ReadDense(data[HeaderSize..], destination, levels, layout);
            return true;
        }

        var body = data[..^1];
        var rootOffset = body.Length - data[^1];
        if (layout == DenseVoxelLayout.Morton)
            return TryDecodeMortonNode(body, rootOffset, levels, destination);
        return TryDecodeNode(
            body,
            rootOffset,
            levels,
            1 << levels,
            0,
            new LinearStrides(layout, 1 << levels),
            destination);
    }

    private static void ValidateSource(ReadOnlySpan<uint> source, int levels)
    {
        ValidateLevels(levels);
        var expected = GetVoxelCount(levels);
        if (source.Length != expected)
            throw new ArgumentException(
                $"Source must contain exactly {expected} elements for {levels} levels; it contains {source.Length}.",
                nameof(source));
    }

    private static int GetDenseSize(int valueCount) =>
        checked(HeaderSize + (valueCount * sizeof(uint)));

    private static void WriteHeader(Span<byte> destination, int levels, StorageKind storageKind)
    {
        destination[0] = Magic;
        destination[1] = (byte)(
            (Octree.FormatVersion << VersionShift) |
            (levels << LevelShift) |
            (byte)storageKind);
    }

    private static void WriteDense(ReadOnlySpan<uint> source, Span<byte> destination, int levels, DenseVoxelLayout layout)
    {
        if (layout != DenseVoxelLayout.Linear)
        {
            if (BitConverter.IsLittleEndian)
            {
                DenseVoxel.Convert(source, MemoryMarshal.Cast<byte, uint>(destination), levels,
                    layout, DenseVoxelLayout.Linear);
                return;
            }
            var side = 1 << levels;
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(((x * side + y) * side + z) * sizeof(uint), sizeof(uint)),
                    source[DenseVoxel.Index(x, y, z, side, layout)]);
            return;
        }
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(source).CopyTo(destination);
            return;
        }

        for (var index = 0; index < source.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(index * sizeof(uint), sizeof(uint)), source[index]);
    }

    internal static void ReadDense(ReadOnlySpan<byte> source, Span<uint> destination, int levels, DenseVoxelLayout layout)
    {
        if (BitConverter.IsLittleEndian)
        {
            DenseVoxel.Convert(MemoryMarshal.Cast<byte, uint>(source), destination, levels,
                DenseVoxelLayout.Linear, layout);
            return;
        }

        if (layout != DenseVoxelLayout.Linear)
        {
            var side = 1 << levels;
            var index = 0;
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                destination[DenseVoxel.Index(x, y, z, side, layout)] =
                    BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(index++ * sizeof(uint), sizeof(uint)));
            return;
        }
        for (var index = 0; index < destination.Length; index++)
            destination[index] = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(index * sizeof(uint), sizeof(uint)));
    }

    private static bool BuildRoot(ReadOnlySpan<uint> source, int levels, DenseVoxelLayout layout,
        ref OctreeWriter writer, out SubtreeResult result) => layout == DenseVoxelLayout.Morton
        ? BuildMortonSubtree(source, levels, -1, ref writer, out result)
        : BuildLinearSubtree(source, levels, 0, 1 << levels, 1 << (levels * 2),
            new LinearStrides(layout, 1 << levels), ref writer, out result);

    private static bool BuildLinearSubtree(
        ReadOnlySpan<uint> source,
        int level,
        int baseIndex,
        int rowStride,
        int planeStride,
        in LinearStrides strides,
        ref OctreeWriter writer,
        out SubtreeResult result)
    {
        if (level == 0)
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

#if NET10_0_OR_GREATER
        // Runtime span searches select the supported SIMD width. Collapse a
        // uniform region before visiting its descendants.
        if (level >= 2 && IsUniformRegion(source, baseIndex, 1 << level, rowStride, planeStride))
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }
#endif

        var subtreeStart = writer.Position;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        var half = 1 << (level - 1);
        var allUniform = true;
        var firstValue = 0u;

        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);

            if (!BuildLinearSubtree(
                    source,
                    level - 1,
                    childBase,
                    rowStride,
                    planeStride,
                    strides,
                    ref writer,
                    out children[child]))
            {
                result = default;
                return false;
            }

            if (child == 0)
                firstValue = children[child].Value;

            if (!children[child].IsUniform || children[child].Value != firstValue)
                allUniform = false;
        }

        if (allUniform)
        {
            writer.Rewind(subtreeStart);
            result = SubtreeResult.Uniform(firstValue);
            return true;
        }

        return WriteNode(children, ref writer, out result);
    }

    // The wire format numbers children Z-first; the Morton package numbers them X-first.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int MortonChild(int child) => (child >> 2) | (child & 2) | ((child & 1) << 2);

    private static bool BuildMortonSubtree(ReadOnlySpan<uint> source, int level, int uniformPrefix,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        var value = source[0];
        if (uniformPrefix < 0)
        {
#if NET10_0_OR_GREATER
            uniformPrefix = source.IndexOfAnyExcept(value);
            if (uniformPrefix < 0) uniformPrefix = source.Length;
#else
            uniformPrefix = 1;
            while (uniformPrefix < source.Length && source[uniformPrefix] == value) uniformPrefix++;
#endif
        }
        if (uniformPrefix == source.Length)
        {
            result = SubtreeResult.Uniform(value);
            return true;
        }

        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        var childCount = source.Length >> 3;
        for (var child = 0; child < 8; child++)
        {
            var start = MortonChild(child) * childCount;
            if (start + childCount <= uniformPrefix)
                children[child] = SubtreeResult.Uniform(value);
            else if (level == 1)
                children[child] = SubtreeResult.Uniform(source[start]);
            // Reuse the known first run and its terminating mismatch in the intersected child.
            // Ancestors never rescan the same uniform prefix, even for a single edit at the end.
            else if (!BuildMortonSubtree(source.Slice(start, childCount), level - 1,
                         start < uniformPrefix ? uniformPrefix - start : -1, ref writer, out children[child]))
            {
                result = default;
                return false;
            }
        }
        // The prefix's terminating mismatch proves this node cannot collapse.
        return WriteNode(children, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteNode(scoped ReadOnlySpan<SubtreeResult> children,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        byte uniformMask = 0;
        for (var child = 0; child < 8; child++)
        {
            if (children[child].IsUniform)
                uniformMask |= (byte)(1 << child);
        }

        var nodeOffset = writer.Position;
        if (!writer.WriteByte(uniformMask))
        {
            result = default;
            return false;
        }

        for (var child = 0; child < 8; child++)
        {
            var token = children[child].IsUniform
                ? children[child].Value
                : (uint)(nodeOffset - children[child].NodeOffset);

            if (!writer.WriteVarUInt(token))
            {
                result = default;
                return false;
            }
        }

        result = SubtreeResult.Node(nodeOffset);
        return true;
    }

#if NET10_0_OR_GREATER
    private static bool IsUniformRegion(ReadOnlySpan<uint> source, int start, int size, int rowStride, int planeStride)
    {
        var value = source[start];
        if (size == rowStride)
            return source.Slice(start, size * size * size).IndexOfAnyExcept(value) < 0;
        for (var x = 0; x < size; x++)
        {
            var plane = start + x * planeStride;
            for (var y = 0; y < size; y++)
                if (source.Slice(plane + y * rowStride, size).IndexOfAnyExcept(value) >= 0)
                    return false;
        }
        return true;
    }
#endif

    // A clear continuation bit in every byte proves there are eight complete, canonical varints.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSingleByteTokens(ReadOnlySpan<byte> source, out ulong packed) =>
        BinaryPrimitives.TryReadUInt64LittleEndian(source, out packed) &&
        (packed & 0x8080808080808080UL) == 0;

    private static bool TryValidateNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int level,
        out int subtreeStart,
        out int nodeEnd)
    {
        subtreeStart = default;
        nodeEnd = default;

        if (level <= 0 || (uint)nodeOffset >= (uint)body.Length)
            return false;

        var cursor = nodeOffset;
        var uniformMask = body[cursor++];
        if (uniformMask == byte.MaxValue && HasSingleByteTokens(body[cursor..], out var packed))
        {
            subtreeStart = nodeOffset;
            nodeEnd = cursor + 8;
            // Eight identical values must be encoded as one uniform region.
            return packed != (packed & 0xff) * 0x0101010101010101UL;
        }

        Span<uint> tokens = stackalloc uint[8];

        for (var child = 0; child < 8; child++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[child]))
                return false;
        }

        nodeEnd = cursor;
        if (level == 1 && uniformMask != byte.MaxValue)
            return false;

        if (uniformMask == byte.MaxValue)
        {
            var value = tokens[0];
            var collapsible = true;
            for (var child = 1; child < 8; child++)
                collapsible &= tokens[child] == value;
            if (collapsible)
                return false;
        }

        var expectedEnd = nodeOffset;
        for (var child = 7; child >= 0; child--)
        {
            if ((uniformMask & (1 << child)) != 0)
                continue;

            var distance = tokens[child];
            if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize))
                return false;

            var childOffset = nodeOffset - (int)distance;
            if (!TryValidateNode(
                    body,
                    childOffset,
                    level - 1,
                    out var childStart,
                    out var childEnd) ||
                childEnd != expectedEnd)
            {
                return false;
            }

            expectedEnd = childStart;
        }

        subtreeStart = expectedEnd;
        return true;
    }

    private static bool TryDecodeNode(
        ReadOnlySpan<byte> body,
        int nodeOffset,
        int level,
        int sideLength,
        int baseIndex,
        in LinearStrides strides,
        Span<uint> destination)
    {
        var cursor = nodeOffset;
        if ((uint)cursor >= (uint)body.Length)
            return false;

        var uniformMask = body[cursor++];
        if (level == 1 && uniformMask == byte.MaxValue && HasSingleByteTokens(body[cursor..], out _))
        {
            var values = body.Slice(cursor, 8);
            var x = strides.X;
            var y = strides.Y;
            var z = strides.Z;
            destination[baseIndex] = values[0];
            destination[baseIndex + z] = values[1];
            destination[baseIndex + y] = values[2];
            destination[baseIndex + y + z] = values[3];
            destination[baseIndex + x] = values[4];
            destination[baseIndex + x + z] = values[5];
            destination[baseIndex + x + y] = values[6];
            destination[baseIndex + x + y + z] = values[7];
            return true;
        }

        Span<uint> tokens = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
        {
            if (!TryReadVarUInt(body, ref cursor, out tokens[child]))
                return false;
        }

        var half = 1 << (level - 1);
        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);

            if ((uniformMask & (1 << child)) != 0)
            {
                FillRegion(destination, sideLength, childBase, half, tokens[child]);
                continue;
            }

            if (level == 1 ||
                !TryDecodeNode(
                    body,
                    nodeOffset - (int)tokens[child],
                    level - 1,
                    sideLength,
                    childBase,
                    strides,
                    destination))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryDecodeMortonNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        Span<uint> destination)
    {
        if (level <= 0 || nodeOffset < HeaderSize || nodeOffset >= body.Length)
            return false;
        var cursor = nodeOffset;
        var uniformMask = body[cursor++];
        Span<uint> tokens = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
            if (!TryReadVarUInt(body, ref cursor, out tokens[child])) return false;

        var childCount = destination.Length >> 3;
        // Write forward through the destination. Every octant is a contiguous Morton interval.
        for (var morton = 0; morton < 8; morton++)
        {
            var child = MortonChild(morton);
            var output = destination.Slice(morton * childCount, childCount);
            if ((uniformMask & (1 << child)) != 0)
                output.Fill(tokens[child]);
            else
            {
                var distance = tokens[child];
                if (level == 1 || distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                    !TryDecodeMortonNode(body, nodeOffset - (int)distance, level - 1, output))
                    return false;
            }
        }
        return true;
    }

    private static void FillRegion(
        Span<uint> destination,
        int sideLength,
        int baseIndex,
        int size,
        uint value)
    {
        // A cube spans the same physical rows under every axis permutation.
        var planeStride = sideLength * sideLength;
        for (var offsetX = 0; offsetX < size; offsetX++)
        {
            var plane = baseIndex + offsetX * planeStride;
            for (var offsetY = 0; offsetY < size; offsetY++)
            {
                var start = plane + offsetY * sideLength;
                destination.Slice(start, size).Fill(value);
            }
        }
    }

    internal static bool TryReadVarUInt(
        ReadOnlySpan<byte> data,
        ref int offset,
        out uint value)
    {
        value = default;
        var start = offset;
        var shift = 0;

        while (shift <= 28)
        {
            if ((uint)offset >= (uint)data.Length)
                return false;

            var current = data[offset++];
            if (shift == 28 && (current & 0xf0) != 0)
                return false;

            value |= (uint)(current & 0x7f) << shift;
            if ((current & 0x80) == 0)
            {
                // Reject overlong encodings so the byte representation is deterministic.
                return offset - start == 1 || (current & 0x7f) != 0;
            }

            shift += 7;
        }

        return false;
    }

    private readonly struct SubtreeResult
    {
        private SubtreeResult(bool isUniform, uint value, int nodeOffset)
        {
            IsUniform = isUniform;
            Value = value;
            NodeOffset = nodeOffset;
        }

        internal bool IsUniform { get; }
        internal uint Value { get; }
        internal int NodeOffset { get; }

        internal static SubtreeResult Uniform(uint value) => new(true, value, default);
        internal static SubtreeResult Node(int offset) => new(false, default, offset);
    }

    private readonly struct BuildPlan
    {
        private BuildPlan(int encodedLength, StorageKind storageKind, uint uniformValue)
        {
            EncodedLength = encodedLength;
            StorageKind = storageKind;
            UniformValue = uniformValue;
        }

        internal int EncodedLength { get; }
        internal StorageKind StorageKind { get; }
        internal uint UniformValue { get; }

        internal static BuildPlan Uniform(int encodedLength, uint value) =>
            new(encodedLength, StorageKind.Uniform, value);

        internal static BuildPlan Tree(int encodedLength) =>
            new(encodedLength, StorageKind.Tree, default);

        internal static BuildPlan Dense(int encodedLength) =>
            new(encodedLength, StorageKind.Dense, default);
    }

    private ref struct OctreeWriter
    {
        private readonly Span<byte> _destination;
        private readonly bool _measureOnly;
        private readonly int _limit;

        internal OctreeWriter(Span<byte> destination, bool measureOnly, int limit = int.MaxValue)
        {
            _destination = destination;
            _measureOnly = measureOnly;
            _limit = measureOnly ? limit : destination.Length;
            Position = HeaderSize;
        }

        internal int Position { get; private set; }

        internal void Rewind(int position) => Position = position;

        internal bool WriteByte(byte value)
        {
            if (Position == int.MaxValue)
                return false;
            if ((uint)Position >= (uint)_limit)
                return false;
            if (!_measureOnly)
            {
                _destination[Position] = value;
            }

            Position++;
            return true;
        }

        internal bool WriteVarUInt(uint value)
        {
            while (value >= 0x80)
            {
                if (!WriteByte((byte)(value | 0x80)))
                    return false;
                value >>= 7;
            }

            return WriteByte((byte)value);
        }
    }
}

internal enum StorageKind : byte
{
    Tree = 0,
    Uniform = 1,
    Dense = 2
}
