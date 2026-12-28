using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd.Voxtree;

/// <summary>
/// Version-2 codec over one exact-width primitive storage type. Public voxel structs
/// are reinterpreted only at the boundary by <see cref="VoxelCodec{T}"/>.
/// </summary>
internal static partial class GenericOctreeCodec<TStorage>
    where TStorage : unmanaged, IEquatable<TStorage>
{
    internal const byte Magic = 0x4f; // 'O'
    internal const int HeaderSize = 3;
    internal const int MinimumNodeSize = 1 + 8;

    private const int Version = 2;
    private const int VersionShift = 6;
    private const byte VersionMask = 0xc0;
    private const int LevelShift = 2;
    private const byte LevelMask = 0x3c;
    private const byte StorageKindMask = 0x03;
    private static readonly int ValueSize = Unsafe.SizeOf<TStorage>();
    private static readonly int MaximumNodeSize =
        1 + (8 * Math.Max(StorageInteger<TStorage>.MaximumVarIntBytes, 5));

    internal static int GetUniformSize(TStorage value, int levels)
    {
        OctreeCodec.ValidateLevels(levels);
        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true);
        writer.WriteValue(value);
        return levels == 0 ? Math.Min(writer.Position, GetDenseSize(1)) : writer.Position;
    }

    internal static byte[] BuildUniformOwned(TStorage value, int levels)
    {
        var encoded = new byte[GetUniformSize(value, levels)];
        if (!TryBuildUniform(value, levels, encoded, out _))
            throw new InvalidOperationException("The octree encoder produced an inconsistent uniform result.");
        return encoded;
    }

    internal static bool TryBuildUniform(TStorage value, int levels, Span<byte> destination, out int bytesWritten)
    {
        var required = GetUniformSize(value, levels);
        bytesWritten = 0;
        if (destination.Length < required) return false;

        // At depth zero, a fixed-width cell can be smaller than its varint.
        // Preserve the dense builder's canonical choice, including equal sizes.
        if (levels == 0 && required == GetDenseSize(1))
        {
            WriteLittleEndian(destination.Slice(HeaderSize, ValueSize), value);
            WriteHeader(destination, levels, StorageKind.Dense);
        }
        else
        {
            var writer = new OctreeWriter(destination[..required], measureOnly: false);
            writer.WriteValue(value);
            WriteHeader(destination, levels, StorageKind.Uniform);
        }
        bytesWritten = required;
        return true;
    }

    internal static int GetRequiredSize(ReadOnlySpan<TStorage> source, int levels, DenseVoxelLayout layout) =>
        CreateBuildPlan(source, levels, layout).EncodedLength;

    internal static byte[] BuildOwned(ReadOnlySpan<TStorage> source, int levels, DenseVoxelLayout layout)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);

        if (levels == 0)
            return BuildUniformOwned(source[0], 0);

        var denseLength = GetDenseSize(source.Length);
        if (ValueSize == sizeof(uint) && OctreeCodec.ProvesDense32(MemoryMarshal.Cast<TStorage, uint>(source)))
            return BuildDenseOwned(source, levels, layout, denseLength);

        var scratch = ArrayPool<byte>.Shared.Rent(denseLength);
        try
        {
            if (!TryBuildCore(source, levels, scratch.AsSpan(0, denseLength), out var written, layout, -1))
                throw new InvalidOperationException("The octree encoder produced an inconsistent result.");
#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(written);
#else
            var encoded = new byte[written];
#endif
            scratch.AsSpan(0, written).CopyTo(encoded);
            return encoded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static byte[] BuildDenseOwned(ReadOnlySpan<TStorage> source, int levels, DenseVoxelLayout layout, int denseLength)
    {
#if NET10_0_OR_GREATER
        var encoded = GC.AllocateUninitializedArray<byte>(denseLength);
#else
        var encoded = new byte[denseLength];
#endif
        WriteDense(source, encoded.AsSpan(HeaderSize), levels, layout);
        WriteHeader(encoded, levels, StorageKind.Dense);
        return encoded;
    }

    private static BuildPlan CreateBuildPlan(ReadOnlySpan<TStorage> source, int levels, DenseVoxelLayout layout)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);
        var denseLength = GetDenseSize(source.Length);
        if (ValueSize == sizeof(uint) && OctreeCodec.ProvesDense32(MemoryMarshal.Cast<TStorage, uint>(source)))
            return BuildPlan.Dense(denseLength);
        var writer = new OctreeWriter(Span<byte>.Empty, measureOnly: true, denseLength);

        if (!BuildRoot(source, levels, layout, ref writer, out var root))
            return BuildPlan.Dense(denseLength);

        if (root.IsUniform)
        {
            if (!writer.WriteValue(root.Value))
                return BuildPlan.Dense(denseLength);
            return writer.Position < denseLength
                ? BuildPlan.Uniform(writer.Position, root.Value)
                : BuildPlan.Dense(denseLength);
        }

        var rootLength = writer.Position - root.NodeOffset;
        if (rootLength < MinimumNodeSize || rootLength > MaximumNodeSize || rootLength > byte.MaxValue)
            throw new InvalidOperationException("The octree encoder produced an invalid root node.");
        if (!writer.WriteByte((byte)rootLength))
            return BuildPlan.Dense(denseLength);

        return writer.Position < denseLength ? BuildPlan.Tree(writer.Position) : BuildPlan.Dense(denseLength);
    }

    internal static int GetMaximumSize(int levels)
    {
        OctreeCodec.ValidateLevels(levels);
        return GetDenseSize(OctreeCodec.GetVoxelCount(levels));
    }

    internal static bool TryBuild(ReadOnlySpan<TStorage> source, int levels, Span<byte> destination,
        out int bytesWritten, DenseVoxelLayout layout)
    {
        ValidateSource(source, levels);
        DenseVoxel.Validate(layout);
        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
            throw new ArgumentException("Source and destination must not overlap.", nameof(destination));

        return TryBuildCore(source, levels, destination, out bytesWritten, layout, -1);
    }

    private static bool TryBuildCore(ReadOnlySpan<TStorage> source, int levels, Span<byte> destination,
        out int bytesWritten, DenseVoxelLayout layout, int mortonPrefix)
    {
        bytesWritten = 0;
        if (destination.Length < HeaderSize + 1)
            return false;

        var denseLength = GetDenseSize(source.Length);
        if (ValueSize == sizeof(uint) && destination.Length >= denseLength &&
            OctreeCodec.ProvesDense32(MemoryMarshal.Cast<TStorage, uint>(source)))
        {
            WriteDense(source, destination[HeaderSize..denseLength], levels, layout);
            WriteHeader(destination, levels, StorageKind.Dense);
            bytesWritten = denseLength;
            return true;
        }
        var writer = new OctreeWriter(destination[..Math.Min(destination.Length, denseLength)], measureOnly: false);
        var treeCompleted = BuildRoot(source, levels, layout, ref writer, out var root, mortonPrefix);

        if (treeCompleted && root.IsUniform)
        {
            if (!writer.WriteValue(root.Value))
                treeCompleted = false;
        }
        else if (treeCompleted)
        {
            var rootLength = writer.Position - root.NodeOffset;
            if (rootLength < MinimumNodeSize || rootLength > MaximumNodeSize || rootLength > byte.MaxValue)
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

    internal static bool TryReadHeader(ReadOnlySpan<byte> data, out int levels, out StorageKind storageKind)
    {
        levels = default;
        storageKind = default;
        if (data.Length < HeaderSize + 1 || data[0] != Magic)
            return false;

        var metadata = data[1];
        if (((metadata & VersionMask) >> VersionShift) != Version || data[2] != GetSizeCode())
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
            return TryReadValue(data, ref cursor, out _) && cursor == data.Length;
        }
        if (storageKind == StorageKind.Dense)
            return data.Length == GetDenseSize(OctreeCodec.GetVoxelCount(levels));
        if (levels == 0 || data.Length < HeaderSize + MinimumNodeSize + 1)
            return false;

        var rootLength = data[^1];
        return rootLength >= MinimumNodeSize && rootLength <= MaximumNodeSize &&
               data.Length - 1 - rootLength >= HeaderSize;
    }

    internal static bool IsWellFormed(ReadOnlySpan<byte> data, int levels, StorageKind storageKind)
    {
        if (!TryReadHeader(data, out var encodedLevels, out var encodedKind) ||
            encodedLevels != levels || encodedKind != storageKind)
            return false;
        if (storageKind is StorageKind.Uniform or StorageKind.Dense)
            return true;

        var bodyEnd = data.Length - 1;
        var rootLength = data[^1];
        var rootOffset = bodyEnd - rootLength;
        return TryValidateNode(data[..bodyEnd], rootOffset, levels, out var subtreeStart, out var nodeEnd) &&
               subtreeStart == HeaderSize && nodeEnd == bodyEnd && nodeEnd - rootOffset == rootLength;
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
            return TryReadValue(data, ref cursor, out var value) && value.Equals(default);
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

    internal static bool TryGet(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, out TStorage value)
    {
        value = default;
        var sideLength = 1 << levels;
        if ((uint)x >= (uint)sideLength || (uint)y >= (uint)sideLength || (uint)z >= (uint)sideLength)
            return false;
        return TryGetUnchecked(data, levels, storageKind, x, y, z, out value);
    }

    internal static bool TryGetUnchecked(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, out TStorage value)
        => TryGetCore(data, levels, storageKind, x, y, z, trusted: false, out value, out _);

    internal static bool TryGetUnchecked(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, out TStorage value, out int lodLevel)
        => TryGetCore(data, levels, storageKind, x, y, z, trusted: false, out value, out lodLevel);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetTrusted(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, out TStorage value)
        => TryGetCore(data, levels, storageKind, x, y, z, trusted: true, out value, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetTrusted(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, out TStorage value, out int lodLevel)
        => TryGetCore(data, levels, storageKind, x, y, z, trusted: true, out value, out lodLevel);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetCore(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        int x, int y, int z, bool trusted, out TStorage value, out int lodLevel)
    {
        value = default;
        lodLevel = 0;
        if (storageKind != StorageKind.Tree)
        {
            if (storageKind == StorageKind.Uniform)
            {
                if (data.Length == HeaderSize + 1)
                {
                    byte b = data[HeaderSize];
                    if ((sbyte)b >= 0)
                    {
                        StorageInteger<TStorage>.TryAppendSevenBits(ref value, b, 0);
                        lodLevel = levels;
                        return true;
                    }
                }
                var cursor = HeaderSize;
                if (!TryReadValue(data, ref cursor, out value) || cursor != data.Length)
                    return false;
                lodLevel = levels;
                return true;
            }
            var flatIndex = (((x << levels) + y) << levels) + z;
            return TryReadFixedValue(data, HeaderSize + (flatIndex * ValueSize), out value);
        }

        int bodyLen = data.Length - 1;
        if (levels == 0 || bodyLen < HeaderSize + MinimumNodeSize)
            return false;
        ref byte bodyRef = ref MemoryMarshal.GetReference(data);
        int rootLength = Unsafe.Add(ref bodyRef, (nuint)(uint)bodyLen);
        int nodeOffset = bodyLen - rootLength;
        if (rootLength < MinimumNodeSize || rootLength > MaximumNodeSize || nodeOffset < HeaderSize)
            return false;

        for (int bit = levels - 1; bit >= 0; bit--)
        {
            int nodeStart = nodeOffset;
            if ((uint)nodeStart >= (uint)bodyLen)
                return false;
            int cursor = nodeStart + 1;
            byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeStart);
            int child = (((x >> bit) & 1) << 2) | (((y >> bit) & 1) << 1) | ((z >> bit) & 1);
            bool isUniform = (uniformMask & (1 << child)) != 0;

            if (BitConverter.IsLittleEndian && (uint)(bodyLen - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                int shift = child << 3;
                if ((packed & (0x8080808080808080UL >> (56 - shift))) == 0)
                {
                    byte b = (byte)(packed >> shift);
                    if (isUniform)
                    {
                        StorageInteger<TStorage>.TryAppendSevenBits(ref value, b, 0);
                        lodLevel = bit;
                        return true;
                    }
                    if (bit == 0 || b == 0 || b > (uint)(nodeStart - HeaderSize))
                        return false;
                    nodeOffset = nodeStart - b;
                    continue;
                }
            }

#if NET10_0_OR_GREATER
            if (trusted && Vector128.IsHardwareAccelerated)
            {
                int avail = bodyLen - cursor;
                uint termMask;
                if (avail >= 16)
                    termMask = (~Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)cursor).ExtractMostSignificantBits()) & 0xFFFFu;
                else if (bodyLen >= 16)
                {
                    uint cont = Vector128.LoadUnsafe(ref bodyRef, (nuint)(uint)(bodyLen - 16)).ExtractMostSignificantBits() >> (16 - avail);
                    termMask = (~cont) & ((1u << avail) - 1u);
                }
                else
                    termMask = 0;

                if (BitOperations.PopCount(termMask) > child)
                {
                    if (child != 0)
                    {
                        uint m = termMask;
                        for (int s = child - 1; s > 0; s--)
                            m &= m - 1;
                        cursor += BitOperations.TrailingZeroCount(m) + 1;
                    }
                    if (isUniform)
                    {
                        byte b0 = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor);
                        if ((sbyte)b0 >= 0)
                        {
                            StorageInteger<TStorage>.TryAppendSevenBits(ref value, b0, 0);
                            lodLevel = bit;
                            return true;
                        }
                        if (!TryReadValue(data[..bodyLen], ref cursor, out value)) return false;
                        lodLevel = bit;
                        return true;
                    }
                    uint distance;
                    byte d0 = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor);
                    if ((sbyte)d0 >= 0) distance = d0;
                    else
                    {
                        byte d1 = Unsafe.Add(ref bodyRef, (nuint)(uint)(cursor + 1));
                        if ((sbyte)d1 >= 0) distance = (uint)(d0 & 0x7f) | ((uint)d1 << 7);
                        else if (!OctreeCodec.TryReadVarUInt(data[..bodyLen], ref cursor, out distance)) return false;
                    }
                    if (bit == 0 || distance == 0 || distance > (uint)(nodeStart - HeaderSize))
                        return false;
                    nodeOffset = nodeStart - (int)distance;
                    continue;
                }
            }
#endif

            var body = data[..bodyLen];
            for (var index = 0; index < child; index++)
            {
                if ((uniformMask & (1 << index)) != 0)
                {
                    if (!SkipValue(body, ref cursor)) return false;
                }
                else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out _)) return false;
            }

            if (isUniform)
            {
                if (!TryReadValue(body, ref cursor, out value)) return false;
                lodLevel = bit;
                return true;
            }
            if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out var slowDistance) ||
                bit == 0 || slowDistance == 0 || slowDistance > (uint)(nodeStart - HeaderSize))
                return false;
            nodeOffset = nodeStart - (int)slowDistance;
        }
        return false;
    }

    internal static bool TryPatchSingleLeaf(ReadOnlySpan<byte> data, Span<byte> destination,
        int levels, int x, int y, int z, TStorage value)
    {
        if (levels == 0 || (data[1] & StorageKindMask) != (byte)StorageKind.Tree) return false;
        var body = (ReadOnlySpan<byte>)data[..^1];
        var nodeOffset = body.Length - data[^1];
        for (var bit = levels - 1; bit >= 0; bit--)
        {
            var nodeStart = nodeOffset;
            var cursor = nodeStart;
            var mask = body[cursor++];
            var child = (((x >> bit) & 1) << 2) | (((y >> bit) & 1) << 1) | ((z >> bit) & 1);
            for (var index = 0; index < child; index++)
            {
                if ((mask & (1 << index)) != 0)
                {
                    if (!SkipValue(body, ref cursor)) return false;
                }
                else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out _)) return false;
            }
            var valueOffset = cursor;
            if ((mask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out _) || bit != 0) return false;
                var width = cursor - valueOffset;
                var remaining = value;
                var newWidth = 1;
                while (StorageInteger<TStorage>.HasMoreThanSevenBits(remaining))
                {
                    remaining = StorageInteger<TStorage>.ShiftRightSeven(remaining);
                    newWidth++;
                }
                if (newWidth != width) return false;
                if (destination.IsEmpty) return true;
                for (var index = 0; index < width - 1; index++)
                {
                    destination[valueOffset + index] = (byte)(StorageInteger<TStorage>.LowByte(value) | 0x80);
                    value = StorageInteger<TStorage>.ShiftRightSeven(value);
                }
                destination[valueOffset + width - 1] = StorageInteger<TStorage>.LowByte(value);
                return true;
            }
            if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out var distance) ||
                bit == 0 || distance == 0 || distance > (uint)(nodeStart - HeaderSize)) return false;
            nodeOffset = nodeStart - (int)distance;
        }
        return false;
    }

    internal static bool TryCopyTo(ReadOnlySpan<byte> data, int levels, StorageKind storageKind,
        Span<TStorage> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
    {
        DenseVoxel.Validate(layout);
        var count = OctreeCodec.GetVoxelCount(levels);
        if (destination.Length < count || MemoryMarshal.AsBytes(destination[..count]).Overlaps(data) ||
            !IsWellFormed(data, levels, storageKind))
            return false;

        destination = destination[..count];
        if (storageKind == StorageKind.Uniform)
        {
            var cursor = HeaderSize;
            if (!TryReadValue(data, ref cursor, out var value) || cursor != data.Length) return false;
            destination.Fill(value);
            return true;
        }
        if (storageKind == StorageKind.Dense)
        {
            ReadDense(data[HeaderSize..], destination, levels, layout);
            return true;
        }
        var body = data[..^1];
        if (layout == DenseVoxelLayout.Morton)
            return TryDecodeMortonNode(body, body.Length - data[^1], levels, destination);
        return TryDecodeNode(body, body.Length - data[^1], levels, 1 << levels, 0,
            new LinearStrides(layout, 1 << levels), destination);
    }

    internal static bool TryReadValue(ReadOnlySpan<byte> data, ref int offset, out TStorage value)
    {
        value = default;
        var start = offset;
        for (var shift = 0; shift < StorageInteger<TStorage>.BitCount; shift += 7)
        {
            if ((uint)offset >= (uint)data.Length) return false;
            var current = data[offset++];
            var payload = (byte)(current & 0x7f);
            if (!StorageInteger<TStorage>.TryAppendSevenBits(ref value, payload, shift)) return false;
            if ((current & 0x80) == 0)
                return offset - start == 1 || payload != 0;
        }
        return false;
    }

    internal static bool TryReadFixedValue(ReadOnlySpan<byte> data, int offset, out TStorage value)
    {
        value = default;
        if ((uint)offset > (uint)data.Length || data.Length - offset < ValueSize)
            return false;
        value = ReadLittleEndian(data.Slice(offset, ValueSize));
        return true;
    }

    private static bool SkipValue(ReadOnlySpan<byte> data, ref int offset)
    {
        return TryReadValue(data, ref offset, out _);
    }

    private static void ValidateSource(ReadOnlySpan<TStorage> source, int levels)
    {
        OctreeCodec.ValidateLevels(levels);
        var expected = OctreeCodec.GetVoxelCount(levels);
        if (source.Length != expected)
            throw new ArgumentException(
                $"Source must contain exactly {expected} elements for {levels} levels; it contains {source.Length}.",
                nameof(source));
    }

    private static int GetDenseSize(int valueCount) => checked(HeaderSize + (valueCount * ValueSize));

    private static void WriteHeader(Span<byte> destination, int levels, StorageKind storageKind)
    {
        destination[0] = Magic;
        destination[1] = (byte)((Version << VersionShift) | (levels << LevelShift) | (byte)storageKind);
        destination[2] = GetSizeCode();
    }

    private static byte GetSizeCode() => ValueSize switch
    {
        1 => 0, 2 => 1, 4 => 2, 8 => 3, 16 => 4,
        _ => throw new InvalidOperationException("Invalid generic codec storage size.")
    };

    private static void WriteDense(ReadOnlySpan<TStorage> source, Span<byte> destination,
        int levels, DenseVoxelLayout layout)
    {
        if (layout != DenseVoxelLayout.Linear)
        {
            if (BitConverter.IsLittleEndian)
            {
                DenseVoxel.ConvertLayout(source, MemoryMarshal.Cast<byte, TStorage>(destination), levels, layout, DenseVoxelLayout.Linear);
                return;
            }
            var side = 1 << levels;
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
            for (var z = 0; z < side; z++)
                WriteLittleEndian(destination.Slice(((x * side + y) * side + z) * ValueSize, ValueSize),
                    source[DenseVoxel.Index(x, y, z, side, layout)]);
            return;
        }
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(source).CopyTo(destination);
            return;
        }
        for (var index = 0; index < source.Length; index++)
            WriteLittleEndian(destination.Slice(index * ValueSize, ValueSize), source[index]);
    }

    internal static void ReadDense(ReadOnlySpan<byte> source, Span<TStorage> destination,
        int levels, DenseVoxelLayout layout)
    {
        if (BitConverter.IsLittleEndian)
        {
            var values = MemoryMarshal.Cast<byte, TStorage>(source);
            if (layout == DenseVoxelLayout.Linear) values.CopyTo(destination);
            else DenseVoxel.ConvertLayout(values, destination, levels, DenseVoxelLayout.Linear, layout);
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
                    ReadLittleEndian(source.Slice(index++ * ValueSize, ValueSize));
            return;
        }
        for (var index = 0; index < destination.Length; index++)
            destination[index] = ReadLittleEndian(source.Slice(index * ValueSize, ValueSize));
    }

    private static void WriteLittleEndian(Span<byte> destination, TStorage value)
    {
#if NETSTANDARD2_1
        MemoryMarshal.Write(destination, ref value);
#else
        MemoryMarshal.Write(destination, in value);
#endif
        if (!BitConverter.IsLittleEndian) Reverse(destination);
    }

    private static TStorage ReadLittleEndian(ReadOnlySpan<byte> source)
    {
        if (BitConverter.IsLittleEndian) return MemoryMarshal.Read<TStorage>(source);
        Span<byte> temporary = stackalloc byte[16];
        source.CopyTo(temporary);
        var bytes = temporary[..ValueSize];
        Reverse(bytes);
        return MemoryMarshal.Read<TStorage>(bytes);
    }

    private static void Reverse(Span<byte> bytes)
    {
        for (var left = 0; left < bytes.Length / 2; left++)
        {
            var right = bytes.Length - left - 1;
            (bytes[left], bytes[right]) = (bytes[right], bytes[left]);
        }
    }

    private static bool BuildRoot(ReadOnlySpan<TStorage> source, int levels, DenseVoxelLayout layout,
        ref OctreeWriter writer, out SubtreeResult result, int mortonPrefix = -1) => layout == DenseVoxelLayout.Morton
        ? BuildMortonSubtree(source, levels, mortonPrefix, ref writer, out result)
        : BuildLinearSubtree(source, levels, 0, 1 << levels, 1 << (levels * 2),
            new LinearStrides(layout, 1 << levels), ref writer, out result);

    private static bool BuildLinearSubtree(ReadOnlySpan<TStorage> source, int level, int baseIndex,
        int rowStride, int planeStride,
        in LinearStrides strides, ref OctreeWriter writer, out SubtreeResult result)
    {
        if (level == 0)
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

        if (level >= 2 && IsUniformRegion(source, baseIndex, 1 << level, rowStride, planeStride))
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

        var subtreeStart = writer.Position;
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        var half = 1 << (level - 1);
        var allUniform = true;
        var firstValue = default(TStorage);

        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);
            if (!BuildLinearSubtree(source, level - 1, childBase, rowStride, planeStride,
                    strides, ref writer, out children[child]))
            {
                result = default;
                return false;
            }
            if (child == 0) firstValue = children[child].Value;
            if (!children[child].IsUniform || !children[child].Value.Equals(firstValue)) allUniform = false;
        }

        if (allUniform)
        {
            writer.Rewind(subtreeStart);
            result = SubtreeResult.Uniform(firstValue);
            return true;
        }

        return WriteNode(children, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int UniformPrefixLength(ReadOnlySpan<TStorage> source)
    {
        var value = source[0];
#if NET10_0_OR_GREATER
        var length = source.IndexOfAnyExcept(value);
        return length < 0 ? source.Length : length;
#else
        var length = 1;
        while (length < source.Length && source[length].Equals(value)) length++;
        return length;
#endif
    }

    private static bool BuildMortonSubtree(ReadOnlySpan<TStorage> source, int level, int uniformPrefix,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        var value = source[0];
        if (uniformPrefix < 0) uniformPrefix = UniformPrefixLength(source);
        if (uniformPrefix == source.Length)
        {
            result = SubtreeResult.Uniform(value);
            return true;
        }

        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
        var childCount = source.Length >> 3;
        for (var child = 0; child < 8; child++)
        {
            var start = OctreeCodec.MortonChild(child) * childCount;
            if (start + childCount <= uniformPrefix)
                children[child] = SubtreeResult.Uniform(value);
            else if (level == 1)
                children[child] = SubtreeResult.Uniform(source[start]);
            // Preserve the known first run and its mismatch instead of rescanning it at each depth.
            else if (!BuildMortonSubtree(source.Slice(start, childCount), level - 1,
                         start < uniformPrefix ? uniformPrefix - start : -1, ref writer, out children[child]))
            {
                result = default;
                return false;
            }
        }
        return WriteNode(children, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteNode(scoped ReadOnlySpan<SubtreeResult> children,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        byte uniformMask = 0;
        for (var child = 0; child < 8; child++)
            if (children[child].IsUniform) uniformMask |= (byte)(1 << child);

        var nodeOffset = writer.Position;
        if (!writer.WriteByte(uniformMask))
        {
            result = default;
            return false;
        }
        for (var child = 0; child < 8; child++)
        {
            var written = children[child].IsUniform
                ? writer.WriteValue(children[child].Value)
                : writer.WriteVarUInt((uint)(nodeOffset - children[child].NodeOffset));
            if (!written)
            {
                result = default;
                return false;
            }
        }
        result = SubtreeResult.Node(nodeOffset);
        return true;
    }

    private static bool IsUniform(ReadOnlySpan<TStorage> source)
    {
#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<TStorage>() <= sizeof(ulong))
            return source.IndexOfAnyExcept(source[0]) < 0;
#endif
        // Storage cells are padding-free unsigned integers, including VoxelUInt128.
        // Equal adjacent cells imply a uniform region. Byte spans let the runtime
        // vectorize every storage width without invoking user-defined equality.
        return MemoryMarshal.AsBytes(source[1..]).SequenceEqual(MemoryMarshal.AsBytes(source[..^1]));
    }

    private static bool IsUniformRegion(ReadOnlySpan<TStorage> source, int start, int size,
        int rowStride, int planeStride)
    {
        ref TStorage srcRef = ref MemoryMarshal.GetReference(source);
        var value = Unsafe.Add(ref srcRef, (nuint)(uint)start);
        int last = size - 1;
        if (!Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * planeStride + last * rowStride + last)).Equals(value) ||
            !Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * rowStride)).Equals(value) ||
            !Unsafe.Add(ref srcRef, (nuint)(uint)(start + last * planeStride + last)).Equals(value) ||
            !Unsafe.Add(ref srcRef, (nuint)(uint)(start + (size >> 1) * planeStride + (size >> 1) * rowStride + (size >> 1))).Equals(value))
            return false;

        if (size == rowStride) return IsUniform(source.Slice(start, size * size * size));
        for (var x = 0; x < size; x++)
        {
            var plane = start + x * planeStride;
            for (var y = 0; y < size; y++)
            {
                var row = source.Slice(plane + y * rowStride, size);
#if NET10_0_OR_GREATER
                if (Unsafe.SizeOf<TStorage>() <= sizeof(ulong))
                {
                    if (row.IndexOfAnyExcept(value) >= 0) return false;
                    continue;
                }
#endif
                if (!row[0].Equals(value) || !IsUniform(row)) return false;
            }
        }
        return true;
    }

    private static bool TryValidateNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        out int subtreeStart, out int nodeEnd)
    {
        subtreeStart = default;
        nodeEnd = default;
        if (level <= 0 || (uint)nodeOffset >= (uint)body.Length) return false;

        var cursor = nodeOffset;
        var uniformMask = body[cursor++];
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out values[child])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

        nodeEnd = cursor;
        if (level == 1 && uniformMask != byte.MaxValue) return false;
        if (uniformMask == byte.MaxValue)
        {
            var collapsible = true;
            for (var child = 1; child < 8; child++) collapsible &= values[child].Equals(values[0]);
            if (collapsible) return false;
        }

        var expectedEnd = nodeOffset;
        for (var child = 7; child >= 0; child--)
        {
            if ((uniformMask & (1 << child)) != 0) continue;
            var distance = distances[child];
            if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize)) return false;
            var childOffset = nodeOffset - (int)distance;
            if (!TryValidateNode(body, childOffset, level - 1, out var childStart, out var childEnd) ||
                childEnd != expectedEnd) return false;
            expectedEnd = childStart;
        }
        subtreeStart = expectedEnd;
        return true;
    }

    private static bool TryDecodeNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        int sideLength, int baseIndex, in LinearStrides strides, Span<TStorage> destination)
    {
        var cursor = nodeOffset;
        if ((uint)cursor >= (uint)body.Length) return false;
        var uniformMask = body[cursor++];
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out values[child])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

        var half = 1 << (level - 1);
        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);
            if ((uniformMask & (1 << child)) != 0)
            {
                FillRegion(destination, sideLength, childBase, half, values[child]);
                continue;
            }
            if (level == 1 || !TryDecodeNode(body, nodeOffset - (int)distances[child], level - 1,
                    sideLength, childBase, strides, destination)) return false;
        }
        return true;
    }

    internal static bool TryDecodeMortonNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        Span<TStorage> destination)
    {
        if (level <= 0 || nodeOffset < HeaderSize || nodeOffset >= body.Length) return false;
        var cursor = nodeOffset;
        var uniformMask = body[cursor++];
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out values[child])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

        var childCount = destination.Length >> 3;
        for (var morton = 0; morton < 8; morton++)
        {
            var child = OctreeCodec.MortonChild(morton);
            var output = destination.Slice(morton * childCount, childCount);
            if ((uniformMask & (1 << child)) != 0) output.Fill(values[child]);
            else
            {
                var distance = distances[child];
                if (level == 1 || distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                    !TryDecodeMortonNode(body, nodeOffset - (int)distance, level - 1, output)) return false;
            }
        }
        return true;
    }

    private static void FillRegion(Span<TStorage> destination, int sideLength,
        int baseIndex, int size, TStorage value)
    {
        // A cube spans the same physical rows under every axis permutation.
        var planeStride = sideLength * sideLength;
        for (var offsetX = 0; offsetX < size; offsetX++)
        {
            var plane = baseIndex + offsetX * planeStride;
            for (var offsetY = 0; offsetY < size; offsetY++)
                destination.Slice(plane + offsetY * sideLength, size).Fill(value);
        }
    }

    private readonly struct SubtreeResult
    {
        private SubtreeResult(bool isUniform, TStorage value, int nodeOffset)
        {
            IsUniform = isUniform;
            Value = value;
            NodeOffset = nodeOffset;
        }
        internal bool IsUniform { get; }
        internal TStorage Value { get; }
        internal int NodeOffset { get; }
        internal static SubtreeResult Uniform(TStorage value) => new(true, value, default);
        internal static SubtreeResult Node(int offset) => new(false, default, offset);
    }

    private readonly struct BuildPlan
    {
        private BuildPlan(int encodedLength, StorageKind storageKind, TStorage uniformValue)
        {
            EncodedLength = encodedLength;
            StorageKind = storageKind;
            UniformValue = uniformValue;
        }
        internal int EncodedLength { get; }
        internal StorageKind StorageKind { get; }
        internal TStorage UniformValue { get; }
        internal static BuildPlan Uniform(int encodedLength, TStorage value) => new(encodedLength, StorageKind.Uniform, value);
        internal static BuildPlan Tree(int encodedLength) => new(encodedLength, StorageKind.Tree, default);
        internal static BuildPlan Dense(int encodedLength) => new(encodedLength, StorageKind.Dense, default);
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

        internal bool WriteBytes(ReadOnlySpan<byte> bytes)
        {
            if ((long)Position + bytes.Length > _limit) return false;
            if (!_measureOnly && bytes.Length > 0) bytes.CopyTo(_destination.Slice(Position, bytes.Length));
            Position += bytes.Length;
            return true;
        }

        internal bool WriteByte(byte value)
        {
            if (Position == int.MaxValue || (uint)Position >= (uint)_limit) return false;
            if (!_measureOnly) _destination[Position] = value;
            Position++;
            return true;
        }

        internal bool WriteValue(TStorage value)
        {
            while (StorageInteger<TStorage>.HasMoreThanSevenBits(value))
            {
                if (!WriteByte((byte)(StorageInteger<TStorage>.LowByte(value) | 0x80))) return false;
                value = StorageInteger<TStorage>.ShiftRightSeven(value);
            }
            return WriteByte(StorageInteger<TStorage>.LowByte(value));
        }

        internal bool WriteVarUInt(uint value)
        {
            while (value >= 0x80)
            {
                if (!WriteByte((byte)(value | 0x80))) return false;
                value >>= 7;
            }
            return WriteByte((byte)value);
        }
    }
}
