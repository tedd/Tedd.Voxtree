using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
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

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels == 1)
                return BuildOwned(source, levels, DenseVoxelLayout.Linear);
            var linear = ArrayPool<TStorage>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return BuildOwned(linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<TStorage>.Shared.Return(linear);
            }
        }

        var denseLength = GetDenseSize(source.Length);
        if (ValueSize == sizeof(uint) && OctreeCodec.ProvesDense32(MemoryMarshal.Cast<TStorage, uint>(source)))
            return BuildDenseOwned(source, levels, layout, denseLength);

        if (levels >= 6 && VoxelWorkScheduler.ComputeTargetConcurrency(64, VoxelWorkProfile.ComputeHeavy) > 1)
        {
            var parallel = TryBuildOwnedParallel64(source, levels, layout, denseLength);
            if (parallel is not null)
                return parallel;
        }

        return BuildOwnedSinglePass(source, levels, layout, denseLength);
    }

    private static byte[] BuildOwnedSinglePass(ReadOnlySpan<TStorage> source, int levels,
        DenseVoxelLayout layout, int denseLength)
    {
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

    private readonly unsafe struct ParallelBuild64State
    {
        public readonly TStorage* Source;
        public readonly int SourceLength;
        public readonly int Levels;
        public readonly DenseVoxelLayout Layout;
        public readonly byte* Slab;
        public readonly int SlotCap;
        public readonly int ExactSubCap;
        public readonly GenericParallelSubOctantMeta* Meta;
        public readonly byte* UniformSlots; // 64 bytes stride per worker -> zero false sharing

        public ParallelBuild64State(TStorage* source, int sourceLength, int levels, DenseVoxelLayout layout,
            byte* slab, int slotCap, int exactSubCap, GenericParallelSubOctantMeta* meta, byte* uniformSlots)
        {
            Source = source; SourceLength = sourceLength; Levels = levels; Layout = layout;
            Slab = slab; SlotCap = slotCap; ExactSubCap = exactSubCap; Meta = meta; UniformSlots = uniformSlots;
        }
    }

    private static unsafe void BuildSubOctantWorker(object? overflowObj, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelBuild64State>((void*)statePtr);
        int c0 = idx >> 3;
        int c1 = idx & 7;
        int subLevels = s.Levels - 2;
        Span<byte> slot = new Span<byte>(s.Slab + (long)idx * s.SlotCap, s.SlotCap);
        var writer = new OctreeWriter(slot, startPosition: 0, limit: s.SlotCap);
        bool ok;
        SubtreeResult sub;
        int mortonStart = 0;
        int subCount = 0;
        int side = 0;
        LinearStrides strides = default;
        int childBase = 0;

        if (s.Layout == DenseVoxelLayout.Morton)
        {
            subCount = s.SourceLength >> 6;
            mortonStart = ((OctreeCodec.MortonChild(c0) << 3) | OctreeCodec.MortonChild(c1)) * subCount;
            ok = BuildMortonSubtree(new ReadOnlySpan<TStorage>(s.Source + mortonStart, subCount), subLevels, -1, ref writer, out sub);
        }
        else
        {
            side = 1 << s.Levels;
            strides = new LinearStrides(s.Layout, side);
            childBase = strides.ChildOffset(c0, side >> 1) + strides.ChildOffset(c1, side >> 2);
            ok = BuildLinearSubtree(new ReadOnlySpan<TStorage>(s.Source, s.SourceLength), subLevels,
                childBase, side, side * side, in strides, ref writer, out sub);
        }

        if (!ok && s.ExactSubCap > s.SlotCap)
        {
            var overflow = (byte[]?[])overflowObj!;
            var extra = ArrayPool<byte>.Shared.Rent(s.ExactSubCap);
            var extraWriter = new OctreeWriter(extra.AsSpan(0, s.ExactSubCap), startPosition: 0, limit: s.ExactSubCap);
            ok = s.Layout == DenseVoxelLayout.Morton
                ? BuildMortonSubtree(new ReadOnlySpan<TStorage>(s.Source + mortonStart, subCount), subLevels, -1, ref extraWriter, out sub)
                : BuildLinearSubtree(new ReadOnlySpan<TStorage>(s.Source, s.SourceLength), subLevels,
                    childBase, side, side * side, in strides, ref extraWriter, out sub);

            if (!ok || sub.IsUniform)
            {
                ArrayPool<byte>.Shared.Return(extra);
                if (ok && sub.IsUniform)
                    Unsafe.WriteUnaligned(s.UniformSlots + idx * 64, sub.Value);
                s.Meta[idx] = new GenericParallelSubOctantMeta
                {
                    Completed = ok,
                    IsUniform = ok && sub.IsUniform,
                    Length = 0,
                    RootOffset = 0
                };
                return;
            }

            overflow[idx] = extra;
            s.Meta[idx] = new GenericParallelSubOctantMeta
            {
                Completed = true,
                IsUniform = false,
                Length = extraWriter.Position,
                RootOffset = sub.NodeOffset
            };
            return;
        }

        if (ok && sub.IsUniform)
            Unsafe.WriteUnaligned(s.UniformSlots + idx * 64, sub.Value);
        s.Meta[idx] = new GenericParallelSubOctantMeta
        {
            Completed = ok,
            IsUniform = ok && sub.IsUniform,
            Length = ok && !sub.IsUniform ? writer.Position : 0,
            RootOffset = ok && !sub.IsUniform ? sub.NodeOffset : 0
        };
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe byte[]? TryBuildOwnedParallel64(ReadOnlySpan<TStorage> source, int levels,
        DenseVoxelLayout layout, int denseLength)
    {
        int subVoxels = 1 << ((levels - 2) * 3);
        int exactSubCap = levels <= 7
            ? Math.Min(denseLength, checked((int)(((long)(subVoxels - 1) / 7L) * MaximumNodeSize + 64L)))
            : (denseLength >> 6) + 4096;
        int slotCap = levels <= 6
            ? ((exactSubCap + 127) & ~127)
            : Math.Min(exactSubCap, 16384);
        var profile = layout == DenseVoxelLayout.Morton && levels <= 7
            ? VoxelWorkProfile.CoherenceSensitive
            : VoxelWorkProfile.ComputeHeavy;

        var slab = ArrayPool<byte>.Shared.Rent(64 * slotCap);
        var overflow = ArrayPool<byte[]?>.Shared.Rent(64);
        Array.Clear(overflow, 0, 64);
        GenericParallelSubOctantMeta* meta = stackalloc GenericParallelSubOctantMeta[64];
        byte* uniformSlots = stackalloc byte[64 * 64];
        try
        {
            fixed (TStorage* srcPtr = source)
            fixed (byte* slabPtr = slab)
            {
                var state = new ParallelBuild64State(srcPtr, source.Length, levels, layout,
                    slabPtr, slotCap, exactSubCap, meta, uniformSlots);
#if NET10_0_OR_GREATER
                VoxelWorkScheduler.Execute(64, profile, &BuildSubOctantWorker, overflow, (nint)(&state));
#else
                nint stateAddr = (nint)(&state);
                VoxelWorkScheduler.Execute(64, profile, i => BuildSubOctantWorker(overflow, stateAddr, i));
#endif
            }

            long payloadEnd = HeaderSize;
            Span<SubtreeResult> depth1Children = stackalloc SubtreeResult[8];
            Span<byte> depth1Headers = stackalloc byte[8 * MaximumNodeSize];
            Span<int> depth1HeaderLens = stackalloc int[8];
            Span<SubtreeResult> depth2Children = stackalloc SubtreeResult[8];
            bool allRootUniform = true;
            TStorage rootFirstValue = default;

            for (int c0 = 0; c0 < 8; c0++)
            {
                int baseIdx = c0 << 3;
                bool c0Uniform = true;
                TStorage c0First = meta[baseIdx].IsUniform
                    ? Unsafe.ReadUnaligned<TStorage>(uniformSlots + baseIdx * 64)
                    : default;
                long c0Start = payloadEnd;

                for (int c1 = 0; c1 < 8; c1++)
                {
                    int idx = baseIdx + c1;
                    ref readonly var r = ref meta[idx];
                    if (!r.Completed)
                    {
                        if (levels >= 8) return null;
                        return BuildDenseOwned(source, levels, layout, denseLength);
                    }
                    if (r.IsUniform)
                    {
                        var val = Unsafe.ReadUnaligned<TStorage>(uniformSlots + idx * 64);
                        depth2Children[c1] = SubtreeResult.Uniform(val);
                        if (!val.Equals(c0First)) c0Uniform = false;
                    }
                    else
                    {
                        c0Uniform = false;
                        depth2Children[c1] = SubtreeResult.Node((int)payloadEnd + r.RootOffset);
                        payloadEnd += r.Length;
                    }
                }

                if (c0Uniform)
                {
                    payloadEnd = c0Start;
                    depth1HeaderLens[c0] = 0;
                    depth1Children[c0] = SubtreeResult.Uniform(c0First);
                    if (c0 == 0) rootFirstValue = c0First;
                    else if (!c0First.Equals(rootFirstValue)) allRootUniform = false;
                }
                else
                {
                    allRootUniform = false;
                    if (payloadEnd + MinimumNodeSize + 1 >= denseLength)
                        return BuildDenseOwned(source, levels, layout, denseLength);

                    int c0NodeOffset = (int)payloadEnd;
                    var hdrSlice = depth1Headers.Slice(c0 * MaximumNodeSize, MaximumNodeSize);
                    var hdrWriter = new OctreeWriter(hdrSlice, startPosition: 0, limit: MaximumNodeSize);
                    byte mask = 0;
                    for (int c1 = 0; c1 < 8; c1++)
                        if (depth2Children[c1].IsUniform) mask |= (byte)(1 << c1);
                    hdrWriter.WriteByte(mask);
                    for (int c1 = 0; c1 < 8; c1++)
                    {
                        if (depth2Children[c1].IsUniform)
                            hdrWriter.WriteValue(depth2Children[c1].Value);
                        else
                            hdrWriter.WriteVarUInt((uint)(c0NodeOffset - depth2Children[c1].NodeOffset));
                    }
                    int hdrLen = hdrWriter.Position;
                    depth1HeaderLens[c0] = hdrLen;
                    depth1Children[c0] = SubtreeResult.Node(c0NodeOffset);
                    payloadEnd += hdrLen;
                }
            }

            if (allRootUniform)
                return BuildUniformOwned(rootFirstValue, levels);

            if (payloadEnd + MinimumNodeSize + 1 >= denseLength)
                return BuildDenseOwned(source, levels, layout, denseLength);

            Span<byte> rootScratch = stackalloc byte[MaximumNodeSize];
            var rootWriter = new OctreeWriter(rootScratch, startPosition: 0, limit: MaximumNodeSize);
            int rootNodeOffset = (int)payloadEnd;
            byte rootMask = 0;
            for (int c0 = 0; c0 < 8; c0++)
                if (depth1Children[c0].IsUniform) rootMask |= (byte)(1 << c0);
            rootWriter.WriteByte(rootMask);
            for (int c0 = 0; c0 < 8; c0++)
            {
                if (depth1Children[c0].IsUniform)
                    rootWriter.WriteValue(depth1Children[c0].Value);
                else
                    rootWriter.WriteVarUInt((uint)(rootNodeOffset - depth1Children[c0].NodeOffset));
            }
            int rootLen = rootWriter.Position;
            if (rootLen < MinimumNodeSize || rootLen > MaximumNodeSize || rootLen > byte.MaxValue)
                return BuildDenseOwned(source, levels, layout, denseLength);
            int totalLength = rootNodeOffset + rootLen + 1;
            if (totalLength >= denseLength)
                return BuildDenseOwned(source, levels, layout, denseLength);

#if NET10_0_OR_GREATER
            var encoded = GC.AllocateUninitializedArray<byte>(totalLength);
#else
            var encoded = new byte[totalLength];
#endif
            WriteHeader(encoded, levels, StorageKind.Tree);
            int dstPos = HeaderSize;
            for (int c0 = 0; c0 < 8; c0++)
            {
                int hdrLen = depth1HeaderLens[c0];
                if (hdrLen == 0) continue;
                int baseIdx = c0 << 3;
                for (int c1 = 0; c1 < 8; c1++)
                {
                    int idx = baseIdx + c1;
                    int len = meta[idx].Length;
                    if (len > 0)
                    {
                        if (overflow[idx] is { } extra)
                            extra.AsSpan(0, len).CopyTo(encoded.AsSpan(dstPos, len));
                        else
                            slab.AsSpan(idx * slotCap, len).CopyTo(encoded.AsSpan(dstPos, len));
                        dstPos += len;
                    }
                }
                depth1Headers.Slice(c0 * MaximumNodeSize, hdrLen).CopyTo(encoded.AsSpan(dstPos, hdrLen));
                dstPos += hdrLen;
            }
            rootScratch[..rootLen].CopyTo(encoded.AsSpan(dstPos, rootLen));
            encoded[totalLength - 1] = (byte)rootLen;
            return encoded;
        }
        finally
        {
            for (int i = 0; i < 64; i++)
            {
                if (overflow[i] is { } b)
                {
                    ArrayPool<byte>.Shared.Return(b);
                    overflow[i] = null;
                }
            }
            ArrayPool<byte[]?>.Shared.Return(overflow);
            ArrayPool<byte>.Shared.Return(slab);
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
        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return CreateBuildPlan(source, levels, DenseVoxelLayout.Linear);
            var linear = ArrayPool<TStorage>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return CreateBuildPlan(linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Linear);
            }
            finally
            {
                ArrayPool<TStorage>.Shared.Return(linear);
            }
        }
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

        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return TryBuildCore(source, levels, destination, out bytesWritten, DenseVoxelLayout.Linear, -1);
            var linear = ArrayPool<TStorage>.Shared.Rent(source.Length);
            try
            {
                DenseVoxel.ConvertLayout(source, linear.AsSpan(0, source.Length), levels, DenseVoxelLayout.Brick4x4x4, DenseVoxelLayout.Linear);
                return TryBuildCore(linear.AsSpan(0, source.Length), levels, destination, out bytesWritten, DenseVoxelLayout.Linear, -1);
            }
            finally
            {
                ArrayPool<TStorage>.Shared.Return(linear);
            }
        }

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
        Span<TStorage> destination, DenseVoxelLayout layout = DenseVoxelLayout.Linear, bool trusted = false)
    {
        DenseVoxel.Validate(layout);
        var count = OctreeCodec.GetVoxelCount(levels);
        if (destination.Length < count || MemoryMarshal.AsBytes(destination[..count]).Overlaps(data) ||
            (!trusted && !IsWellFormed(data, levels, storageKind)))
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
        if (layout == DenseVoxelLayout.Brick4x4x4)
        {
            if (levels <= 1)
                return TryCopyTo(data, levels, storageKind, destination, DenseVoxelLayout.Linear, trusted: true);
            var linear = ArrayPool<TStorage>.Shared.Rent(count);
            try
            {
                if (!TryCopyTo(data, levels, storageKind, linear.AsSpan(0, count), DenseVoxelLayout.Linear, trusted: true))
                    return false;
                DenseVoxel.ConvertLayout(linear.AsSpan(0, count), destination, levels, DenseVoxelLayout.Linear, DenseVoxelLayout.Brick4x4x4);
                return true;
            }
            finally
            {
                ArrayPool<TStorage>.Shared.Return(linear);
            }
        }
        var body = data[..^1];
        int rootOffset = body.Length - data[^1];
        if (levels >= 6 && VoxelWorkScheduler.ComputeTargetConcurrency(64, VoxelWorkProfile.ComputeHeavy) > 1)
            return TryDecodeRootParallel(body, rootOffset, levels, layout, destination);
        if (layout == DenseVoxelLayout.Morton)
            return TryDecodeMortonNode(body, rootOffset, levels, destination);
        return TryDecodeNode(body, rootOffset, levels, 1 << levels, 0,
            new LinearStrides(layout, 1 << levels), destination);
    }

    private readonly unsafe struct ParallelDecode64State
    {
        public readonly byte* Body;
        public readonly int BodyLength;
        public readonly TStorage* Destination;
        public readonly int DestinationLength;
        public readonly int Levels;
        public readonly DenseVoxelLayout Layout;
        public readonly byte* SubUniform;
        public readonly TStorage* SubValues;
        public readonly int* SubOffsets;
        public readonly int* Failed;
        public readonly int UnitBit;
        public readonly int TaskGroupSize; // 1 = 64 tasks, 2 = 32 tasks, 4 = 16 tasks

        public ParallelDecode64State(byte* body, int bodyLength, TStorage* destination, int destinationLength,
            int levels, DenseVoxelLayout layout, byte* subUniform, TStorage* subValues, int* subOffsets,
            int* failed, int unitBit, int taskGroupSize)
        {
            Body = body; BodyLength = bodyLength; Destination = destination; DestinationLength = destinationLength;
            Levels = levels; Layout = layout; SubUniform = subUniform; SubValues = subValues;
            SubOffsets = subOffsets; Failed = failed; UnitBit = unitBit; TaskGroupSize = taskGroupSize;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExpandNonUnitBits(int pair, int unitBit) => unitBit switch
    {
        0 => pair << 1,
        1 => ((pair & 2) << 1) | (pair & 1),
        _ => pair
    };

    private static unsafe void DecodeMortonSubOctantWorker(object? _, nint statePtr, int idx)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelDecode64State>((void*)statePtr);
        int subCount = s.DestinationLength >> 6;
        var output = new Span<TStorage>(s.Destination + idx * subCount, subCount);
        if (s.SubUniform[idx] != 0)
        {
            output.Fill(s.SubValues[idx]);
            return;
        }
        var body = new ReadOnlySpan<byte>(s.Body, s.BodyLength);
        if (!TryDecodeMortonNode(body, s.SubOffsets[idx], s.Levels - 2, output))
            Volatile.Write(ref *s.Failed, 1);
    }

    private static unsafe void DecodeLinearSubOctantWorker(object? _, nint statePtr, int taskIdx)
    {
        ref readonly var s = ref Unsafe.AsRef<ParallelDecode64State>((void*)statePtr);
        var body = new ReadOnlySpan<byte>(s.Body, s.BodyLength);
        var dst = new Span<TStorage>(s.Destination, s.DestinationLength);
        int side = 1 << s.Levels;
        int half = side >> 1;
        int quarter = side >> 2;
        int subLevel = s.Levels - 2;
        var strides = new LinearStrides(s.Layout, side);

        if (s.TaskGroupSize == 1)
        {
            int c0 = taskIdx >> 3;
            int c1 = taskIdx & 7;
            int childBase = strides.ChildOffset(c0, half) + strides.ChildOffset(c1, quarter);
            if (s.SubUniform[taskIdx] != 0)
                FillRegion(dst, side, childBase, quarter, s.SubValues[taskIdx]);
            else if (!TryDecodeNode(body, s.SubOffsets[taskIdx], subLevel, side, childBase, in strides, dst))
                Volatile.Write(ref *s.Failed, 1);
            return;
        }

        int unitMask = 1 << s.UnitBit;
        if (s.TaskGroupSize == 2)
        {
            int c0 = taskIdx >> 2;
            int c1Lo = ExpandNonUnitBits(taskIdx & 3, s.UnitBit);
            int c0Base = strides.ChildOffset(c0, half);
            int idx0 = (c0 << 3) | c1Lo;
            int idx1 = idx0 | unitMask;
            int base0 = c0Base + strides.ChildOffset(c1Lo, quarter);
            int base1 = c0Base + strides.ChildOffset(c1Lo | unitMask, quarter);
            if (s.SubUniform[idx0] != 0)
                FillRegion(dst, side, base0, quarter, s.SubValues[idx0]);
            else if (!TryDecodeNode(body, s.SubOffsets[idx0], subLevel, side, base0, in strides, dst))
                Volatile.Write(ref *s.Failed, 1);
            if (s.SubUniform[idx1] != 0)
                FillRegion(dst, side, base1, quarter, s.SubValues[idx1]);
            else if (!TryDecodeNode(body, s.SubOffsets[idx1], subLevel, side, base1, in strides, dst))
                Volatile.Write(ref *s.Failed, 1);
            return;
        }

        // TaskGroupSize == 4 (16 cache-line-aligned full-row tasks)
        int c0Lo = ExpandNonUnitBits(taskIdx >> 2, s.UnitBit);
        int c1Lo4 = ExpandNonUnitBits(taskIdx & 3, s.UnitBit);
        for (int u0 = 0; u0 <= unitMask; u0 += unitMask)
        {
            int c0 = c0Lo | u0;
            int c0Base = strides.ChildOffset(c0, half);
            for (int u1 = 0; u1 <= unitMask; u1 += unitMask)
            {
                int c1 = c1Lo4 | u1;
                int idx = (c0 << 3) | c1;
                int childBase = c0Base + strides.ChildOffset(c1, quarter);
                if (s.SubUniform[idx] != 0)
                    FillRegion(dst, side, childBase, quarter, s.SubValues[idx]);
                else if (!TryDecodeNode(body, s.SubOffsets[idx], subLevel, side, childBase, in strides, dst))
                    Volatile.Write(ref *s.Failed, 1);
            }
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static unsafe bool TryDecodeRootParallel(ReadOnlySpan<byte> body, int rootOffset, int levels,
        DenseVoxelLayout layout, Span<TStorage> destination)
    {
        if ((uint)rootOffset >= (uint)body.Length) return false;
        int cursor = rootOffset;
        byte rootMask = body[cursor++];
        TStorage* rootVals = stackalloc TStorage[8];
        uint* rootDists = stackalloc uint[8];
        for (int c = 0; c < 8; c++)
        {
            if ((rootMask & (1 << c)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out rootVals[c])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out rootDists[c])) return false;
        }

        byte* subUniform = stackalloc byte[64];
        TStorage* subValues = stackalloc TStorage[64];
        int* subOffsets = stackalloc int[64];
        TStorage* c1Vals = stackalloc TStorage[8];
        uint* c1Dists = stackalloc uint[8];
        bool isMorton = layout == DenseVoxelLayout.Morton;

        for (int outer = 0; outer < 8; outer++)
        {
            int c0 = isMorton ? OctreeCodec.MortonChild(outer) : outer;
            if ((rootMask & (1 << c0)) != 0)
            {
                TStorage val = rootVals[c0];
                int baseIdx = outer << 3;
                for (int inner = 0; inner < 8; inner++)
                {
                    subUniform[baseIdx + inner] = 1;
                    subValues[baseIdx + inner] = val;
                }
                continue;
            }

            uint dist0 = rootDists[c0];
            if (dist0 == 0 || dist0 > (uint)(rootOffset - HeaderSize)) return false;
            int c0Off = rootOffset - (int)dist0;
            if ((uint)c0Off >= (uint)body.Length) return false;
            int c0Cursor = c0Off;
            byte c0Mask = body[c0Cursor++];
            for (int c = 0; c < 8; c++)
            {
                if ((c0Mask & (1 << c)) != 0)
                {
                    if (!TryReadValue(body, ref c0Cursor, out c1Vals[c])) return false;
                }
                else if (!OctreeCodec.TryReadVarUInt(body, ref c0Cursor, out c1Dists[c])) return false;
            }

            int baseSlot = outer << 3;
            for (int inner = 0; inner < 8; inner++)
            {
                int c1 = isMorton ? OctreeCodec.MortonChild(inner) : inner;
                int slot = baseSlot + inner;
                if ((c0Mask & (1 << c1)) != 0)
                {
                    subUniform[slot] = 1;
                    subValues[slot] = c1Vals[c1];
                }
                else
                {
                    uint dist1 = c1Dists[c1];
                    if (dist1 == 0 || dist1 > (uint)(c0Off - HeaderSize)) return false;
                    subUniform[slot] = 0;
                    subOffsets[slot] = c0Off - (int)dist1;
                }
            }
        }

        int taskCount;
        int taskGroupSize = 1;
        int unitBit = 0;
        if (isMorton)
        {
            taskCount = 64;
        }
        else
        {
            int side = 1 << levels;
            var strides = new LinearStrides(layout, side);
            unitBit = strides.Z == 1 ? 0 : (strides.Y == 1 ? 1 : 2);
            int quarterBytes = (side >> 2) * ValueSize;
            int halfBytes = (side >> 1) * ValueSize;
            if (quarterBytes >= 64) { taskCount = 64; taskGroupSize = 1; }
            else if (halfBytes >= 64) { taskCount = 32; taskGroupSize = 2; }
            else { taskCount = 16; taskGroupSize = 4; }
        }

        int failed = 0;
        fixed (byte* bodyPtr = body)
        fixed (TStorage* dstPtr = destination)
        {
            var state = new ParallelDecode64State(bodyPtr, body.Length, dstPtr, destination.Length,
                levels, layout, subUniform, subValues, subOffsets, &failed, unitBit, taskGroupSize);
#if NET10_0_OR_GREATER
            if (isMorton)
                VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, &DecodeMortonSubOctantWorker, null, (nint)(&state));
            else
                VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, &DecodeLinearSubOctantWorker, null, (nint)(&state));
#else
            nint stateAddr = (nint)(&state);
            if (isMorton)
                VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, idx => DecodeMortonSubOctantWorker(null, stateAddr, idx));
            else
                VoxelWorkScheduler.Execute(taskCount, VoxelWorkProfile.ComputeHeavy, idx => DecodeLinearSubOctantWorker(null, stateAddr, idx));
#endif
        }
        return failed == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TStorage FromSingleByte(byte b)
    {
        if (Unsafe.SizeOf<TStorage>() == 1) return Unsafe.As<byte, TStorage>(ref b);
        if (Unsafe.SizeOf<TStorage>() == 2) { ushort v = b; return Unsafe.As<ushort, TStorage>(ref v); }
        if (Unsafe.SizeOf<TStorage>() == 4) { uint v = b; return Unsafe.As<uint, TStorage>(ref v); }
        if (Unsafe.SizeOf<TStorage>() == 8) { ulong v = b; return Unsafe.As<ulong, TStorage>(ref v); }
        var w = new VoxelUInt128 { Low = b, High = 0 };
        return Unsafe.As<VoxelUInt128, TStorage>(ref w);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadValue(ReadOnlySpan<byte> data, ref int offset, out TStorage value)
    {
        if ((uint)offset >= (uint)data.Length)
        {
            value = default;
            return false;
        }
        byte b0 = Unsafe.Add(ref MemoryMarshal.GetReference(data), (nuint)(uint)offset);
        if ((sbyte)b0 >= 0)
        {
            offset++;
            value = FromSingleByte(b0);
            return true;
        }
        if (Unsafe.SizeOf<TStorage>() == 1)
        {
            if ((uint)(offset + 1) >= (uint)data.Length)
            {
                value = default;
                return false;
            }
            byte b1 = Unsafe.Add(ref MemoryMarshal.GetReference(data), (nuint)(uint)(offset + 1));
            if (b1 != 1)
            {
                value = default;
                return false;
            }
            offset += 2;
            value = Unsafe.As<byte, TStorage>(ref b0);
            return true;
        }
        if (Unsafe.SizeOf<TStorage>() == 2)
        {
            if (!OctreeCodec.TryReadVarUInt(data, ref offset, out uint v) || v > ushort.MaxValue)
            {
                value = default;
                return false;
            }
            ushort us = (ushort)v;
            value = Unsafe.As<ushort, TStorage>(ref us);
            return true;
        }
        if (Unsafe.SizeOf<TStorage>() == 4)
        {
            if (!OctreeCodec.TryReadVarUInt(data, ref offset, out uint v))
            {
                value = default;
                return false;
            }
            value = Unsafe.As<uint, TStorage>(ref v);
            return true;
        }
        return TryReadValueWide(data, ref offset, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadValueWide(ReadOnlySpan<byte> data, ref int offset, out TStorage value)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PermuteMorton8Bytes(ulong m) =>
        (m & 0xFF00FF00_00FF00FFUL) |
        ((m & 0x00000000_FF00FF00UL) << 24) |
        ((m & 0x00FF00FF_00000000UL) >> 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ToSingleByteOrHigh(TStorage value)
    {
        if (Unsafe.SizeOf<TStorage>() == 1)
            return Unsafe.As<TStorage, byte>(ref value);
        if (Unsafe.SizeOf<TStorage>() == 2)
            return Unsafe.As<TStorage, ushort>(ref value);
        if (Unsafe.SizeOf<TStorage>() == 4)
            return Unsafe.As<TStorage, uint>(ref value);
        if (Unsafe.SizeOf<TStorage>() == 8)
        {
            ulong v = Unsafe.As<TStorage, ulong>(ref value);
            return v < 0x80UL ? (uint)v : 0x80u;
        }
        var w = Unsafe.As<TStorage, VoxelUInt128>(ref value);
        return (w.High == 0 && w.Low < 0x80UL) ? (uint)w.Low : 0x80u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TStorage FromLowByte(byte b)
    {
        if (Unsafe.SizeOf<TStorage>() == 1)
            return Unsafe.As<byte, TStorage>(ref b);
        if (Unsafe.SizeOf<TStorage>() == 2)
        {
            ushort u = b;
            return Unsafe.As<ushort, TStorage>(ref u);
        }
        if (Unsafe.SizeOf<TStorage>() == 4)
        {
            uint u = b;
            return Unsafe.As<uint, TStorage>(ref u);
        }
        if (Unsafe.SizeOf<TStorage>() == 8)
        {
            ulong u = b;
            return Unsafe.As<ulong, TStorage>(ref u);
        }
        var w = new VoxelUInt128 { Low = b, High = 0 };
        return Unsafe.As<VoxelUInt128, TStorage>(ref w);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildLinearSubtree(ReadOnlySpan<TStorage> source, int level, int baseIndex,
        int rowStride, int planeStride,
        in LinearStrides strides, ref OctreeWriter writer, out SubtreeResult result)
    {
        if (level == 1)
        {
            ref TStorage srcRef = ref MemoryMarshal.GetReference(source);
            int sx = strides.X, sy = strides.Y, sz = strides.Z;
            if (sz == 1 && BitConverter.IsLittleEndian)
            {
                if (Unsafe.SizeOf<TStorage>() == 1)
                {
                    ref byte bRef = ref Unsafe.As<TStorage, byte>(ref srcRef);
                    ushort r0 = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bRef, (nuint)(uint)baseIndex));
                    ushort r1 = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bRef, (nuint)(uint)(baseIndex + sy)));
                    int xBase = baseIndex + sx;
                    ushort r2 = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bRef, (nuint)(uint)xBase));
                    ushort r3 = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref bRef, (nuint)(uint)(xBase + sy)));
                    ulong packed = (ulong)r0 | ((ulong)r1 << 16) | ((ulong)r2 << 32) | ((ulong)r3 << 48);
                    byte b0 = (byte)r0;
                    if (packed == b0 * 0x0101010101010101UL)
                    {
                        result = SubtreeResult.Uniform(Unsafe.As<byte, TStorage>(ref b0));
                        return true;
                    }
                    if ((packed & 0x8080808080808080UL) == 0)
                    {
                        int nodeOffset = writer.Position;
                        if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                        {
                            result = default;
                            return false;
                        }
                        result = SubtreeResult.Node(nodeOffset);
                        return true;
                    }
                    byte b1 = (byte)(r0 >> 8), b2 = (byte)r1, b3 = (byte)(r1 >> 8),
                         b4 = (byte)r2, b5 = (byte)(r2 >> 8), b6 = (byte)r3, b7 = (byte)(r3 >> 8);
                    return WriteLeafWide(
                        Unsafe.As<byte, TStorage>(ref b0), Unsafe.As<byte, TStorage>(ref b1),
                        Unsafe.As<byte, TStorage>(ref b2), Unsafe.As<byte, TStorage>(ref b3),
                        Unsafe.As<byte, TStorage>(ref b4), Unsafe.As<byte, TStorage>(ref b5),
                        Unsafe.As<byte, TStorage>(ref b6), Unsafe.As<byte, TStorage>(ref b7),
                        ref writer, out result);
                }
                if (Unsafe.SizeOf<TStorage>() == 2)
                {
                    ref ushort uRef = ref Unsafe.As<TStorage, ushort>(ref srcRef);
                    uint r0 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)baseIndex)));
                    uint r1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)(baseIndex + sy))));
                    int xBase = baseIndex + sx;
                    uint r2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)xBase)));
                    uint r3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)(xBase + sy))));
                    ushort lv0 = (ushort)r0;
                    uint v0Pair = (uint)lv0 | ((uint)lv0 << 16);
                    if (((r0 ^ v0Pair) | (r1 ^ v0Pair) | (r2 ^ v0Pair) | (r3 ^ v0Pair)) == 0)
                    {
                        result = SubtreeResult.Uniform(Unsafe.As<ushort, TStorage>(ref lv0));
                        return true;
                    }
                    if (((r0 | r1 | r2 | r3) & ~0x007F_007Fu) == 0)
                    {
                        ulong packed = (ushort)(r0 | (r0 >> 8))
                            | ((ulong)(ushort)(r1 | (r1 >> 8)) << 16)
                            | ((ulong)(ushort)(r2 | (r2 >> 8)) << 32)
                            | ((ulong)(ushort)(r3 | (r3 >> 8)) << 48);
                        int nodeOffset = writer.Position;
                        if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                        {
                            result = default;
                            return false;
                        }
                        result = SubtreeResult.Node(nodeOffset);
                        return true;
                    }
                    ushort u1 = (ushort)(r0 >> 16), u2 = (ushort)r1, u3 = (ushort)(r1 >> 16),
                           u4 = (ushort)r2, u5 = (ushort)(r2 >> 16), u6 = (ushort)r3, u7 = (ushort)(r3 >> 16);
                    return WriteLeafWide(
                        Unsafe.As<ushort, TStorage>(ref lv0), Unsafe.As<ushort, TStorage>(ref u1),
                        Unsafe.As<ushort, TStorage>(ref u2), Unsafe.As<ushort, TStorage>(ref u3),
                        Unsafe.As<ushort, TStorage>(ref u4), Unsafe.As<ushort, TStorage>(ref u5),
                        Unsafe.As<ushort, TStorage>(ref u6), Unsafe.As<ushort, TStorage>(ref u7),
                        ref writer, out result);
                }
                if (Unsafe.SizeOf<TStorage>() == 4)
                {
                    ref uint iRef = ref Unsafe.As<TStorage, uint>(ref srcRef);
                    ulong r0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iRef, (nuint)(uint)baseIndex)));
                    ulong r1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iRef, (nuint)(uint)(baseIndex + sy))));
                    int xBase = baseIndex + sx;
                    ulong r2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iRef, (nuint)(uint)xBase)));
                    ulong r3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iRef, (nuint)(uint)(xBase + sy))));
                    uint lv0 = (uint)r0;
                    ulong v0Pair = (ulong)lv0 | ((ulong)lv0 << 32);
                    if (((r0 ^ v0Pair) | (r1 ^ v0Pair) | (r2 ^ v0Pair) | (r3 ^ v0Pair)) == 0)
                    {
                        result = SubtreeResult.Uniform(Unsafe.As<uint, TStorage>(ref lv0));
                        return true;
                    }
                    if (((r0 | r1 | r2 | r3) & ~0x0000007F_0000007FUL) == 0)
                    {
                        ulong packed = (ushort)(r0 | (r0 >> 24))
                            | ((ulong)(ushort)(r1 | (r1 >> 24)) << 16)
                            | ((ulong)(ushort)(r2 | (r2 >> 24)) << 32)
                            | ((ulong)(ushort)(r3 | (r3 >> 24)) << 48);
                        int nodeOffset = writer.Position;
                        if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                        {
                            result = default;
                            return false;
                        }
                        result = SubtreeResult.Node(nodeOffset);
                        return true;
                    }
                    uint i1 = (uint)(r0 >> 32), i2 = (uint)r1, i3 = (uint)(r1 >> 32),
                         i4 = (uint)r2, i5 = (uint)(r2 >> 32), i6 = (uint)r3, i7 = (uint)(r3 >> 32);
                    return WriteLeafWide(
                        Unsafe.As<uint, TStorage>(ref lv0), Unsafe.As<uint, TStorage>(ref i1),
                        Unsafe.As<uint, TStorage>(ref i2), Unsafe.As<uint, TStorage>(ref i3),
                        Unsafe.As<uint, TStorage>(ref i4), Unsafe.As<uint, TStorage>(ref i5),
                        Unsafe.As<uint, TStorage>(ref i6), Unsafe.As<uint, TStorage>(ref i7),
                        ref writer, out result);
                }
            }
            return BuildLinearLeafStrided(source, baseIndex, in strides, ref writer, out result);
        }

        if (level == 0)
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

        if (IsUniformRegion(source, baseIndex, 1 << level, rowStride, planeStride))
        {
            result = SubtreeResult.Uniform(source[baseIndex]);
            return true;
        }

        var subtreeStart = writer.Position;
#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out SubtreeResult8 childrenBuf);
        Span<SubtreeResult> children = childrenBuf;
#else
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
#endif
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool BuildLinearLeafStrided(ReadOnlySpan<TStorage> source, int baseIndex,
        in LinearStrides strides, ref OctreeWriter writer, out SubtreeResult result)
    {
        ref TStorage srcRef = ref MemoryMarshal.GetReference(source);
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        TStorage v0 = Unsafe.Add(ref srcRef, (nuint)(uint)baseIndex);
        TStorage v1 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sz));
        TStorage v2 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sy));
        TStorage v3 = Unsafe.Add(ref srcRef, (nuint)(uint)(baseIndex + sy + sz));
        int xb = baseIndex + sx;
        TStorage v4 = Unsafe.Add(ref srcRef, (nuint)(uint)xb);
        TStorage v5 = Unsafe.Add(ref srcRef, (nuint)(uint)(xb + sz));
        TStorage v6 = Unsafe.Add(ref srcRef, (nuint)(uint)(xb + sy));
        TStorage v7 = Unsafe.Add(ref srcRef, (nuint)(uint)(xb + sy + sz));
        if (v0.Equals(v1) && v0.Equals(v2) && v0.Equals(v3) &&
            v0.Equals(v4) && v0.Equals(v5) && v0.Equals(v6) && v0.Equals(v7))
        {
            result = SubtreeResult.Uniform(v0);
            return true;
        }
        uint t0 = ToSingleByteOrHigh(v0), t1 = ToSingleByteOrHigh(v1),
             t2 = ToSingleByteOrHigh(v2), t3 = ToSingleByteOrHigh(v3),
             t4 = ToSingleByteOrHigh(v4), t5 = ToSingleByteOrHigh(v5),
             t6 = ToSingleByteOrHigh(v6), t7 = ToSingleByteOrHigh(v7);
        if (((t0 | t1 | t2 | t3 | t4 | t5 | t6 | t7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
        {
            int nodeOffset = writer.Position;
            if (!writer.WriteSingleByteNode(byte.MaxValue, t0, t1, t2, t3, t4, t5, t6, t7))
            {
                result = default;
                return false;
            }
            result = SubtreeResult.Node(nodeOffset);
            return true;
        }
        return WriteLeafWide(v0, v1, v2, v3, v4, v5, v6, v7, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int UniformPrefixLength(ReadOnlySpan<TStorage> source)
    {
        var value = source[0];
#if NET10_0_OR_GREATER
        if (Unsafe.SizeOf<TStorage>() <= sizeof(ulong))
        {
            var length = source.IndexOfAnyExcept(value);
            return length < 0 ? source.Length : length;
        }
#endif
        var len = 1;
        while (len < source.Length && source[len].Equals(value)) len++;
        return len;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildMortonSubtree(ReadOnlySpan<TStorage> source, int level, int uniformPrefix,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        if (level == 1)
        {
            ref TStorage srcRef = ref MemoryMarshal.GetReference(source);
            if (Unsafe.SizeOf<TStorage>() == 1 && BitConverter.IsLittleEndian)
            {
                ulong m = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<TStorage, byte>(ref srcRef));
                byte b0 = (byte)m;
                if (m == b0 * 0x0101010101010101UL)
                {
                    result = SubtreeResult.Uniform(Unsafe.As<byte, TStorage>(ref b0));
                    return true;
                }
                if ((m & 0x8080808080808080UL) == 0)
                {
                    int nodeOffset = writer.Position;
                    if (!writer.WriteSingleByteNodePacked(byte.MaxValue, PermuteMorton8Bytes(m)))
                    {
                        result = default;
                        return false;
                    }
                    result = SubtreeResult.Node(nodeOffset);
                    return true;
                }
                byte b4 = (byte)(m >> 32), b2 = (byte)(m >> 16), b6 = (byte)(m >> 48),
                     b1 = (byte)(m >> 8), b5 = (byte)(m >> 40), b3 = (byte)(m >> 24), b7 = (byte)(m >> 56);
                return WriteLeafWide(
                    Unsafe.As<byte, TStorage>(ref b0), Unsafe.As<byte, TStorage>(ref b4),
                    Unsafe.As<byte, TStorage>(ref b2), Unsafe.As<byte, TStorage>(ref b6),
                    Unsafe.As<byte, TStorage>(ref b1), Unsafe.As<byte, TStorage>(ref b5),
                    Unsafe.As<byte, TStorage>(ref b3), Unsafe.As<byte, TStorage>(ref b7),
                    ref writer, out result);
            }
#if NET10_0_OR_GREATER
            if (Unsafe.SizeOf<TStorage>() == 4 && Avx2.IsSupported)
            {
                Vector256<uint> v = Vector256.LoadUnsafe(ref Unsafe.As<TStorage, uint>(ref srcRef));
                uint first = v.GetElement(0);
                if (Vector256.EqualsAll(v, Vector256.Create(first)))
                {
                    result = SubtreeResult.Uniform(Unsafe.As<uint, TStorage>(ref first));
                    return true;
                }
                if (Avx.TestZ(v, Vector256.Create(~0x7Fu)))
                {
                    var wire = Avx2.PermuteVar8x32(v, Vector256.Create(0u, 4u, 2u, 6u, 1u, 5u, 3u, 7u));
                    var p16 = Sse2.PackSignedSaturate(wire.GetLower().AsInt32(), wire.GetUpper().AsInt32());
                    ulong packed = Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().ToScalar();
                    int nodeOffset = writer.Position;
                    if (!writer.WriteSingleByteNodePacked(byte.MaxValue, packed))
                    {
                        result = default;
                        return false;
                    }
                    result = SubtreeResult.Node(nodeOffset);
                    return true;
                }
            }
#endif
            TStorage m0 = srcRef;
            TStorage m1 = Unsafe.Add(ref srcRef, 1);
            TStorage m2 = Unsafe.Add(ref srcRef, 2);
            TStorage m3 = Unsafe.Add(ref srcRef, 3);
            TStorage m4 = Unsafe.Add(ref srcRef, 4);
            TStorage m5 = Unsafe.Add(ref srcRef, 5);
            TStorage m6 = Unsafe.Add(ref srcRef, 6);
            TStorage m7 = Unsafe.Add(ref srcRef, 7);
            if (m0.Equals(m1) && m0.Equals(m2) && m0.Equals(m3) &&
                m0.Equals(m4) && m0.Equals(m5) && m0.Equals(m6) && m0.Equals(m7))
            {
                result = SubtreeResult.Uniform(m0);
                return true;
            }
            uint t0 = ToSingleByteOrHigh(m0), t1 = ToSingleByteOrHigh(m4),
                 t2 = ToSingleByteOrHigh(m2), t3 = ToSingleByteOrHigh(m6),
                 t4 = ToSingleByteOrHigh(m1), t5 = ToSingleByteOrHigh(m5),
                 t6 = ToSingleByteOrHigh(m3), t7 = ToSingleByteOrHigh(m7);
            if (((t0 | t1 | t2 | t3 | t4 | t5 | t6 | t7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
            {
                int nodeOffset = writer.Position;
                if (!writer.WriteSingleByteNode(byte.MaxValue, t0, t1, t2, t3, t4, t5, t6, t7))
                {
                    result = default;
                    return false;
                }
                result = SubtreeResult.Node(nodeOffset);
                return true;
            }
            return WriteLeafWide(m0, m4, m2, m6, m1, m5, m3, m7, ref writer, out result);
        }

        var value = source[0];
        if (uniformPrefix < 0) uniformPrefix = UniformPrefixLength(source);
        if (uniformPrefix == source.Length)
        {
            result = SubtreeResult.Uniform(value);
            return true;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out SubtreeResult8 childrenBuf);
        Span<SubtreeResult> children = childrenBuf;
#else
        Span<SubtreeResult> children = stackalloc SubtreeResult[8];
#endif
        var childCount = source.Length >> 3;
        for (var child = 0; child < 8; child++)
        {
            var start = OctreeCodec.MortonChild(child) * childCount;
            if (start + childCount <= uniformPrefix)
                children[child] = SubtreeResult.Uniform(value);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteLeafWide(
        TStorage v0, TStorage v1, TStorage v2, TStorage v3,
        TStorage v4, TStorage v5, TStorage v6, TStorage v7,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        int nodeOffset = writer.Position;
        if (!writer.WriteByte(byte.MaxValue) ||
            !writer.WriteValue(v0) || !writer.WriteValue(v1) ||
            !writer.WriteValue(v2) || !writer.WriteValue(v3) ||
            !writer.WriteValue(v4) || !writer.WriteValue(v5) ||
            !writer.WriteValue(v6) || !writer.WriteValue(v7))
        {
            result = default;
            return false;
        }
        result = SubtreeResult.Node(nodeOffset);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteNode(scoped ReadOnlySpan<SubtreeResult> children,
        ref OctreeWriter writer, out SubtreeResult result)
    {
        var nodeOffset = writer.Position;
        byte uniformMask = 0;
        uint t0 = children[0].IsUniform ? ToSingleByteOrHigh(children[0].Value) : (uint)(nodeOffset - children[0].NodeOffset);
        uint t1 = children[1].IsUniform ? ToSingleByteOrHigh(children[1].Value) : (uint)(nodeOffset - children[1].NodeOffset);
        uint t2 = children[2].IsUniform ? ToSingleByteOrHigh(children[2].Value) : (uint)(nodeOffset - children[2].NodeOffset);
        uint t3 = children[3].IsUniform ? ToSingleByteOrHigh(children[3].Value) : (uint)(nodeOffset - children[3].NodeOffset);
        uint t4 = children[4].IsUniform ? ToSingleByteOrHigh(children[4].Value) : (uint)(nodeOffset - children[4].NodeOffset);
        uint t5 = children[5].IsUniform ? ToSingleByteOrHigh(children[5].Value) : (uint)(nodeOffset - children[5].NodeOffset);
        uint t6 = children[6].IsUniform ? ToSingleByteOrHigh(children[6].Value) : (uint)(nodeOffset - children[6].NodeOffset);
        uint t7 = children[7].IsUniform ? ToSingleByteOrHigh(children[7].Value) : (uint)(nodeOffset - children[7].NodeOffset);
        if (children[0].IsUniform) uniformMask |= 1;
        if (children[1].IsUniform) uniformMask |= 2;
        if (children[2].IsUniform) uniformMask |= 4;
        if (children[3].IsUniform) uniformMask |= 8;
        if (children[4].IsUniform) uniformMask |= 16;
        if (children[5].IsUniform) uniformMask |= 32;
        if (children[6].IsUniform) uniformMask |= 64;
        if (children[7].IsUniform) uniformMask |= 128;

        if (((t0 | t1 | t2 | t3 | t4 | t5 | t6 | t7) & ~0x7Fu) == 0 && BitConverter.IsLittleEndian)
        {
            if (!writer.WriteSingleByteNode(uniformMask, t0, t1, t2, t3, t4, t5, t6, t7))
            {
                result = default;
                return false;
            }
            result = SubtreeResult.Node(nodeOffset);
            return true;
        }

        return WriteNodeWide(uniformMask, children, nodeOffset, ref writer, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteNodeWide(byte uniformMask, scoped ReadOnlySpan<SubtreeResult> children,
        int nodeOffset, ref OctreeWriter writer, out SubtreeResult result)
    {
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

        if (Unsafe.SizeOf<TStorage>() == 1 && BitConverter.IsLittleEndian)
        {
            ref byte bRef = ref Unsafe.As<TStorage, byte>(ref srcRef);
            byte bv = Unsafe.As<TStorage, byte>(ref value);
            if (size == 4)
            {
                uint target = bv * 0x01010101u;
                for (int x = 0; x < 4; x++)
                {
                    int plane = start + x * planeStride;
                    uint diff =
                        (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bRef, (nuint)(uint)plane)) ^ target) |
                        (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bRef, (nuint)(uint)(plane + rowStride))) ^ target) |
                        (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bRef, (nuint)(uint)(plane + rowStride * 2))) ^ target) |
                        (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bRef, (nuint)(uint)(plane + rowStride * 3))) ^ target);
                    if (diff != 0) return false;
                }
                return true;
            }
            if (size == 8)
            {
                ulong target = bv * 0x0101010101010101UL;
                for (int x = 0; x < 8; x++)
                {
                    int plane = start + x * planeStride;
                    for (int y = 0; y < 8; y += 4)
                    {
                        int row = plane + y * rowStride;
                        ulong diff =
                            (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bRef, (nuint)(uint)row)) ^ target) |
                            (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bRef, (nuint)(uint)(row + rowStride))) ^ target) |
                            (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bRef, (nuint)(uint)(row + rowStride * 2))) ^ target) |
                            (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bRef, (nuint)(uint)(row + rowStride * 3))) ^ target);
                        if (diff != 0) return false;
                    }
                }
                return true;
            }
#if NET10_0_OR_GREATER
            if (size == 16 && Vector128.IsHardwareAccelerated)
            {
                Vector128<byte> target = Vector128.Create(bv);
                for (int x = 0; x < 16; x++)
                {
                    int plane = start + x * planeStride;
                    for (int y = 0; y < 16; y += 4)
                    {
                        int row = plane + y * rowStride;
                        Vector128<byte> diff =
                            (Vector128.LoadUnsafe(ref bRef, (nuint)(uint)row) ^ target) |
                            (Vector128.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride)) ^ target) |
                            (Vector128.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride * 2)) ^ target) |
                            (Vector128.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride * 3)) ^ target);
                        if (diff != Vector128<byte>.Zero) return false;
                    }
                }
                return true;
            }
            if (size == 32 && Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> target = Vector256.Create(bv);
                for (int x = 0; x < 32; x++)
                {
                    int plane = start + x * planeStride;
                    for (int y = 0; y < 32; y += 4)
                    {
                        int row = plane + y * rowStride;
                        Vector256<byte> diff =
                            (Vector256.LoadUnsafe(ref bRef, (nuint)(uint)row) ^ target) |
                            (Vector256.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride)) ^ target) |
                            (Vector256.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride * 2)) ^ target) |
                            (Vector256.LoadUnsafe(ref bRef, (nuint)(uint)(row + rowStride * 3)) ^ target);
                        if (diff != Vector256<byte>.Zero) return false;
                    }
                }
                return true;
            }
#endif
        }
        else if (Unsafe.SizeOf<TStorage>() == 2 && BitConverter.IsLittleEndian)
        {
            ref ushort uRef = ref Unsafe.As<TStorage, ushort>(ref srcRef);
            ushort uv = Unsafe.As<TStorage, ushort>(ref value);
            if (size == 4)
            {
                ulong target = uv * 0x0001000100010001UL;
                for (int x = 0; x < 4; x++)
                {
                    int plane = start + x * planeStride;
                    ulong diff =
                        (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)plane))) ^ target) |
                        (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)(plane + rowStride)))) ^ target) |
                        (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)(plane + rowStride * 2)))) ^ target) |
                        (Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uRef, (nuint)(uint)(plane + rowStride * 3)))) ^ target);
                    if (diff != 0) return false;
                }
                return true;
            }
#if NET10_0_OR_GREATER
            if (size == 8 && Vector128.IsHardwareAccelerated)
            {
                Vector128<ushort> target = Vector128.Create(uv);
                for (int x = 0; x < 8; x++)
                {
                    int plane = start + x * planeStride;
                    for (int y = 0; y < 8; y += 4)
                    {
                        int row = plane + y * rowStride;
                        Vector128<ushort> diff =
                            (Vector128.LoadUnsafe(ref uRef, (nuint)(uint)row) ^ target) |
                            (Vector128.LoadUnsafe(ref uRef, (nuint)(uint)(row + rowStride)) ^ target) |
                            (Vector128.LoadUnsafe(ref uRef, (nuint)(uint)(row + rowStride * 2)) ^ target) |
                            (Vector128.LoadUnsafe(ref uRef, (nuint)(uint)(row + rowStride * 3)) ^ target);
                        if (diff != Vector128<ushort>.Zero) return false;
                    }
                }
                return true;
            }
#endif
        }
#if NET10_0_OR_GREATER
        else if (Unsafe.SizeOf<TStorage>() == 4)
        {
            ref uint iRef = ref Unsafe.As<TStorage, uint>(ref srcRef);
            uint iv = Unsafe.As<TStorage, uint>(ref value);
            if (size == 4 && Vector128.IsHardwareAccelerated)
            {
                Vector128<uint> target = Vector128.Create(iv);
                for (int x = 0; x < 4; x++)
                {
                    int plane = start + x * planeStride;
                    Vector128<uint> diff =
                        (Vector128.LoadUnsafe(ref iRef, (nuint)(uint)plane) ^ target) |
                        (Vector128.LoadUnsafe(ref iRef, (nuint)(uint)(plane + rowStride)) ^ target) |
                        (Vector128.LoadUnsafe(ref iRef, (nuint)(uint)(plane + rowStride * 2)) ^ target) |
                        (Vector128.LoadUnsafe(ref iRef, (nuint)(uint)(plane + rowStride * 3)) ^ target);
                    if (diff != Vector128<uint>.Zero) return false;
                }
                return true;
            }
            if (size == 8 && Vector256.IsHardwareAccelerated)
            {
                Vector256<uint> target = Vector256.Create(iv);
                for (int x = 0; x < 8; x++)
                {
                    int plane = start + x * planeStride;
                    for (int y = 0; y < 8; y += 4)
                    {
                        int row = plane + y * rowStride;
                        Vector256<uint> diff =
                            (Vector256.LoadUnsafe(ref iRef, (nuint)(uint)row) ^ target) |
                            (Vector256.LoadUnsafe(ref iRef, (nuint)(uint)(row + rowStride)) ^ target) |
                            (Vector256.LoadUnsafe(ref iRef, (nuint)(uint)(row + rowStride * 2)) ^ target) |
                            (Vector256.LoadUnsafe(ref iRef, (nuint)(uint)(row + rowStride * 3)) ^ target);
                        if (diff != Vector256<uint>.Zero) return false;
                    }
                }
                return true;
            }
        }
#endif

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
        if (level <= 0 || (uint)nodeOffset >= (uint)body.Length)
        {
            subtreeStart = default;
            nodeEnd = default;
            return false;
        }

        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        int cursor = nodeOffset + 1;
        byte uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)nodeOffset);

        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                nodeEnd = cursor + 8;
                if (uniformMask == byte.MaxValue)
                {
                    subtreeStart = nodeOffset;
                    return packed != (packed & 0xff) * 0x0101010101010101UL;
                }
                if (level == 1)
                {
                    subtreeStart = default;
                    return false;
                }
                int expectedEnd = nodeOffset;
                for (int child = 7; child >= 0; child--)
                {
                    if ((uniformMask & (1 << child)) != 0) continue;
                    uint distance = (byte)(packed >> (child << 3));
                    if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize))
                    {
                        subtreeStart = default;
                        return false;
                    }
                    int childOffset = nodeOffset - (int)distance;
                    if (!TryValidateNode(body, childOffset, level - 1, out int childStart, out int childEnd) ||
                        childEnd != expectedEnd)
                    {
                        subtreeStart = default;
                        return false;
                    }
                    expectedEnd = childStart;
                }
                subtreeStart = expectedEnd;
                return true;
            }
        }

        return TryValidateNodeSlow(body, nodeOffset, cursor, uniformMask, level, out subtreeStart, out nodeEnd);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryValidateNodeSlow(ReadOnlySpan<byte> body, int nodeOffset, int cursor,
        byte uniformMask, int level, out int subtreeStart, out int nodeEnd)
    {
        subtreeStart = default;
        nodeEnd = default;
        if (level == 1 && uniformMask != byte.MaxValue) return false;

        if (uniformMask == byte.MaxValue)
        {
            if (!TryReadValue(body, ref cursor, out var first)) return false;
            var collapsible = true;
            for (var child = 1; child < 8; child++)
            {
                if (!TryReadValue(body, ref cursor, out var val)) return false;
                collapsible &= val.Equals(first);
            }
            nodeEnd = cursor;
            if (collapsible) return false;
            subtreeStart = nodeOffset;
            return true;
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<uint> distances = distancesBuf;
#else
        Span<uint> distances = stackalloc uint[8];
#endif
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out _)) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

        nodeEnd = cursor;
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

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool TryDecodeNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        int sideLength, int baseIndex, in LinearStrides strides, Span<TStorage> destination)
    {
        var cursor = nodeOffset;
        if ((uint)cursor >= (uint)body.Length) return false;
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        var uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);

        if (level == 1)
        {
            if (uniformMask != byte.MaxValue) return false;
            ref TStorage dstRef = ref MemoryMarshal.GetReference(destination);
            int sx = strides.X, sy = strides.Y, sz = strides.Z;
            if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                if ((packed & 0x8080808080808080UL) == 0)
                {
                    if (sz == 1)
                    {
                        if (Unsafe.SizeOf<TStorage>() == 1)
                        {
                            ref byte bDst = ref Unsafe.As<TStorage, byte>(ref dstRef);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)baseIndex), (ushort)packed);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(baseIndex + sy)), (ushort)(packed >> 16));
                            int xBase = baseIndex + sx;
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)xBase), (ushort)(packed >> 32));
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(xBase + sy)), (ushort)(packed >> 48));
                            return true;
                        }
                        if (Unsafe.SizeOf<TStorage>() == 2)
                        {
                            ref ushort uDst = ref Unsafe.As<TStorage, ushort>(ref dstRef);
                            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)baseIndex)),
                                (uint)(byte)packed | ((uint)(byte)(packed >> 8) << 16));
                            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(baseIndex + sy))),
                                (uint)(byte)(packed >> 16) | ((uint)(byte)(packed >> 24) << 16));
                            int xBase = baseIndex + sx;
                            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)xBase)),
                                (uint)(byte)(packed >> 32) | ((uint)(byte)(packed >> 40) << 16));
                            Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(xBase + sy))),
                                (uint)(byte)(packed >> 48) | ((uint)(byte)(packed >> 56) << 16));
                            return true;
                        }
                        if (Unsafe.SizeOf<TStorage>() == 4)
                        {
                            ref uint iDst = ref Unsafe.As<TStorage, uint>(ref dstRef);
                            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)baseIndex)),
                                (ulong)(byte)packed | ((ulong)(byte)(packed >> 8) << 32));
                            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)(baseIndex + sy))),
                                (ulong)(byte)(packed >> 16) | ((ulong)(byte)(packed >> 24) << 32));
                            int xBase = baseIndex + sx;
                            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)xBase)),
                                (ulong)(byte)(packed >> 32) | ((ulong)(byte)(packed >> 40) << 32));
                            Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)(xBase + sy))),
                                (ulong)(byte)(packed >> 48) | ((ulong)(byte)(packed >> 56) << 32));
                            return true;
                        }
                    }
                    Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex) = FromSingleByte((byte)packed);
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sz)) = FromSingleByte((byte)(packed >> 8));
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy)) = FromSingleByte((byte)(packed >> 16));
                    Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy + sz)) = FromSingleByte((byte)(packed >> 24));
                    int xb = baseIndex + sx;
                    Unsafe.Add(ref dstRef, (nuint)(uint)xb) = FromSingleByte((byte)(packed >> 32));
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sz)) = FromSingleByte((byte)(packed >> 40));
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy)) = FromSingleByte((byte)(packed >> 48));
                    Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy + sz)) = FromSingleByte((byte)(packed >> 56));
                    return true;
                }
            }
            return TryDecodeLinearLeafWide(body, cursor, baseIndex, in strides, destination);
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Storage8Buffer valuesBuf);
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<TStorage> values = valuesBuf;
        Span<uint> distances = distancesBuf;
#else
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
#endif
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                for (int child = 0; child < 8; child++, packed >>= 8)
                {
                    byte b = (byte)packed;
                    if ((uniformMask & (1 << child)) != 0) values[child] = FromSingleByte(b);
                    else distances[child] = b;
                }
                goto HaveLinearTokens;
            }
        }
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out values[child])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

    HaveLinearTokens:
        var half = 1 << (level - 1);
        for (var child = 0; child < 8; child++)
        {
            var childBase = baseIndex + strides.ChildOffset(child, half);
            if ((uniformMask & (1 << child)) != 0)
            {
                FillRegion(destination, sideLength, childBase, half, values[child]);
                continue;
            }
            uint distance = distances[child];
            if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                !TryDecodeNode(body, nodeOffset - (int)distance, level - 1,
                    sideLength, childBase, in strides, destination)) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryDecodeLinearLeafWide(ReadOnlySpan<byte> body, int cursor,
        int baseIndex, in LinearStrides strides, Span<TStorage> destination)
    {
        if (!TryReadValue(body, ref cursor, out var v0) || !TryReadValue(body, ref cursor, out var v1) ||
            !TryReadValue(body, ref cursor, out var v2) || !TryReadValue(body, ref cursor, out var v3) ||
            !TryReadValue(body, ref cursor, out var v4) || !TryReadValue(body, ref cursor, out var v5) ||
            !TryReadValue(body, ref cursor, out var v6) || !TryReadValue(body, ref cursor, out var v7))
            return false;
        ref TStorage dstRef = ref MemoryMarshal.GetReference(destination);
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        Unsafe.Add(ref dstRef, (nuint)(uint)baseIndex) = v0;
        Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sz)) = v1;
        Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy)) = v2;
        Unsafe.Add(ref dstRef, (nuint)(uint)(baseIndex + sy + sz)) = v3;
        int xb = baseIndex + sx;
        Unsafe.Add(ref dstRef, (nuint)(uint)xb) = v4;
        Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sz)) = v5;
        Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy)) = v6;
        Unsafe.Add(ref dstRef, (nuint)(uint)(xb + sy + sz)) = v7;
        return true;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static bool TryDecodeMortonNode(ReadOnlySpan<byte> body, int nodeOffset, int level,
        Span<TStorage> destination)
    {
        if (level <= 0 || nodeOffset < HeaderSize || nodeOffset >= body.Length) return false;
        ref byte bodyRef = ref MemoryMarshal.GetReference(body);
        var cursor = nodeOffset;
        var uniformMask = Unsafe.Add(ref bodyRef, (nuint)(uint)cursor++);

        if (level == 1)
        {
            if (uniformMask != byte.MaxValue) return false;
            ref TStorage dstRef = ref MemoryMarshal.GetReference(destination);
            if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
            {
                ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
                if ((packed & 0x8080808080808080UL) == 0)
                {
                    ulong mortonPacked = PermuteMorton8Bytes(packed);
                    if (Unsafe.SizeOf<TStorage>() == 1)
                    {
                        Unsafe.WriteUnaligned(ref Unsafe.As<TStorage, byte>(ref dstRef), mortonPacked);
                        return true;
                    }
#if NET10_0_OR_GREATER
                    if (Unsafe.SizeOf<TStorage>() == 2 && Sse41.IsSupported)
                    {
                        Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(mortonPacked).AsByte()).AsUInt16()
                            .StoreUnsafe(ref Unsafe.As<TStorage, ushort>(ref dstRef));
                        return true;
                    }
                    if (Unsafe.SizeOf<TStorage>() == 4 && Avx2.IsSupported)
                    {
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(mortonPacked).AsByte()).AsUInt32()
                            .StoreUnsafe(ref Unsafe.As<TStorage, uint>(ref dstRef));
                        return true;
                    }
#endif
                    dstRef = FromSingleByte((byte)mortonPacked);
                    Unsafe.Add(ref dstRef, 1) = FromSingleByte((byte)(mortonPacked >> 8));
                    Unsafe.Add(ref dstRef, 2) = FromSingleByte((byte)(mortonPacked >> 16));
                    Unsafe.Add(ref dstRef, 3) = FromSingleByte((byte)(mortonPacked >> 24));
                    Unsafe.Add(ref dstRef, 4) = FromSingleByte((byte)(mortonPacked >> 32));
                    Unsafe.Add(ref dstRef, 5) = FromSingleByte((byte)(mortonPacked >> 40));
                    Unsafe.Add(ref dstRef, 6) = FromSingleByte((byte)(mortonPacked >> 48));
                    Unsafe.Add(ref dstRef, 7) = FromSingleByte((byte)(mortonPacked >> 56));
                    return true;
                }
            }
            return TryDecodeMortonLeafWide(body, cursor, destination);
        }

#if NET10_0_OR_GREATER
        Unsafe.SkipInit(out Storage8Buffer valuesBuf);
        Unsafe.SkipInit(out OctreeCodec.UInt8Buffer distancesBuf);
        Span<TStorage> values = valuesBuf;
        Span<uint> distances = distancesBuf;
#else
        Span<TStorage> values = stackalloc TStorage[8];
        Span<uint> distances = stackalloc uint[8];
#endif
        if (BitConverter.IsLittleEndian && (uint)(body.Length - cursor) >= 8u)
        {
            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bodyRef, (nuint)(uint)cursor));
            if ((packed & 0x8080808080808080UL) == 0)
            {
                for (int child = 0; child < 8; child++, packed >>= 8)
                {
                    byte b = (byte)packed;
                    if ((uniformMask & (1 << child)) != 0) values[child] = FromSingleByte(b);
                    else distances[child] = b;
                }
                goto HaveMortonTokens;
            }
        }
        for (var child = 0; child < 8; child++)
        {
            if ((uniformMask & (1 << child)) != 0)
            {
                if (!TryReadValue(body, ref cursor, out values[child])) return false;
            }
            else if (!OctreeCodec.TryReadVarUInt(body, ref cursor, out distances[child])) return false;
        }

    HaveMortonTokens:
        var childCount = destination.Length >> 3;
        for (var morton = 0; morton < 8; morton++)
        {
            var child = OctreeCodec.MortonChild(morton);
            var output = destination.Slice(morton * childCount, childCount);
            if ((uniformMask & (1 << child)) != 0)
            {
                if (Unsafe.SizeOf<TStorage>() == 1 && childCount == 8 && BitConverter.IsLittleEndian)
                {
                    byte bv = Unsafe.As<TStorage, byte>(ref values[child]);
                    Unsafe.WriteUnaligned(ref Unsafe.As<TStorage, byte>(ref MemoryMarshal.GetReference(output)),
                        bv * 0x0101010101010101UL);
                }
                else
                {
                    output.Fill(values[child]);
                }
            }
            else
            {
                var distance = distances[child];
                if (distance == 0 || distance > (uint)(nodeOffset - HeaderSize) ||
                    !TryDecodeMortonNode(body, nodeOffset - (int)distance, level - 1, output)) return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryDecodeMortonLeafWide(ReadOnlySpan<byte> body, int cursor, Span<TStorage> destination)
    {
        if (!TryReadValue(body, ref cursor, out var t0) || !TryReadValue(body, ref cursor, out var t1) ||
            !TryReadValue(body, ref cursor, out var t2) || !TryReadValue(body, ref cursor, out var t3) ||
            !TryReadValue(body, ref cursor, out var t4) || !TryReadValue(body, ref cursor, out var t5) ||
            !TryReadValue(body, ref cursor, out var t6) || !TryReadValue(body, ref cursor, out var t7))
            return false;
        ref TStorage dstRef = ref MemoryMarshal.GetReference(destination);
        dstRef = t0;
        Unsafe.Add(ref dstRef, 1) = t4;
        Unsafe.Add(ref dstRef, 2) = t2;
        Unsafe.Add(ref dstRef, 3) = t6;
        Unsafe.Add(ref dstRef, 4) = t1;
        Unsafe.Add(ref dstRef, 5) = t5;
        Unsafe.Add(ref dstRef, 6) = t3;
        Unsafe.Add(ref dstRef, 7) = t7;
        return true;
    }

    private static void FillRegion(Span<TStorage> destination, int sideLength,
        int baseIndex, int size, TStorage value)
    {
        if (size == 1)
        {
            Unsafe.Add(ref MemoryMarshal.GetReference(destination), (nuint)(uint)baseIndex) = value;
            return;
        }
        int planeStride = sideLength * sideLength;
        if (BitConverter.IsLittleEndian)
        {
            if (Unsafe.SizeOf<TStorage>() == 1)
            {
                ref byte bDst = ref Unsafe.As<TStorage, byte>(ref MemoryMarshal.GetReference(destination));
                byte bv = Unsafe.As<TStorage, byte>(ref value);
                if (size == 2)
                {
                    ushort pair = (ushort)(bv | (bv << 8));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)baseIndex), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(baseIndex + sideLength)), pair);
                    int p1 = baseIndex + planeStride;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)p1), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(p1 + sideLength)), pair);
                    return;
                }
                if (size == 4)
                {
                    uint quad = bv * 0x01010101u;
                    for (int ox = 0; ox < 4; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)p), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(p + sideLength)), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(p + sideLength * 2)), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(p + sideLength * 3)), quad);
                    }
                    return;
                }
                if (size == 8)
                {
                    ulong oct = bv * 0x0101010101010101UL;
                    for (int ox = 0; ox < 8; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        for (int oy = 0; oy < 8; oy += 4)
                        {
                            int r = p + oy * sideLength;
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)r), oct);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(r + sideLength)), oct);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(r + sideLength * 2)), oct);
                            Unsafe.WriteUnaligned(ref Unsafe.Add(ref bDst, (nuint)(uint)(r + sideLength * 3)), oct);
                        }
                    }
                    return;
                }
            }
            else if (Unsafe.SizeOf<TStorage>() == 2)
            {
                ref ushort uDst = ref Unsafe.As<TStorage, ushort>(ref MemoryMarshal.GetReference(destination));
                ushort uv = Unsafe.As<TStorage, ushort>(ref value);
                if (size == 2)
                {
                    uint pair = (uint)uv | ((uint)uv << 16);
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)baseIndex)), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(baseIndex + sideLength))), pair);
                    int p1 = baseIndex + planeStride;
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)p1)), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(p1 + sideLength))), pair);
                    return;
                }
                if (size == 4)
                {
                    ulong quad = uv * 0x0001000100010001UL;
                    for (int ox = 0; ox < 4; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)p)), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(p + sideLength))), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(p + sideLength * 2))), quad);
                        Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref uDst, (nuint)(uint)(p + sideLength * 3))), quad);
                    }
                    return;
                }
#if NET10_0_OR_GREATER
                if (size == 8 && Vector128.IsHardwareAccelerated)
                {
                    Vector128<ushort> vec = Vector128.Create(uv);
                    for (int ox = 0; ox < 8; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        for (int oy = 0; oy < 8; oy += 4)
                        {
                            int r = p + oy * sideLength;
                            vec.StoreUnsafe(ref uDst, (nuint)(uint)r);
                            vec.StoreUnsafe(ref uDst, (nuint)(uint)(r + sideLength));
                            vec.StoreUnsafe(ref uDst, (nuint)(uint)(r + sideLength * 2));
                            vec.StoreUnsafe(ref uDst, (nuint)(uint)(r + sideLength * 3));
                        }
                    }
                    return;
                }
#endif
            }
            else if (Unsafe.SizeOf<TStorage>() == 4)
            {
                ref uint iDst = ref Unsafe.As<TStorage, uint>(ref MemoryMarshal.GetReference(destination));
                uint iv = Unsafe.As<TStorage, uint>(ref value);
                if (size == 2)
                {
                    ulong pair = (ulong)iv | ((ulong)iv << 32);
                    Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)baseIndex)), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)(baseIndex + sideLength))), pair);
                    int p1 = baseIndex + planeStride;
                    Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)p1)), pair);
                    Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref iDst, (nuint)(uint)(p1 + sideLength))), pair);
                    return;
                }
#if NET10_0_OR_GREATER
                if (size == 4 && Vector128.IsHardwareAccelerated)
                {
                    Vector128<uint> vec = Vector128.Create(iv);
                    for (int ox = 0; ox < 4; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        vec.StoreUnsafe(ref iDst, (nuint)(uint)p);
                        vec.StoreUnsafe(ref iDst, (nuint)(uint)(p + sideLength));
                        vec.StoreUnsafe(ref iDst, (nuint)(uint)(p + sideLength * 2));
                        vec.StoreUnsafe(ref iDst, (nuint)(uint)(p + sideLength * 3));
                    }
                    return;
                }
                if (size == 8 && Vector256.IsHardwareAccelerated)
                {
                    Vector256<uint> vec = Vector256.Create(iv);
                    for (int ox = 0; ox < 8; ox++)
                    {
                        int p = baseIndex + ox * planeStride;
                        for (int oy = 0; oy < 8; oy += 4)
                        {
                            int r = p + oy * sideLength;
                            vec.StoreUnsafe(ref iDst, (nuint)(uint)r);
                            vec.StoreUnsafe(ref iDst, (nuint)(uint)(r + sideLength));
                            vec.StoreUnsafe(ref iDst, (nuint)(uint)(r + sideLength * 2));
                            vec.StoreUnsafe(ref iDst, (nuint)(uint)(r + sideLength * 3));
                        }
                    }
                    return;
                }
#endif
            }
        }

        // A cube spans the same physical rows under every axis permutation.
        for (var offsetX = 0; offsetX < size; offsetX++)
        {
            var plane = baseIndex + offsetX * planeStride;
            for (var offsetY = 0; offsetY < size; offsetY++)
                destination.Slice(plane + offsetY * sideLength, size).Fill(value);
        }
    }

#if NET10_0_OR_GREATER
    [InlineArray(8)]
    internal struct Storage8Buffer
    {
        private TStorage _e0;
    }

    [InlineArray(8)]
    private struct SubtreeResult8
    {
        private SubtreeResult _e0;
    }
#endif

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

        internal OctreeWriter(Span<byte> destination, int startPosition, int limit)
        {
            _destination = destination;
            _measureOnly = false;
            _limit = limit;
            Position = startPosition;
        }

        internal int Position { get; private set; }
        internal void Rewind(int position) => Position = position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteBytes(ReadOnlySpan<byte> bytes)
        {
            int pos = Position;
            int len = bytes.Length;
            if ((long)pos + len > _limit) return false;
            if (!_measureOnly && len > 0) bytes.CopyTo(_destination.Slice(pos, len));
            Position = pos + len;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteByte(byte value)
        {
            int pos = Position;
            if ((uint)pos >= (uint)_limit) return false;
            if (!_measureOnly)
                Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos) = value;
            Position = pos + 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteSingleByteNodePacked(byte uniformMask, ulong packed)
        {
            int pos = Position;
            if ((uint)pos + 9u > (uint)_limit) return false;
            if (!_measureOnly)
            {
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                dst = uniformMask;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), packed);
            }
            Position = pos + 9;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteSingleByteNode(byte uniformMask,
            uint t0, uint t1, uint t2, uint t3, uint t4, uint t5, uint t6, uint t7)
        {
            int pos = Position;
            if ((uint)pos + 9u > (uint)_limit) return false;
            if (!_measureOnly)
            {
                ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                dst = uniformMask;
                ulong packed = (ulong)t0 | ((ulong)t1 << 8) | ((ulong)t2 << 16) | ((ulong)t3 << 24) |
                               ((ulong)t4 << 32) | ((ulong)t5 << 40) | ((ulong)t6 << 48) | ((ulong)t7 << 56);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 1), packed);
            }
            Position = pos + 9;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteValue(TStorage value)
        {
            if (Unsafe.SizeOf<TStorage>() == 1)
            {
                byte b = Unsafe.As<TStorage, byte>(ref value);
                if (b < 0x80) return WriteByte(b);
                int pos = Position;
                if ((long)pos + 2L > _limit) return false;
                if (!_measureOnly)
                {
                    ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                    dst = (byte)(b | 0x80);
                    Unsafe.Add(ref dst, 1) = 1;
                }
                Position = pos + 2;
                return true;
            }
            if (Unsafe.SizeOf<TStorage>() == 2)
                return WriteVarUInt(Unsafe.As<TStorage, ushort>(ref value));
            if (Unsafe.SizeOf<TStorage>() == 4)
                return WriteVarUInt(Unsafe.As<TStorage, uint>(ref value));
            if (Unsafe.SizeOf<TStorage>() == 8)
            {
                ulong v = Unsafe.As<TStorage, ulong>(ref value);
                if (v < 0x80UL) return WriteByte((byte)v);
                if (v < 0x4000UL) return WriteVarUInt((uint)v);
                return WriteValueWide(value);
            }
            var w = Unsafe.As<TStorage, VoxelUInt128>(ref value);
            if (w.High == 0 && w.Low < 0x80UL) return WriteByte((byte)w.Low);
            return WriteValueWide(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WriteValueWide(TStorage value)
        {
            while (StorageInteger<TStorage>.HasMoreThanSevenBits(value))
            {
                if (!WriteByte((byte)(StorageInteger<TStorage>.LowByte(value) | 0x80))) return false;
                value = StorageInteger<TStorage>.ShiftRightSeven(value);
            }
            return WriteByte(StorageInteger<TStorage>.LowByte(value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool WriteVarUInt(uint value)
        {
            int pos = Position;
            if (value < 0x80u)
            {
                if ((uint)pos >= (uint)_limit) return false;
                if (!_measureOnly)
                    Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos) = (byte)value;
                Position = pos + 1;
                return true;
            }
            if (value < 0x4000u)
            {
                if ((long)pos + 2L > _limit) return false;
                if (!_measureOnly)
                {
                    ref byte dst = ref Unsafe.Add(ref MemoryMarshal.GetReference(_destination), (nuint)(uint)pos);
                    dst = (byte)(value | 0x80u);
                    Unsafe.Add(ref dst, 1) = (byte)(value >> 7);
                }
                Position = pos + 2;
                return true;
            }
            return WriteVarUIntWide(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool WriteVarUIntWide(uint value)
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

[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct GenericParallelSubOctantMeta
{
    [FieldOffset(0)] public bool Completed;
    [FieldOffset(1)] public bool IsUniform;
    [FieldOffset(4)] public int Length;
    [FieldOffset(8)] public int RootOffset;
}
