using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>
/// A mutable, brick-tiled (<see cref="DenseVoxelLayout.Brick4x4x4"/>) working representation of a <see cref="Tree64{T}"/>
/// designed for real-time voxel editing. Tracks a per-4x4x4-brick dirty bitmap and cached per-brick encoded state so
/// <see cref="Flush"/> and <see cref="TryFlush(Span{byte}, out int, Tree64BuildOptions)"/> re-encode only dirty bricks
/// instead of rescanning the entire volume.
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public sealed class MutableTree64<T> : IDisposable where T : unmanaged
{
    /// <summary>Maximum supported log2 side length (<c>1 &lt;&lt; 8 == 256</c> voxels per axis).</summary>
    public const int MaxLevels = Octree.MaxLevels;

    private struct BrickEntry
    {
        public ulong LeafMask;
        public int ValStart;
        public T UniformValue;
        public byte Kind;      // 0 = Empty, 1 = Uniform, 2 = Mixed
        public byte ValCount;
    }

    private readonly int _levels;
    private readonly int _side;
    private readonly int _voxelCount;
    private readonly int _brickSide;
    private readonly int _brickPlane;
    private readonly int _brickCount;

    private T[]? _voxels;                  // Brick4x4x4 order (for levels >= 2) or Linear (levels <= 1), rented from ArrayPool
    private ulong[]? _dirtyBricks;         // 1 bit per 4x4x4 brick (levels >= 2)
    private int _dirtyBrickCount;

    private BrickEntry[]? _brickEntries;   // cached per-4x4x4-brick metadata (levels >= 2)
    private ulong[]? _blockNonEmpty;       // for levels == 6: 64-entry bitmap of non-empty bricks per 16^3 root child
    private ulong[]? _blockMixedMask;      // for levels == 6: 64-entry bitmap of Mixed bricks per 16^3 root child
    private int[]? _blockMixedValSum;      // for levels == 6: total compacted value count across Mixed bricks per 16^3 block
    private T[]? _brickValSlab;            // append-only compacted value slab for Mixed bricks (compacted on garbage growth)
    private int _brickValUsed;
    private int _brickValLive;

    // Reusable serialization scratch for zero-allocation TryFlush
    private Tree64Node[]? _emitNodes;
    private T[]? _emitValues;

    // Lazy emitted-layout cache for sub-microsecond zero-copy TryFlushInPlace (levels == 6, little-endian)
    private bool _inPlaceValid;
    private Tree64FormatVersion _inPlaceFormat;
    private int _inPlaceTotalBytes;
    private int _inPlaceLeafNodesOffset;
    private int _inPlaceValuesOffset;
    private ulong _inPlaceHdr0, _inPlaceHdr1, _inPlaceHdr2, _inPlaceHdr3;
    private byte[]? _inPlaceSlotKind;     // 4096: 0 = Empty/RootUniform, 1 = L1Uniform, 2 = MixedLeaf
    private byte[]? _inPlaceSlotValCount; // 4096: emitted ValCount for MixedLeaf
    private int[]? _inPlaceSlotValIndex;  // 4096: value index in emitted values[]
    private int[]? _inPlaceSlotNodeIndex; // 4096: V1 node index or V2 leaf node index
    private int[]? _inPlaceDirtyBuf;      // 256: avoids localloc in TryFlushInPlace so RyuJIT promotes to Tier 1 PGO

    private Tree64<T>? _cachedTree;
    private bool _smallDirty;
    private bool _disposed;

    /// <summary>Creates an empty mutable 64-tree of size <c>(1 &lt;&lt; levels)^3</c>.</summary>
    public MutableTree64(int levels)
    {
        VoxelType<T>.Validate();
        if ((uint)levels > MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), levels,
                $"Levels must be in the inclusive range 0 through {MaxLevels}.");

        _levels = levels;
        _side = 1 << levels;
        _voxelCount = 1 << (levels * 3);
        _voxels = ArrayPool<T>.Shared.Rent(_voxelCount);
        _voxels.AsSpan(0, _voxelCount).Clear();

        if (levels >= 2)
        {
            _brickSide = _side >> 2;
            _brickPlane = _brickSide * _brickSide;
            _brickCount = _brickSide * _brickPlane;
            int dirtyWords = (_brickCount + 63) >> 6;
            _dirtyBricks = new ulong[dirtyWords];
            _brickEntries = new BrickEntry[_brickCount];
            if (levels == 6)
            {
                _blockNonEmpty = new ulong[64];
                _blockMixedMask = new ulong[64];
                _blockMixedValSum = new int[64];
            }
            _brickValSlab = ArrayPool<T>.Shared.Rent(Math.Max(256, _brickCount * 4));
        }

        _cachedTree = new Tree64<T>(levels, default(T));
    }

    /// <summary>Creates a mutable 64-tree filled uniformly with <paramref name="uniformValue"/>.</summary>
    public MutableTree64(int levels, T uniformValue) : this(levels)
    {
        if (!Tree64Codec<T>.IsZero(in uniformValue))
            Fill(uniformValue);
    }

    /// <summary>Creates a mutable 64-tree initialized from a dense voxel buffer.</summary>
    public MutableTree64(int levels, ReadOnlySpan<T> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear)
        : this(levels)
    {
        DenseVoxel.Validate(layout);
        if (values.Length < _voxelCount)
            throw new ArgumentException($"Source span must contain at least {_voxelCount} voxels.", nameof(values));

        var src = values.Slice(0, _voxelCount);
        if (_levels <= 1)
        {
            src.CopyTo(_voxels.AsSpan(0, _voxelCount));
            _smallDirty = true;
            _cachedTree = null;
        }
        else
        {
            if (layout == DenseVoxelLayout.Brick4x4x4)
                src.CopyTo(_voxels.AsSpan(0, _voxelCount));
            else
                DenseVoxel.ConvertLayout(src, _voxels.AsSpan(0, _voxelCount), _levels, layout, DenseVoxelLayout.Brick4x4x4);
            MarkAllBricksDirty();
            _cachedTree = null;
        }
    }

    /// <summary>Creates a mutable 64-tree initialized from an existing immutable <see cref="Tree64{T}"/> snapshot.</summary>
    public MutableTree64(Tree64<T> source) : this(source is null ? throw new ArgumentNullException(nameof(source)) : source.Levels)
    {
        if (!source.IsBuilt)
            throw new InvalidOperationException("The source Tree64 has not been built.");

        if (_levels <= 1)
        {
            source.CopyTo(_voxels.AsSpan(0, _voxelCount), DenseVoxelLayout.Linear);
            _cachedTree = source;
            _smallDirty = false;
        }
        else
        {
            source.CopyTo(_voxels.AsSpan(0, _voxelCount), DenseVoxelLayout.Brick4x4x4);
            InitBrickCacheFromTree(source);
            _cachedTree = source;
        }
    }

    /// <summary>Gets the log2 side length (<c>0..8</c>).</summary>
    public int Levels => _levels;

    /// <summary>Gets the voxel count along one axis (<c>1 &lt;&lt; Levels</c>).</summary>
    public int SideLength => _side;

    /// <summary>Gets the total logical voxel count (<c>SideLength^3</c>).</summary>
    public long LongCount => _voxelCount;

    /// <summary>Gets the number of 4x4x4 bricks currently marked dirty since the last flush.</summary>
    public int DirtyBrickCount => _levels >= 2 ? _dirtyBrickCount : (_smallDirty ? 1 : 0);

    /// <summary>Gets whether any voxel modifications are pending since the last flush.</summary>
    public bool HasPendingChanges => _levels >= 2 ? _dirtyBrickCount != 0 : _smallDirty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed) ThrowDisposed();
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(MutableTree64<T>));

    /// <summary>Gets or sets the voxel value at <c>(x, y, z)</c> in O(1).</summary>
    public T this[int x, int y, int z]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Get(x, y, z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Set(x, y, z, value);
    }

    /// <summary>Reads the voxel value at <c>(x, y, z)</c> in O(1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get(int x, int y, int z)
    {
        ThrowIfDisposed();
        if ((uint)(x | y | z) >= (uint)_side)
            Tree64ThrowHelper.ThrowCoordsOutOfRange();
        int idx = _levels >= 2
            ? (((x >> 2) * _brickPlane + (y >> 2) * _brickSide + (z >> 2)) << 6) | ((x & 3) << 4) | ((y & 3) << 2) | (z & 3)
            : (x * _side + y) * _side + z;
        return _voxels![idx];
    }

    /// <summary>Writes the voxel value at <c>(x, y, z)</c> in O(1) and marks only its containing 4x4x4 brick dirty if changed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int x, int y, int z, T value)
    {
        ThrowIfDisposed();
        if ((uint)(x | y | z) >= (uint)_side)
            Tree64ThrowHelper.ThrowCoordsOutOfRange();

        var voxels = _voxels!;
        if (_levels < 2)
        {
            int sIdx = (x * _side + y) * _side + z;
            if (Tree64Codec<T>.AreEqual(in voxels[sIdx], in value)) return;
            voxels[sIdx] = value;
            _smallDirty = true;
            _cachedTree = null;
            return;
        }

        int brickIdx = (x >> 2) * _brickPlane + (y >> 2) * _brickSide + (z >> 2);
        int idx = (brickIdx << 6) | ((x & 3) << 4) | ((y & 3) << 2) | (z & 3);
        if (Tree64Codec<T>.AreEqual(in voxels[idx], in value))
            return;

        voxels[idx] = value;
        MarkBrickDirty(brickIdx);
    }

    /// <summary>Replaces all 64 voxels of brick <c>(brickX, brickY, brickZ)</c> contiguously in O(1) and marks it dirty.</summary>
    public void SetBrick4x4x4(int brickX, int brickY, int brickZ, ReadOnlySpan<T> brick64)
    {
        ThrowIfDisposed();
        if (_levels < 2)
            throw new InvalidOperationException("SetBrick4x4x4 requires Levels >= 2.");
        if ((uint)(brickX | brickY | brickZ) >= (uint)_brickSide)
            throw new ArgumentOutOfRangeException(nameof(brickX), "Brick coordinates are outside the volume.");
        if (brick64.Length < 64)
            throw new ArgumentException("Brick span must contain at least 64 elements.", nameof(brick64));

        int brickIdx = brickX * _brickPlane + brickY * _brickSide + brickZ;
        brick64.Slice(0, 64).CopyTo(_voxels.AsSpan(brickIdx << 6, 64));
        MarkBrickDirty(brickIdx);
    }

    /// <summary>Returns a zero-copy read-only view over the 64 contiguous voxels of brick <c>(brickX, brickY, brickZ)</c>.</summary>
    public ReadOnlySpan<T> GetBrick4x4x4Span(int brickX, int brickY, int brickZ)
    {
        ThrowIfDisposed();
        if (_levels < 2)
            throw new InvalidOperationException("GetBrick4x4x4Span requires Levels >= 2.");
        if ((uint)(brickX | brickY | brickZ) >= (uint)_brickSide)
            throw new ArgumentOutOfRangeException(nameof(brickX), "Brick coordinates are outside the volume.");
        int brickIdx = brickX * _brickPlane + brickY * _brickSide + brickZ;
        return _voxels.AsSpan(brickIdx << 6, 64);
    }

    /// <summary>Clears the entire volume to <c>default(T)</c> (empty).</summary>
    public void Clear() => Fill(default);

    /// <summary>Fills the entire volume with a single value and resets the dirty bitmap.</summary>
    public void Fill(T value)
    {
        ThrowIfDisposed();
        _inPlaceValid = false;
        _voxels.AsSpan(0, _voxelCount).Fill(value);
        bool isZero = Tree64Codec<T>.IsZero(in value);
        if (_levels >= 2)
        {
            _dirtyBricks.AsSpan().Clear();
            _dirtyBrickCount = 0;
            _brickValUsed = 0;
            _brickValLive = 0;
            var entries = _brickEntries!;
            if (isZero)
            {
                entries.AsSpan().Clear();
                if (_blockNonEmpty is not null)
                {
                    _blockNonEmpty.AsSpan().Clear();
                    _blockMixedMask.AsSpan().Clear();
                    _blockMixedValSum.AsSpan().Clear();
                }
            }
            else
            {
                var uniformEntry = new BrickEntry
                {
                    LeafMask = ulong.MaxValue,
                    ValStart = 0,
                    UniformValue = value,
                    Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform,
                    ValCount = 0
                };
                entries.AsSpan().Fill(uniformEntry);
                if (_blockNonEmpty is not null)
                {
                    _blockNonEmpty.AsSpan().Fill(ulong.MaxValue);
                    _blockMixedMask.AsSpan().Clear();
                    _blockMixedValSum.AsSpan().Clear();
                }
            }
        }
        else
        {
            _smallDirty = false;
        }
        _cachedTree = new Tree64<T>(_levels, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkBrickDirty(int brickIdx)
    {
        ref ulong word = ref _dirtyBricks![brickIdx >> 6];
        ulong bit = 1UL << (brickIdx & 63);
        if ((word & bit) == 0UL)
        {
            word |= bit;
            _dirtyBrickCount++;
        }
        _cachedTree = null;
    }

    private void MarkAllBricksDirty()
    {
        var dirty = _dirtyBricks!;
        int fullWords = _brickCount >> 6;
        for (int w = 0; w < fullWords; w++) dirty[w] = ulong.MaxValue;
        int rem = _brickCount & 63;
        if (rem != 0) dirty[fullWords] = (1UL << rem) - 1UL;
        _dirtyBrickCount = _brickCount;
    }

    private void InitBrickCacheFromTree(Tree64<T> source)
    {
        var span = source.AsSpan();
        var kind = span.StorageKind;
        if (kind == Tree64StorageKind.Empty)
        {
            _brickEntries.AsSpan().Clear();
            if (_blockNonEmpty is not null)
            {
                _blockNonEmpty.AsSpan().Clear();
                _blockMixedMask.AsSpan().Clear();
                _blockMixedValSum.AsSpan().Clear();
            }
            _dirtyBrickCount = 0;
            return;
        }
        if (kind == Tree64StorageKind.Uniform)
        {
            T u = source.Get(0, 0, 0);
            var uniformEntry = new BrickEntry
            {
                LeafMask = ulong.MaxValue,
                UniformValue = u,
                Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform
            };
            _brickEntries.AsSpan().Fill(uniformEntry);
            if (_blockNonEmpty is not null)
            {
                _blockNonEmpty.AsSpan().Fill(ulong.MaxValue);
                _blockMixedMask.AsSpan().Clear();
                _blockMixedValSum.AsSpan().Clear();
            }
            _dirtyBrickCount = 0;
            return;
        }
        if (kind == Tree64StorageKind.Dense)
        {
            MarkAllBricksDirty();
            UpdateDirtyBricks();
            return;
        }

        // Walk sparse nodes of source directly to populate _brickEntries without scanning empty/uniform voxels!
        _brickEntries.AsSpan().Clear();
        if (_blockNonEmpty is not null)
        {
            _blockNonEmpty.AsSpan().Clear();
            _blockMixedMask.AsSpan().Clear();
            _blockMixedValSum.AsSpan().Clear();
        }
        _brickValUsed = 0;
        _brickValLive = 0;

        var raw = span.Data;
        uint valuesOffset = (uint)span.ValuesByteOffset;
        if (span.EncodingVersion == Tree64FormatVersion.V2)
        {
            PopulateBrickCacheFromNodeV2(raw, span.LeafNodesByteOffsetInternal, valuesOffset, 0u, 0, 0, 0, Tree64Codec.RootShift(_levels), Tree64Codec.RootActiveMask(_levels));
        }
        else
        {
            PopulateBrickCacheFromNodeV1(raw, valuesOffset, 0u, 0, 0, 0, Tree64Codec.RootShift(_levels), Tree64Codec.RootActiveMask(_levels));
        }
        _dirtyBricks.AsSpan().Clear();
        _dirtyBrickCount = 0;
    }

    private void PopulateBrickCacheFromNodeV2(
        ReadOnlySpan<byte> data,
        uint leafNodesOffset,
        uint valuesOffset,
        uint nodeIdx,
        int baseBX, int baseBY, int baseBZ,
        int childShift,
        ulong activeMask)
    {
        if (childShift == 0)
        {
            var leaf = Tree64Codec.ReadLeafNodeV2Unchecked(data, leafNodesOffset, nodeIdx);
            int brickIdx = baseBX * _brickPlane + baseBY * _brickSide + baseBZ;
            int cnt = (int)leaf.ValuePopCount;
            EnsureBrickSlabCapacity(_brickValUsed + cnt);
            int dstStart = _brickValUsed;
            if (BitConverter.IsLittleEndian && cnt > 0)
                data.Slice((int)valuesOffset + (int)leaf.FirstValueIndex * Unsafe.SizeOf<T>(), cnt * Unsafe.SizeOf<T>())
                    .CopyTo(MemoryMarshal.AsBytes(_brickValSlab.AsSpan(dstStart, cnt)));
            else
                for (int i = 0; i < cnt; i++)
                    _brickValSlab![dstStart + i] = Tree64Codec<T>.ReadValueUnchecked(data, valuesOffset, leaf.FirstValueIndex + (uint)i);
            _brickValUsed += cnt;
            _brickValLive += cnt;
            _brickEntries![brickIdx] = new BrickEntry
            {
                LeafMask = leaf.LeafMask, ValStart = dstStart, UniformValue = default,
                Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed, ValCount = (byte)cnt
            };
            UpdateBlockSummaryBits(baseBX, baseBY, baseBZ, oldLive: 0, newKind: Tree64Codec<T>.BrickAnalysisKind.Mixed, newLive: cnt);
            return;
        }

        var node = Tree64Codec.ReadInternalNodeV2Unchecked(data, nodeIdx);
        int nextShift = childShift - 2;
        int brickStep = 1 << nextShift;
        ulong childMask = node.ChildMask & activeMask;
        ulong leafMask = node.LeafMask & activeMask;
        uint childCursor = node.FirstChildIndex;
        uint valCursor = node.FirstValueIndex;

        ulong rem = childMask | leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;
            int bx = baseBX + ((b >> 4) & 3) * brickStep;
            int by = baseBY + ((b >> 2) & 3) * brickStep;
            int bz = baseBZ + (b & 3) * brickStep;

            if ((childMask & bit) != 0UL)
            {
                PopulateBrickCacheFromNodeV2(data, leafNodesOffset, valuesOffset, childCursor++, bx, by, bz, nextShift, Tree64Codec.FullActiveMask);
            }
            else
            {
                T lv = Tree64Codec<T>.ReadValueUnchecked(data, valuesOffset, valCursor++);
                var uEntry = new BrickEntry { LeafMask = ulong.MaxValue, UniformValue = lv, Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform };
                for (int dx = 0; dx < brickStep; dx++)
                for (int dy = 0; dy < brickStep; dy++)
                for (int dz = 0; dz < brickStep; dz++)
                {
                    int bIdx = (bx + dx) * _brickPlane + (by + dy) * _brickSide + (bz + dz);
                    _brickEntries![bIdx] = uEntry;
                    UpdateBlockSummaryBits(bx + dx, by + dy, bz + dz, oldLive: 0, newKind: Tree64Codec<T>.BrickAnalysisKind.Uniform, newLive: 0);
                }
            }
        }
    }

    private void PopulateBrickCacheFromNodeV1(
        ReadOnlySpan<byte> data,
        uint valuesOffset,
        uint nodeIdx,
        int baseBX, int baseBY, int baseBZ,
        int childShift,
        ulong activeMask)
    {
        Tree64Node node = Tree64Codec.ReadNodeUnchecked(data, nodeIdx);
        if (childShift == 0)
        {
            int brickIdx = baseBX * _brickPlane + baseBY * _brickSide + baseBZ;
            int cnt = Tree64BitOps.PopCount(node.LeafMask);
            EnsureBrickSlabCapacity(_brickValUsed + cnt);
            int dstStart = _brickValUsed;
            if (BitConverter.IsLittleEndian && cnt > 0)
            {
                data.Slice((int)valuesOffset + (int)node.FirstValueIndex * Unsafe.SizeOf<T>(), cnt * Unsafe.SizeOf<T>())
                    .CopyTo(MemoryMarshal.AsBytes(_brickValSlab.AsSpan(dstStart, cnt)));
            }
            else
            {
                for (int i = 0; i < cnt; i++)
                    _brickValSlab![dstStart + i] = Tree64Codec<T>.ReadValueUnchecked(data, valuesOffset, node.FirstValueIndex + (uint)i);
            }
            _brickValUsed += cnt;
            _brickValLive += cnt;
            _brickEntries![brickIdx] = new BrickEntry
            {
                LeafMask = node.LeafMask,
                ValStart = dstStart,
                UniformValue = default,
                Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed,
                ValCount = (byte)cnt
            };
            UpdateBlockSummaryBits(baseBX, baseBY, baseBZ, oldLive: 0, newKind: Tree64Codec<T>.BrickAnalysisKind.Mixed, newLive: cnt);
            return;
        }

        int nextShift = childShift - 2;
        int brickStep = 1 << nextShift;
        ulong childMask = node.ChildMask & activeMask;
        ulong leafMask = node.LeafMask & activeMask;
        uint childCursor = node.FirstChildIndex;
        uint valCursor = node.FirstValueIndex;

        ulong rem = childMask | leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int bx = baseBX + ((b >> 4) & 3) * brickStep;
            int by = baseBY + ((b >> 2) & 3) * brickStep;
            int bz = baseBZ + (b & 3) * brickStep;

            if ((childMask & bit) != 0UL)
            {
                PopulateBrickCacheFromNodeV1(data, valuesOffset, childCursor++, bx, by, bz, nextShift, Tree64Codec.FullActiveMask);
            }
            else
            {
                T lv = Tree64Codec<T>.ReadValueUnchecked(data, valuesOffset, valCursor++);
                var uEntry = new BrickEntry
                {
                    LeafMask = ulong.MaxValue,
                    UniformValue = lv,
                    Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform
                };
                for (int dx = 0; dx < brickStep; dx++)
                for (int dy = 0; dy < brickStep; dy++)
                for (int dz = 0; dz < brickStep; dz++)
                {
                    int bIdx = (bx + dx) * _brickPlane + (by + dy) * _brickSide + (bz + dz);
                    _brickEntries![bIdx] = uEntry;
                    UpdateBlockSummaryBits(bx + dx, by + dy, bz + dz, oldLive: 0, newKind: Tree64Codec<T>.BrickAnalysisKind.Uniform, newLive: 0);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateBlockSummaryBits(int bx, int by, int bz, int oldLive, Tree64Codec<T>.BrickAnalysisKind newKind, int newLive)
    {
        if (_blockNonEmpty is null) return;
        int blockSlot = ((bx >> 2) << 4) | ((by >> 2) << 2) | (bz >> 2);
        ulong localBit = 1UL << (((bx & 3) << 4) | ((by & 3) << 2) | (bz & 3));
        if (newKind == Tree64Codec<T>.BrickAnalysisKind.Empty)
        {
            _blockNonEmpty[blockSlot] &= ~localBit;
            _blockMixedMask![blockSlot] &= ~localBit;
        }
        else if (newKind == Tree64Codec<T>.BrickAnalysisKind.Uniform)
        {
            _blockNonEmpty[blockSlot] |= localBit;
            _blockMixedMask![blockSlot] &= ~localBit;
        }
        else
        {
            _blockNonEmpty[blockSlot] |= localBit;
            _blockMixedMask![blockSlot] |= localBit;
        }
        _blockMixedValSum![blockSlot] += newLive - oldLive;
    }

    private void EnsureBrickSlabCapacity(int needed)
    {
        if (needed <= _brickValSlab!.Length) return;
        // If >50% of slab is dead garbage from prior edits, compact in-place instead of growing!
        if (_brickValLive * 2 + 64 < _brickValSlab.Length && needed > _brickValSlab.Length)
        {
            CompactBrickSlab();
            if (needed <= _brickValSlab.Length) return;
        }
        var next = ArrayPool<T>.Shared.Rent(Math.Max(needed, _brickValSlab.Length * 2));
        _brickValSlab.AsSpan(0, _brickValUsed).CopyTo(next);
        ArrayPool<T>.Shared.Return(_brickValSlab);
        _brickValSlab = next;
    }

    private void CompactBrickSlab()
    {
        var entries = _brickEntries!;
        var oldSlab = _brickValSlab!;
        var newSlab = ArrayPool<T>.Shared.Rent(Math.Max(256, _brickValLive * 2));
        int cursor = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed)
            {
                int cnt = entries[i].ValCount;
                oldSlab.AsSpan(entries[i].ValStart, cnt).CopyTo(newSlab.AsSpan(cursor, cnt));
                entries[i].ValStart = cursor;
                cursor += cnt;
            }
        }
        ArrayPool<T>.Shared.Return(oldSlab);
        _brickValSlab = newSlab;
        _brickValUsed = cursor;
        _brickValLive = cursor;
    }

    private void UpdateDirtyBricks()
    {
        if (_dirtyBrickCount == 0) return;
        _inPlaceValid = false;

        var dirty = _dirtyBricks!;
        var entries = _brickEntries!;
        ref T voxelsRef = ref MemoryMarshal.GetReference(_voxels.AsSpan());
        Span<T> compacted = stackalloc T[64];
        ref T compRef = ref MemoryMarshal.GetReference(compacted);

        for (int w = 0; w < dirty.Length; w++)
        {
            ulong word = dirty[w];
            if (word == 0UL) continue;
            dirty[w] = 0UL;
            int baseBrick = w << 6;

            while (word != 0UL)
            {
                int bit = Tree64BitOps.TrailingZeroCount(word);
                word &= word - 1UL;
                int brickIdx = baseBrick + bit;

                ref BrickEntry entry = ref entries[brickIdx];
                int oldLive = entry.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed ? entry.ValCount : 0;

                var bKind = Tree64Codec<T>.AnalyzeBrick4x4x4(
                    ref Unsafe.Add(ref voxelsRef, (nuint)(uint)(brickIdx << 6)),
                    out ulong leafMask,
                    out T uniformVal,
                    ref compRef,
                    out int cnt);

                if (bKind == Tree64Codec<T>.BrickAnalysisKind.Empty)
                {
                    _brickValLive -= oldLive;
                    entry = default;
                    if (_blockNonEmpty is not null)
                        UpdateBlockSummaryBits(brickIdx >> 8, (brickIdx >> 4) & 15, brickIdx & 15, oldLive, Tree64Codec<T>.BrickAnalysisKind.Empty, 0);
                }
                else if (bKind == Tree64Codec<T>.BrickAnalysisKind.Uniform)
                {
                    _brickValLive -= oldLive;
                    entry = new BrickEntry
                    {
                        LeafMask = ulong.MaxValue,
                        ValStart = 0,
                        UniformValue = uniformVal,
                        Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform,
                        ValCount = 0
                    };
                    if (_blockNonEmpty is not null)
                        UpdateBlockSummaryBits(brickIdx >> 8, (brickIdx >> 4) & 15, brickIdx & 15, oldLive, Tree64Codec<T>.BrickAnalysisKind.Uniform, 0);
                }
                else
                {
                    int valStart;
                    if (entry.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed && cnt <= entry.ValCount)
                    {
                        // Reuse existing slab slot in-place when count did not grow!
                        valStart = entry.ValStart;
                    }
                    else
                    {
                        EnsureBrickSlabCapacity(_brickValUsed + cnt);
                        valStart = _brickValUsed;
                        _brickValUsed += cnt;
                    }
                    compacted.Slice(0, cnt).CopyTo(_brickValSlab.AsSpan(valStart, cnt));
                    _brickValLive += cnt - oldLive;
                    entry = new BrickEntry
                    {
                        LeafMask = leafMask,
                        ValStart = valStart,
                        UniformValue = default,
                        Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed,
                        ValCount = (byte)cnt
                    };
                    if (_blockNonEmpty is not null)
                        UpdateBlockSummaryBits(brickIdx >> 8, (brickIdx >> 4) & 15, brickIdx & 15, oldLive, Tree64Codec<T>.BrickAnalysisKind.Mixed, cnt);
                }
            }
        }

        _dirtyBrickCount = 0;
    }

    /// <summary>
    /// Flushes all pending dirty bricks into an immutable, GPU-ready <see cref="Tree64{T}"/> snapshot.
    /// Returns the cached snapshot in O(1) when <see cref="HasPendingChanges"/> is <c>false</c>.
    /// </summary>
    public Tree64<T> Flush(Tree64BuildOptions options = default)
    {
        ThrowIfDisposed();
        using var fmtScope = Tree64Codec.ScopeFormatVersion(options.FormatVersion);

        if (_levels < 2)
        {
            if (!_smallDirty && _cachedTree is not null && _cachedTree.EncodingVersion == options.FormatVersion)
                return _cachedTree;
            byte[] enc = Tree64Codec<T>.BuildFromDenseOwned(_voxels.AsSpan(0, _voxelCount), _levels, DenseVoxelLayout.Linear, 0);
            _smallDirty = false;
            return _cachedTree = Tree64<T>.CreateOwned(_levels, enc);
        }

        if (_dirtyBrickCount == 0 && _cachedTree is not null && _cachedTree.EncodingVersion == options.FormatVersion)
            return _cachedTree;

        UpdateDirtyBricks();
        using var dopScope = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        byte[] packet = _levels == 6 && _blockNonEmpty is not null && BitConverter.IsLittleEndian
            ? (options.FormatVersion == Tree64FormatVersion.V2 ? EmitLevel6DirectOwnedV2() : EmitLevel6DirectOwnedV1())
            : EmitCachedTreeOwned(options.FormatVersion);
        return _cachedTree = Tree64<T>.CreateOwned(_levels, packet);
    }

    /// <summary>
    /// Flushes all pending dirty bricks directly into a caller-owned byte buffer with zero steady-state GC allocations.
    /// </summary>
    public bool TryFlush(Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default)
    {
        ThrowIfDisposed();
        using var fmtScope = Tree64Codec.ScopeFormatVersion(options.FormatVersion);

        if (_levels < 2)
        {
            if (!_smallDirty && _cachedTree is not null && _cachedTree.EncodingVersion == options.FormatVersion)
            {
                var src = _cachedTree.Data.Span;
                if (destination.Length < src.Length) { bytesWritten = 0; return false; }
                src.CopyTo(destination);
                bytesWritten = src.Length;
                return true;
            }
            bool okSmall = Tree64Codec<T>.TryBuildFromDense(_voxels.AsSpan(0, _voxelCount), _levels, destination, out bytesWritten, DenseVoxelLayout.Linear, 0);
            if (okSmall) _smallDirty = false;
            return okSmall;
        }

        if (_dirtyBrickCount == 0 && _cachedTree is not null && _cachedTree.EncodingVersion == options.FormatVersion)
        {
            var src = _cachedTree.Data.Span;
            if (destination.Length < src.Length) { bytesWritten = 0; return false; }
            src.CopyTo(destination);
            bytesWritten = src.Length;
            return true;
        }

        UpdateDirtyBricks();
        using var dopScope = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        if (_levels == 6 && _blockNonEmpty is not null && BitConverter.IsLittleEndian)
        {
            return options.FormatVersion == Tree64FormatVersion.V2
                ? TryEmitLevel6DirectV2(destination, out bytesWritten, recordInPlace: false)
                : TryEmitLevel6DirectV1(destination, out bytesWritten, recordInPlace: false);
        }
        return TryEmitCachedTree(destination, out bytesWritten, options.FormatVersion);
    }

    /// <summary>
    /// Flushes all pending dirty bricks directly into a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO).
    /// </summary>
    public bool TryFlush(Span<uint> destinationWords, out int wordsWritten, Tree64BuildOptions options = default)
    {
        bool ok = TryFlush(MemoryMarshal.AsBytes(destinationWords), out int bytesWritten, options);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    /// <summary>
    /// Updates a caller-owned encoded packet <paramref name="buffer"/> in place when pending dirty bricks preserve the
    /// emitted node and value counts (patching only modified leaf masks and value slices in sub-microsecond time with
    /// zero allocations); otherwise rewrites the full packet and updates <paramref name="bytesWritten"/>.
    /// </summary>
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public bool TryFlushInPlace(Span<byte> buffer, ref int bytesWritten, Tree64BuildOptions options = default)
    {
        ThrowIfDisposed();
        if (_levels != 6 || _blockNonEmpty is null || !BitConverter.IsLittleEndian)
            return TryFlush(buffer, out bytesWritten, options);

        bool bufferMatches = false;
        if (_inPlaceValid &&
            _inPlaceFormat == options.FormatVersion &&
            bytesWritten == _inPlaceTotalBytes &&
            buffer.Length >= _inPlaceTotalBytes)
        {
            ref byte hRef = ref MemoryMarshal.GetReference(buffer);
            bufferMatches =
                Unsafe.ReadUnaligned<ulong>(ref hRef) == _inPlaceHdr0 &&
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 8)) == _inPlaceHdr1 &&
                (options.FormatVersion == Tree64FormatVersion.V1 ||
                 (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 16)) == _inPlaceHdr2 &&
                  Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 24)) == _inPlaceHdr3));
        }

        if (_dirtyBrickCount == 0)
        {
            if (bufferMatches)
                return true;

            using var fmtScope0 = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
            using var dopScope0 = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
            return options.FormatVersion == Tree64FormatVersion.V2
                ? TryEmitLevel6DirectV2(buffer, out bytesWritten, recordInPlace: true)
                : TryEmitLevel6DirectV1(buffer, out bytesWritten, recordInPlace: true);
        }

        if (bufferMatches && _dirtyBrickCount <= 256)
        {
            var dirtyBuf = _inPlaceDirtyBuf!;
            if (UpdateDirtyBricksAndCheckInPlace(dirtyBuf.AsSpan(0, 256), out int dirtyCount))
            {
                PatchInPlaceBuffer(buffer, dirtyBuf.AsSpan(0, dirtyCount), options.FormatVersion);
                return true;
            }
        }
        else
        {
            UpdateDirtyBricks();
        }

        using var fmtScope = Tree64Codec.ScopeFormatVersion(options.FormatVersion);
        using var dopScope = VoxelWorkScheduler.ScopeMaxDegreeOfParallelism(options.MaxDegreeOfParallelism);
        return options.FormatVersion == Tree64FormatVersion.V2
            ? TryEmitLevel6DirectV2(buffer, out bytesWritten, recordInPlace: true)
            : TryEmitLevel6DirectV1(buffer, out bytesWritten, recordInPlace: true);
    }

    /// <summary>
    /// Updates a caller-owned 32-bit word buffer (e.g. a mapped Vulkan SSBO) in place when pending dirty bricks
    /// preserve the emitted layout; otherwise rewrites the full packet and updates <paramref name="wordsWritten"/>.
    /// </summary>
    public bool TryFlushInPlace(Span<uint> bufferWords, ref int wordsWritten, Tree64BuildOptions options = default)
    {
        int bytesWritten = wordsWritten << 2;
        bool ok = TryFlushInPlace(MemoryMarshal.AsBytes(bufferWords), ref bytesWritten, options);
        wordsWritten = bytesWritten >> 2;
        return ok;
    }

    private void EnsureInPlaceTables()
    {
        _inPlaceSlotKind ??= ArrayPool<byte>.Shared.Rent(4096);
        _inPlaceSlotValCount ??= ArrayPool<byte>.Shared.Rent(4096);
        _inPlaceSlotValIndex ??= ArrayPool<int>.Shared.Rent(4096);
        _inPlaceSlotNodeIndex ??= ArrayPool<int>.Shared.Rent(4096);
        _inPlaceDirtyBuf ??= ArrayPool<int>.Shared.Rent(256);
        _inPlaceSlotKind.AsSpan(0, 4096).Clear();
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private bool UpdateDirtyBricksAndCheckInPlace(Span<int> dirtyList, out int dirtyCount)
    {
        var dirty = _dirtyBricks!;
        var entries = _brickEntries!;
        var slotKindArr = _inPlaceSlotKind!;
        var slotValCountArr = _inPlaceSlotValCount!;
        var blockNonEmpty = _blockNonEmpty!;
        var blockMixed = _blockMixedMask!;
        ref T voxelsRef = ref MemoryMarshal.GetReference(_voxels.AsSpan());
        Span<T> compacted = stackalloc T[64];
        ref T compRef = ref MemoryMarshal.GetReference(compacted);

        bool canPatch = true;
        int dCount = 0;

        for (int w = 0; w < dirty.Length; w++)
        {
            ulong word = dirty[w];
            if (word == 0UL) continue;
            dirty[w] = 0UL;
            int baseBrick = w << 6;

            while (word != 0UL)
            {
                int bit = Tree64BitOps.TrailingZeroCount(word);
                word &= word - 1UL;
                int brickIdx = baseBrick + bit;

                ref BrickEntry entry = ref entries[brickIdx];
                int oldLive = entry.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed ? entry.ValCount : 0;

                var bKind = Tree64Codec<T>.AnalyzeBrick4x4x4(
                    ref Unsafe.Add(ref voxelsRef, (nuint)(uint)(brickIdx << 6)),
                    out ulong leafMask,
                    out T uniformVal,
                    ref compRef,
                    out int cnt);

                int bx = brickIdx >> 8;
                int by = (brickIdx >> 4) & 15;
                int bz = brickIdx & 15;

                if (bKind == Tree64Codec<T>.BrickAnalysisKind.Empty)
                {
                    _brickValLive -= oldLive;
                    entry = default;
                    UpdateBlockSummaryBits(bx, by, bz, oldLive, Tree64Codec<T>.BrickAnalysisKind.Empty, 0);
                    canPatch = false;
                }
                else if (bKind == Tree64Codec<T>.BrickAnalysisKind.Uniform)
                {
                    _brickValLive -= oldLive;
                    entry = new BrickEntry
                    {
                        LeafMask = ulong.MaxValue,
                        ValStart = 0,
                        UniformValue = uniformVal,
                        Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform,
                        ValCount = 0
                    };
                    UpdateBlockSummaryBits(bx, by, bz, oldLive, Tree64Codec<T>.BrickAnalysisKind.Uniform, 0);
                    if (canPatch)
                    {
                        int rb = ((bx >> 2) << 4) | ((by >> 2) << 2) | (bz >> 2);
                        if (slotKindArr[brickIdx] != 1 ||
                            (blockNonEmpty[rb] == ulong.MaxValue && blockMixed[rb] == 0UL))
                        {
                            canPatch = false;
                        }
                        else
                        {
                            dirtyList[dCount++] = brickIdx;
                        }
                    }
                }
                else
                {
                    int valStart;
                    if (entry.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed && cnt <= entry.ValCount)
                    {
                        valStart = entry.ValStart;
                    }
                    else
                    {
                        EnsureBrickSlabCapacity(_brickValUsed + cnt);
                        valStart = _brickValUsed;
                        _brickValUsed += cnt;
                    }
                    compacted.Slice(0, cnt).CopyTo(_brickValSlab.AsSpan(valStart, cnt));
                    _brickValLive += cnt - oldLive;
                    entry = new BrickEntry
                    {
                        LeafMask = leafMask,
                        ValStart = valStart,
                        UniformValue = default,
                        Kind = (byte)Tree64Codec<T>.BrickAnalysisKind.Mixed,
                        ValCount = (byte)cnt
                    };
                    UpdateBlockSummaryBits(bx, by, bz, oldLive, Tree64Codec<T>.BrickAnalysisKind.Mixed, cnt);
                    if (canPatch)
                    {
                        if (slotKindArr[brickIdx] != 2 || slotValCountArr[brickIdx] != (byte)cnt)
                            canPatch = false;
                        else
                            dirtyList[dCount++] = brickIdx;
                    }
                }
            }
        }

        _dirtyBrickCount = 0;
        dirtyCount = dCount;
        if (!canPatch) _inPlaceValid = false;
        return canPatch;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private void PatchInPlaceBuffer(Span<byte> buffer, ReadOnlySpan<int> dirtyBricks, Tree64FormatVersion format)
    {
        ref byte bufRef = ref MemoryMarshal.GetReference(buffer);
        int valOff = _inPlaceValuesOffset;
        int leafOff = _inPlaceLeafNodesOffset;
        int valSize = Unsafe.SizeOf<T>();
        var entries = _brickEntries!;
        var slab = _brickValSlab!;
        var slotKindArr = _inPlaceSlotKind!;
        var slotValIdxArr = _inPlaceSlotValIndex!;
        var slotNodeIdxArr = _inPlaceSlotNodeIndex!;
        bool isV2 = format == Tree64FormatVersion.V2;

        for (int i = 0; i < dirtyBricks.Length; i++)
        {
            int brickIdx = dirtyBricks[i];
            ref BrickEntry e = ref entries[brickIdx];
            int valByteOff = valOff + slotValIdxArr[brickIdx] * valSize;
            if (slotKindArr[brickIdx] == 1)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bufRef, (nuint)(uint)valByteOff), e.UniformValue);
            }
            else
            {
                int nodeIdx = slotNodeIdxArr[brickIdx];
                int maskByteOff = isV2
                    ? leafOff + (nodeIdx << 4)
                    : Tree64Codec.HeaderSize + nodeIdx * Tree64Node.ByteSize + 8;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref bufRef, (nuint)(uint)maskByteOff), e.LeafMask);
                int cnt = e.ValCount;
                Unsafe.CopyBlockUnaligned(
                    ref Unsafe.Add(ref bufRef, (nuint)(uint)valByteOff),
                    ref Unsafe.As<T, byte>(ref slab[e.ValStart]),
                    (uint)(cnt * valSize));
            }
        }
    }

    private void EnsureEmitScratch(int minNodes, int minValues)
    {
        if (_emitNodes is null || _emitNodes.Length < minNodes)
        {
            if (_emitNodes is not null) ArrayPool<Tree64Node>.Shared.Return(_emitNodes);
            _emitNodes = ArrayPool<Tree64Node>.Shared.Rent(Math.Max(minNodes, 128));
        }
        if (_emitValues is null || _emitValues.Length < minValues)
        {
            if (_emitValues is not null) ArrayPool<T>.Shared.Return(_emitValues);
            _emitValues = ArrayPool<T>.Shared.Rent(Math.Max(minValues, 512));
        }
    }

    private struct EmitState
    {
        public Tree64Node[] Nodes;
        public T[] Values;
        public int NodeCount;
        public int ValueCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureNodeCap(int needed)
        {
            if (needed <= Nodes.Length) return;
            var next = ArrayPool<Tree64Node>.Shared.Rent(Math.Max(needed, Nodes.Length * 2));
            Nodes.AsSpan(0, NodeCount).CopyTo(next);
            ArrayPool<Tree64Node>.Shared.Return(Nodes);
            Nodes = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureValCap(int needed)
        {
            if (needed <= Values.Length) return;
            var next = ArrayPool<T>.Shared.Rent(Math.Max(needed, Values.Length * 2));
            Values.AsSpan(0, ValueCount).CopyTo(next);
            ArrayPool<T>.Shared.Return(Values);
            Values = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint AppendNodes(ReadOnlySpan<Tree64Node> src)
        {
            int c = src.Length;
            EnsureNodeCap(NodeCount + c);
            uint start = (uint)NodeCount;
            src.CopyTo(Nodes.AsSpan(NodeCount, c));
            NodeCount += c;
            return start;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint AppendValues(ReadOnlySpan<T> src)
        {
            int c = src.Length;
            EnsureValCap(ValueCount + c);
            uint start = (uint)ValueCount;
            src.CopyTo(Values.AsSpan(ValueCount, c));
            ValueCount += c;
            return start;
        }
    }

    private struct EmitOutcome
    {
        public byte Kind; // 0 = Empty, 1 = Uniform, 2 = Node
        public T UniformValue;
        public Tree64Node Node;
    }

    // -------------------------------------------------------------------------
    // Zero-Double-Copy Single-Pass Direct Emitter for 64^3 (Levels == 6)
    // Pre-counts exact node/value offsets in ~150 ns via _blockNonEmpty/_blockMixedMask/_blockMixedValSum,
    // then streams directly from _brickValSlab -> destination (parallelized across physical cores for >= 128 KiB!).
    // -------------------------------------------------------------------------

    private unsafe struct Level6DirectEmitState
    {
        public byte* DstPtr;
        public BrickEntry* EntriesPtr;
        public T* SlabPtr;
        public ulong* NonEmptyPtr;
        public ulong* MixedPtr;
        public byte* ActiveBlocks;
        public int* BlockL1NodeIdx;
        public int* BlockLeafNodeBase;
        public int* BlockValBase;
        public int LeafNodesOffset;
        public int ValuesOffset;
        public int ActiveCount;
        public byte* SlotKindPtr;
        public byte* SlotValCountPtr;
        public int* SlotValIndexPtr;
        public int* SlotNodeIndexPtr;
    }

#if !NET10_0_OR_GREATER
    private static readonly Action<object?, nint, int> s_level6DirectBlockWorker = Level6DirectBlockWorker;
    private static readonly Action<object?, nint, int> s_level6DirectBlockWorkerV2 = Level6DirectBlockWorkerV2;
#endif

    private static unsafe void Level6DirectBlockWorker(object? stateObj, nint statePtr, int blockOrder)
    {
        ref var s = ref Unsafe.AsRef<Level6DirectEmitState>((void*)statePtr);
        int rb = s.ActiveBlocks[blockOrder];
        int l1NodeIdx = s.BlockL1NodeIdx[rb];
        int leafNodeCursor = s.BlockLeafNodeBase[rb];
        int valCursor = s.BlockValBase[rb];
        int firstLeafNode = leafNodeCursor;
        int firstL1Val = valCursor;

        ulong bm = s.NonEmptyPtr[rb];
        ulong mix = s.MixedPtr[rb];
        ulong unif = bm & ~mix;

        int baseBX = ((rb >> 4) & 3) << 2;
        int baseBY = ((rb >> 2) & 3) << 2;
        int baseBZ = (rb & 3) << 2;

        Tree64Node* dstNodes = (Tree64Node*)(s.DstPtr + Tree64Codec.HeaderSize);
        T* dstVals = (T*)(s.DstPtr + s.ValuesOffset);
        BrickEntry* entries = s.EntriesPtr;
        T* slab = s.SlabPtr;
        bool rec = s.SlotKindPtr != null;

        // Write L1 node directly
        dstNodes[l1NodeIdx] = new Tree64Node(
            mix,
            unif,
            mix != 0UL ? (uint)firstLeafNode : 0u,
            unif != 0UL ? (uint)firstL1Val : 0u);

        // Write L1 uniform-brick values directly
        ulong uRem = unif;
        while (uRem != 0UL)
        {
            int lb = Tree64BitOps.TrailingZeroCount(uRem);
            uRem &= uRem - 1UL;
            int bx = baseBX + ((lb >> 4) & 3);
            int by = baseBY + ((lb >> 2) & 3);
            int bz = baseBZ + (lb & 3);
            int bIdx = (bx << 8) | (by << 4) | bz;
            if (rec)
            {
                s.SlotKindPtr[bIdx] = 1;
                s.SlotValIndexPtr[bIdx] = valCursor;
            }
            dstVals[valCursor++] = entries[bIdx].UniformValue;
        }

        // Write Mixed leaf nodes + copy their compacted values directly from slab -> destination!
        int valSize = Unsafe.SizeOf<T>();
        ulong mRem = mix;
        while (mRem != 0UL)
        {
            int lb = Tree64BitOps.TrailingZeroCount(mRem);
            mRem &= mRem - 1UL;
            int bx = baseBX + ((lb >> 4) & 3);
            int by = baseBY + ((lb >> 2) & 3);
            int bz = baseBZ + (lb & 3);
            int bIdx = (bx << 8) | (by << 4) | bz;
            ref BrickEntry e = ref entries[bIdx];
            int cnt = e.ValCount;
            if (rec)
            {
                s.SlotKindPtr[bIdx] = 2;
                s.SlotValCountPtr[bIdx] = (byte)cnt;
                s.SlotValIndexPtr[bIdx] = valCursor;
                s.SlotNodeIndexPtr[bIdx] = leafNodeCursor;
            }
            dstNodes[leafNodeCursor++] = new Tree64Node(0UL, e.LeafMask, 0u, (uint)valCursor);
            Unsafe.CopyBlockUnaligned(dstVals + valCursor, slab + e.ValStart, (uint)(cnt * valSize));
            valCursor += cnt;
        }
    }

    private static unsafe void Level6DirectBlockWorkerV2(object? stateObj, nint statePtr, int blockOrder)
    {
        ref var s = ref Unsafe.AsRef<Level6DirectEmitState>((void*)statePtr);
        int rb = s.ActiveBlocks[blockOrder];
        int l1NodeIdx = s.BlockL1NodeIdx[rb];
        int leafNodeCursor = s.BlockLeafNodeBase[rb];
        int valCursor = s.BlockValBase[rb];
        int firstLeafNode = leafNodeCursor;
        int firstL1Val = valCursor;

        ulong bm = s.NonEmptyPtr[rb];
        ulong mix = s.MixedPtr[rb];
        ulong unif = bm & ~mix;

        int baseBX = ((rb >> 4) & 3) << 2;
        int baseBY = ((rb >> 2) & 3) << 2;
        int baseBZ = (rb & 3) << 2;

        Tree64InternalNodeV2* dstInternals = (Tree64InternalNodeV2*)(s.DstPtr + Tree64Codec.HeaderSizeV2);
        Tree64LeafNodeV2* dstLeaves = (Tree64LeafNodeV2*)(s.DstPtr + s.LeafNodesOffset);
        T* dstVals = (T*)(s.DstPtr + s.ValuesOffset);
        BrickEntry* entries = s.EntriesPtr;
        T* slab = s.SlabPtr;
        bool rec = s.SlotKindPtr != null;

        // Write 32 B L1 internal node directly (FirstChildIndex indexes 16 B leaf table!)
        dstInternals[l1NodeIdx] = new Tree64InternalNodeV2(
            mix,
            unif,
            mix != 0UL ? (uint)firstLeafNode : 0u,
            unif != 0UL ? (uint)firstL1Val : 0u);

        ulong uRem = unif;
        while (uRem != 0UL)
        {
            int lb = Tree64BitOps.TrailingZeroCount(uRem);
            uRem &= uRem - 1UL;
            int bx = baseBX + ((lb >> 4) & 3);
            int by = baseBY + ((lb >> 2) & 3);
            int bz = baseBZ + (lb & 3);
            int bIdx = (bx << 8) | (by << 4) | bz;
            if (rec)
            {
                s.SlotKindPtr[bIdx] = 1;
                s.SlotValIndexPtr[bIdx] = valCursor;
            }
            dstVals[valCursor++] = entries[bIdx].UniformValue;
        }

        int valSize = Unsafe.SizeOf<T>();
        ulong mRem = mix;
        while (mRem != 0UL)
        {
            int lb = Tree64BitOps.TrailingZeroCount(mRem);
            mRem &= mRem - 1UL;
            int bx = baseBX + ((lb >> 4) & 3);
            int by = baseBY + ((lb >> 2) & 3);
            int bz = baseBZ + (lb & 3);
            int bIdx = (bx << 8) | (by << 4) | bz;
            ref BrickEntry e = ref entries[bIdx];
            int cnt = e.ValCount;
            if (rec)
            {
                s.SlotKindPtr[bIdx] = 2;
                s.SlotValCountPtr[bIdx] = (byte)cnt;
                s.SlotValIndexPtr[bIdx] = valCursor;
                s.SlotNodeIndexPtr[bIdx] = leafNodeCursor;
            }
            dstLeaves[leafNodeCursor++] = new Tree64LeafNodeV2(e.LeafMask, (uint)valCursor, (uint)cnt);
            Unsafe.CopyBlockUnaligned(dstVals + valCursor, slab + e.ValStart, (uint)(cnt * valSize));
            valCursor += cnt;
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private unsafe bool TryEmitLevel6DirectCore(
        Span<byte> destination,
        out int bytesWritten,
        out byte[]? ownedPacket,
        bool allocateOwned,
        Tree64FormatVersion format,
        bool recordInPlace)
    {
        ownedPacket = null;
        bytesWritten = 0;
        bool isV2 = format == Tree64FormatVersion.V2;

        var nonEmptyArr = _blockNonEmpty!;
        var mixedArr = _blockMixedMask!;
        var mixedValSumArr = _blockMixedValSum!;
        var entries = _brickEntries!;

        byte* activeBlocks = stackalloc byte[64];
        int* blockL1NodeIdx = stackalloc int[64];
        int* blockLeafNodeBase = stackalloc int[64];
        int* blockValBase = stackalloc int[64];
        Span<T> rootLeafVals = stackalloc T[64];

        ulong rootSubMask = 0UL;
        ulong rootLeafMask = 0UL;
        int rootLeafCnt = 0;
        int activeCount = 0;
        T firstRootU = default;
        bool allRootUniformSame = true;

        // Pass 1: O(64) exact pre-count (~150 ns)!
        for (int rb = 0; rb < 64; rb++)
        {
            ulong bm = nonEmptyArr[rb];
            if (bm == 0UL)
            {
                allRootUniformSame = false;
                continue;
            }

            ulong mix = mixedArr[rb];
            if (mix == 0UL && bm == ulong.MaxValue)
            {
                int baseBX = ((rb >> 4) & 3) << 2;
                int baseBY = ((rb >> 2) & 3) << 2;
                int baseBZ = (rb & 3) << 2;
                T u0 = entries[(baseBX << 8) | (baseBY << 4) | baseBZ].UniformValue;
                bool blockSame = true;
                for (int lx = 0; lx < 4 && blockSame; lx++)
                for (int ly = 0; ly < 4 && blockSame; ly++)
                {
                    int bRow = ((baseBX + lx) << 8) | ((baseBY + ly) << 4) | baseBZ;
                    if (!Tree64Codec<T>.AreEqual(in entries[bRow].UniformValue, in u0) ||
                        !Tree64Codec<T>.AreEqual(in entries[bRow + 1].UniformValue, in u0) ||
                        !Tree64Codec<T>.AreEqual(in entries[bRow + 2].UniformValue, in u0) ||
                        !Tree64Codec<T>.AreEqual(in entries[bRow + 3].UniformValue, in u0))
                        blockSame = false;
                }
                if (blockSame)
                {
                    rootLeafMask |= 1UL << rb;
                    rootLeafVals[rootLeafCnt++] = u0;
                    if (allRootUniformSame)
                    {
                        if (rootLeafCnt == 1) firstRootU = u0;
                        else if (!Tree64Codec<T>.AreEqual(in u0, in firstRootU)) allRootUniformSame = false;
                    }
                    continue;
                }
            }

            allRootUniformSame = false;
            rootSubMask |= 1UL << rb;
            activeBlocks[activeCount++] = (byte)rb;
        }

        if (rootSubMask == 0UL)
        {
            if (recordInPlace) _inPlaceValid = false;
            if (rootLeafMask == 0UL)
            {
                if (allocateOwned)
                {
                    ownedPacket = isV2 ? Tree64Codec<T>.BuildUniformOwnedV2(default, 6) : Tree64Codec<T>.BuildUniformOwned(default, 6);
                    return true;
                }
                return isV2
                    ? Tree64Codec<T>.TryBuildUniformV2(default, 6, destination, out bytesWritten)
                    : Tree64Codec<T>.TryBuildUniform(default, 6, destination, out bytesWritten);
            }
            if (rootLeafMask == ulong.MaxValue && allRootUniformSame)
            {
                if (allocateOwned)
                {
                    ownedPacket = isV2 ? Tree64Codec<T>.BuildUniformOwnedV2(firstRootU, 6) : Tree64Codec<T>.BuildUniformOwned(firstRootU, 6);
                    return true;
                }
                return isV2
                    ? Tree64Codec<T>.TryBuildUniformV2(firstRootU, 6, destination, out bytesWritten)
                    : Tree64Codec<T>.TryBuildUniform(firstRootU, 6, destination, out bytesWritten);
            }
        }

        // Compute exact node and value offsets for every active 16^3 block.
        int l1Start = 1;
        int leafCursor = isV2 ? 0 : 1 + activeCount;
        int valCursor = rootLeafCnt;

        for (int i = 0; i < activeCount; i++)
        {
            int rb = activeBlocks[i];
            blockL1NodeIdx[rb] = l1Start + i;
            blockLeafNodeBase[rb] = leafCursor;
            blockValBase[rb] = valCursor;

            ulong bm = nonEmptyArr[rb];
            ulong mix = mixedArr[rb];
            int mixedCnt = Tree64BitOps.PopCount(mix);
            int unifCnt = Tree64BitOps.PopCount(bm & ~mix);
            leafCursor += mixedCnt;
            valCursor += unifCnt + mixedValSumArr[rb];
        }

        int totalValues = valCursor;
        int valueSize = Unsafe.SizeOf<T>();
        int leafOffset = 0;
        int valuesOffset;
        int totalBytes;
        int rawNodeEnd;

        if (isV2)
        {
            int internalCount = 1 + activeCount;
            int leafCount = leafCursor;
            totalBytes = Tree64Codec<T>.ComputeTreeV2ByteLength(internalCount, leafCount, totalValues, out leafOffset, out valuesOffset);
            rawNodeEnd = leafOffset + leafCount * Tree64LeafNodeV2.ByteSize;
        }
        else
        {
            int totalNodes = leafCursor;
            int valueAlign = Math.Max(4, valueSize);
            rawNodeEnd = checked(Tree64Codec.HeaderSize + totalNodes * Tree64Node.ByteSize);
            valuesOffset = Tree64Codec.AlignUp(rawNodeEnd, valueAlign);
            totalBytes = Tree64Codec.AlignUp(checked(valuesOffset + totalValues * valueSize), 4);
        }

        Span<byte> outSpan;
        if (allocateOwned)
        {
#if NET10_0_OR_GREATER
            ownedPacket = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
            ownedPacket = new byte[totalBytes];
#endif
            outSpan = ownedPacket;
        }
        else
        {
            if (destination.Length < totalBytes)
            {
                if (recordInPlace) _inPlaceValid = false;
                bytesWritten = 0;
                return false;
            }
            outSpan = destination.Slice(0, totalBytes);
        }

        if (isV2)
        {
            Tree64Codec.WriteHeaderV2(outSpan, VoxelType<T>.SizeCode, 6, Tree64StorageKind.Tree,
                (uint)(1 + activeCount), (uint)leafCursor, (uint)leafOffset, (uint)totalValues, (uint)valuesOffset);
        }
        else
        {
            Tree64Codec.WriteHeader(outSpan, VoxelType<T>.SizeCode, 6, Tree64StorageKind.Tree,
                (uint)leafCursor, (uint)totalValues, (uint)valuesOffset);
        }

        if (valuesOffset > rawNodeEnd)
            outSpan.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();
        int rawValuesEnd = valuesOffset + totalValues * valueSize;
        if (totalBytes > rawValuesEnd)
            outSpan.Slice(rawValuesEnd, totalBytes - rawValuesEnd).Clear();

        // Write root node + root uniform leaf values
        if (isV2)
        {
            var rootNodeV2 = new Tree64InternalNodeV2(rootSubMask, rootLeafMask, activeCount > 0 ? 1u : 0u, 0u);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetReference(outSpan), Tree64Codec.HeaderSizeV2), rootNodeV2);
        }
        else
        {
            var rootNode = new Tree64Node(rootSubMask, rootLeafMask, activeCount > 0 ? 1u : 0u, 0u);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetReference(outSpan), Tree64Codec.HeaderSize), rootNode);
        }

        if (rootLeafCnt > 0)
            MemoryMarshal.AsBytes(rootLeafVals.Slice(0, rootLeafCnt))
                .CopyTo(outSpan.Slice(valuesOffset, rootLeafCnt * valueSize));

        if (recordInPlace)
            EnsureInPlaceTables();

        if (activeCount > 0)
        {
            fixed (byte* dstPtr = outSpan)
            fixed (BrickEntry* entriesPtr = entries)
            fixed (T* slabPtr = _brickValSlab)
            fixed (ulong* nePtr = nonEmptyArr)
            fixed (ulong* mxPtr = mixedArr)
            fixed (byte* skPtr = recordInPlace ? _inPlaceSlotKind : null)
            fixed (byte* scPtr = recordInPlace ? _inPlaceSlotValCount : null)
            fixed (int* svPtr = recordInPlace ? _inPlaceSlotValIndex : null)
            fixed (int* snPtr = recordInPlace ? _inPlaceSlotNodeIndex : null)
            {
                var state = new Level6DirectEmitState
                {
                    DstPtr = dstPtr,
                    EntriesPtr = entriesPtr,
                    SlabPtr = slabPtr,
                    NonEmptyPtr = nePtr,
                    MixedPtr = mxPtr,
                    ActiveBlocks = activeBlocks,
                    BlockL1NodeIdx = blockL1NodeIdx,
                    BlockLeafNodeBase = blockLeafNodeBase,
                    BlockValBase = blockValBase,
                    LeafNodesOffset = leafOffset,
                    ValuesOffset = valuesOffset,
                    ActiveCount = activeCount,
                    SlotKindPtr = skPtr,
                    SlotValCountPtr = scPtr,
                    SlotValIndexPtr = svPtr,
                    SlotNodeIndexPtr = snPtr
                };

                // 64^3 packet (~128-512 KiB) is strictly L3-resident: confine to caller's single L3 domain (PAR-05b)
                // to avoid cross-CCD Infinity Fabric bouncing and remote wakeups on sub-10 us flushes.
                int dop = totalBytes >= 131072
                    ? VoxelWorkScheduler.ComputeTargetConcurrency(activeCount, VoxelWorkProfile.LastL3)
                    : 1;
                if (dop > 1)
                {
#if NET10_0_OR_GREATER
                    if (isV2)
                        VoxelWorkScheduler.Execute(activeCount, VoxelWorkProfile.LastL3, &Level6DirectBlockWorkerV2, null, (nint)(&state));
                    else
                        VoxelWorkScheduler.Execute(activeCount, VoxelWorkProfile.LastL3, &Level6DirectBlockWorker, null, (nint)(&state));
#else
                    VoxelWorkScheduler.Execute(activeCount, VoxelWorkProfile.LastL3,
                        isV2 ? s_level6DirectBlockWorkerV2 : s_level6DirectBlockWorker, null, (nint)(&state));
#endif
                }
                else
                {
                    nint addr = (nint)(&state);
                    if (isV2)
                        for (int i = 0; i < activeCount; i++) Level6DirectBlockWorkerV2(null, addr, i);
                    else
                        for (int i = 0; i < activeCount; i++) Level6DirectBlockWorker(null, addr, i);
                }
            }
        }

        if (recordInPlace)
        {
            ref byte hRef = ref MemoryMarshal.GetReference(outSpan);
            _inPlaceHdr0 = Unsafe.ReadUnaligned<ulong>(ref hRef);
            _inPlaceHdr1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 8));
            if (isV2)
            {
                _inPlaceHdr2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 16));
                _inPlaceHdr3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref hRef, 24));
            }
            _inPlaceFormat = format;
            _inPlaceTotalBytes = totalBytes;
            _inPlaceLeafNodesOffset = leafOffset;
            _inPlaceValuesOffset = valuesOffset;
            _inPlaceValid = true;
        }

        bytesWritten = totalBytes;
        return true;
    }

    private byte[] EmitLevel6DirectOwnedV1()
    {
        TryEmitLevel6DirectCore(Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true, Tree64FormatVersion.V1, recordInPlace: false);
        return owned!;
    }

    private byte[] EmitLevel6DirectOwnedV2()
    {
        TryEmitLevel6DirectCore(Span<byte>.Empty, out _, out byte[]? owned, allocateOwned: true, Tree64FormatVersion.V2, recordInPlace: false);
        return owned!;
    }

    private bool TryEmitLevel6DirectV1(Span<byte> destination, out int bytesWritten, bool recordInPlace) =>
        TryEmitLevel6DirectCore(destination, out bytesWritten, out _, allocateOwned: false, Tree64FormatVersion.V1, recordInPlace);

    private bool TryEmitLevel6DirectV2(Span<byte> destination, out int bytesWritten, bool recordInPlace) =>
        TryEmitLevel6DirectCore(destination, out bytesWritten, out _, allocateOwned: false, Tree64FormatVersion.V2, recordInPlace);

    private byte[] EmitCachedTreeOwned(Tree64FormatVersion format)
    {
        EnsureEmitScratch(Math.Min(_brickCount + 128, 8192), Math.Max(256, _brickValLive + 128));
        var emit = new EmitState { Nodes = _emitNodes!, Values = _emitValues!, NodeCount = 1, ValueCount = 0 };
        var root = EmitRootFromCache(ref emit);
        _emitNodes = emit.Nodes;
        _emitValues = emit.Values;

        if (root.Kind == 0) return Tree64Codec<T>.BuildUniformOwned(default, _levels);
        if (root.Kind == 1) return Tree64Codec<T>.BuildUniformOwned(root.UniformValue, _levels);

        emit.Nodes[0] = root.Node;
        if (format == Tree64FormatVersion.V2)
        {
            Tree64Codec<T>.TrySerializeNodesAndValuesV2(
                emit.Nodes.AsSpan(0, emit.NodeCount),
                emit.Values.AsSpan(0, emit.ValueCount),
                _levels, Span<byte>.Empty, out _, out byte[]? ownedV2, allocateOwned: true);
            return ownedV2!;
        }
        return SerializeEmitOwnedV1(ref emit);
    }

    private bool TryEmitCachedTree(Span<byte> destination, out int bytesWritten, Tree64FormatVersion format)
    {
        EnsureEmitScratch(Math.Min(_brickCount + 128, 8192), Math.Max(256, _brickValLive + 128));
        var emit = new EmitState { Nodes = _emitNodes!, Values = _emitValues!, NodeCount = 1, ValueCount = 0 };
        var root = EmitRootFromCache(ref emit);
        _emitNodes = emit.Nodes;
        _emitValues = emit.Values;

        if (root.Kind == 0) return Tree64Codec<T>.TryBuildUniform(default, _levels, destination, out bytesWritten);
        if (root.Kind == 1) return Tree64Codec<T>.TryBuildUniform(root.UniformValue, _levels, destination, out bytesWritten);

        emit.Nodes[0] = root.Node;
        if (format == Tree64FormatVersion.V2)
        {
            return Tree64Codec<T>.TrySerializeNodesAndValuesV2(
                emit.Nodes.AsSpan(0, emit.NodeCount),
                emit.Values.AsSpan(0, emit.ValueCount),
                _levels, destination, out bytesWritten, out _, allocateOwned: false);
        }
        return TrySerializeEmitV1(ref emit, destination, out bytesWritten);
    }

    private EmitOutcome EmitRootFromCache(ref EmitState emit)
    {
        int rootShift = Tree64Codec.RootShift(_levels);
        if (_levels == 6 && _blockNonEmpty is not null)
            return EmitLevel6FromBlockBitmap(ref emit);

        return EmitNodeFromCache(ref emit, 0, 0, 0, rootShift, Tree64Codec.RootActiveMask(_levels));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private EmitOutcome EmitLevel6FromBlockBitmap(ref EmitState emit)
    {
        // Specialized O(active bricks) emitter for 64^3: skips all empty 16^3 blocks and all empty 4^3 bricks in 1 cycle!
        var blockMaskArr = _blockNonEmpty!;
        var entries = _brickEntries!;
        var slab = _brickValSlab!;

        Span<Tree64Node> rootChildren = stackalloc Tree64Node[64];
        Span<T> rootLeafVals = stackalloc T[64];
        int rootChildCnt = 0;
        ulong rootSubMask = 0UL;
        ulong rootLeafMask = 0UL;

        Span<Tree64Node> l1Children = stackalloc Tree64Node[64];
        Span<T> l1LeafVals = stackalloc T[64];

        for (int rb = 0; rb < 64; rb++)
        {
            ulong bm = blockMaskArr[rb];
            if (bm == 0UL) continue;

            int rx = (rb >> 4) & 3;
            int ry = (rb >> 2) & 3;
            int rz = rb & 3;
            int baseBX = rx << 2;
            int baseBY = ry << 2;
            int baseBZ = rz << 2;

            int l1ChildCnt = 0;
            ulong l1SubMask = 0UL;
            ulong l1LeafMask = 0UL;
            int l1LeafCnt = 0;
            T firstU = default;
            bool allUniformSame = bm == ulong.MaxValue;

            ulong rem = bm;
            while (rem != 0UL)
            {
                int lb = Tree64BitOps.TrailingZeroCount(rem);
                ulong lBit = 1UL << lb;
                rem &= rem - 1UL;

                int bx = baseBX + ((lb >> 4) & 3);
                int by = baseBY + ((lb >> 2) & 3);
                int bz = baseBZ + (lb & 3);
                int brickIdx = (bx << 8) | (by << 4) | bz;
                ref BrickEntry e = ref entries[brickIdx];

                if (e.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform)
                {
                    l1LeafMask |= lBit;
                    l1LeafVals[l1LeafCnt++] = e.UniformValue;
                    if (allUniformSame)
                    {
                        if (l1LeafCnt == 1) firstU = e.UniformValue;
                        else if (!Tree64Codec<T>.AreEqual(in e.UniformValue, in firstU)) allUniformSame = false;
                    }
                }
                else
                {
                    allUniformSame = false;
                    uint fv = emit.AppendValues(slab.AsSpan(e.ValStart, e.ValCount));
                    l1SubMask |= lBit;
                    l1Children[l1ChildCnt++] = new Tree64Node(0UL, e.LeafMask, 0u, fv);
                }
            }

            ulong rBit = 1UL << rb;
            if (l1SubMask == 0UL && allUniformSame)
            {
                rootLeafMask |= rBit;
                rootLeafVals[rb] = firstU;
            }
            else
            {
                uint fc = l1ChildCnt > 0 ? emit.AppendNodes(l1Children.Slice(0, l1ChildCnt)) : 0u;
                uint fv = l1LeafCnt > 0 ? emit.AppendValues(l1LeafVals.Slice(0, l1LeafCnt)) : 0u;
                rootSubMask |= rBit;
                rootChildren[rootChildCnt++] = new Tree64Node(l1SubMask, l1LeafMask, fc, fv);
            }
        }

        return FinalizeEmitNode(ref emit, rootSubMask, rootLeafMask, Tree64Codec.FullActiveMask,
            rootChildren.Slice(0, rootChildCnt), rootLeafVals);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private EmitOutcome EmitNodeFromCache(
        ref EmitState emit,
        int baseBX, int baseBY, int baseBZ,
        int childShift,
        ulong activeMask)
    {
        if (childShift == 0)
        {
            int brickIdx = baseBX * _brickPlane + baseBY * _brickSide + baseBZ;
            ref BrickEntry e = ref _brickEntries![brickIdx];
            if (e.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Empty)
                return default;
            if (e.Kind == (byte)Tree64Codec<T>.BrickAnalysisKind.Uniform)
                return new EmitOutcome { Kind = 1, UniformValue = e.UniformValue };

            uint fv = emit.AppendValues(_brickValSlab.AsSpan(e.ValStart, e.ValCount));
            return new EmitOutcome { Kind = 2, Node = new Tree64Node(0UL, e.LeafMask, 0u, fv) };
        }

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;

        int nextShift = childShift - 2;
        int brickStep = 1 << nextShift;

        ulong rem = activeMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            ulong bit = 1UL << b;
            rem &= rem - 1UL;

            int bx = baseBX + ((b >> 4) & 3) * brickStep;
            int by = baseBY + ((b >> 2) & 3) * brickStep;
            int bz = baseBZ + (b & 3) * brickStep;

            var child = EmitNodeFromCache(ref emit, bx, by, bz, nextShift, Tree64Codec.FullActiveMask);
            if (child.Kind == 2)
            {
                subMask |= bit;
                readyChildren[readyCount++] = child.Node;
            }
            else if (child.Kind == 1)
            {
                leafMask |= bit;
                leafValues[b] = child.UniformValue;
            }
        }

        return FinalizeEmitNode(ref emit, subMask, leafMask, activeMask, readyChildren.Slice(0, readyCount), leafValues);
    }

    private static EmitOutcome FinalizeEmitNode(
        ref EmitState emit,
        ulong subMask,
        ulong leafMask,
        ulong activeMask,
        ReadOnlySpan<Tree64Node> readyChildren,
        ReadOnlySpan<T> leafValuesBySlot)
    {
        if (subMask == 0UL && leafMask == 0UL)
            return default;

        if (subMask == 0UL && leafMask == activeMask)
        {
            int firstBit = Tree64BitOps.TrailingZeroCount(leafMask);
            T first = leafValuesBySlot[firstBit];
            bool allSame = true;
            ulong check = leafMask & ~(1UL << firstBit);
            while (check != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(check);
                check &= check - 1UL;
                if (!Tree64Codec<T>.AreEqual(in leafValuesBySlot[b], in first))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
                return new EmitOutcome { Kind = 1, UniformValue = first };
        }

        uint firstChild = readyChildren.Length > 0 ? emit.AppendNodes(readyChildren) : 0u;
        uint firstVal = 0u;
        if (leafMask != 0UL)
        {
            Span<T> packed = stackalloc T[64];
            int pCnt = 0;
            ulong lRem = leafMask;
            while (lRem != 0UL)
            {
                int b = Tree64BitOps.TrailingZeroCount(lRem);
                lRem &= lRem - 1UL;
                packed[pCnt++] = leafValuesBySlot[b];
            }
            firstVal = emit.AppendValues(packed.Slice(0, pCnt));
        }

        return new EmitOutcome { Kind = 2, Node = new Tree64Node(subMask, leafMask, firstChild, firstVal) };
    }

    private byte[] SerializeEmitOwnedV1(ref EmitState emit)
    {
        int valueSize = Unsafe.SizeOf<T>();
        int valueAlign = Math.Max(4, valueSize);
        int rawNodeEnd = checked(Tree64Codec.HeaderSize + emit.NodeCount * Tree64Node.ByteSize);
        int valuesOffset = Tree64Codec.AlignUp(rawNodeEnd, valueAlign);
        int totalBytes = Tree64Codec.AlignUp(checked(valuesOffset + emit.ValueCount * valueSize), 4);
#if NET10_0_OR_GREATER
        byte[] encoded = GC.AllocateUninitializedArray<byte>(totalBytes);
#else
        byte[] encoded = new byte[totalBytes];
#endif
        WriteEmitToSpanV1(ref emit, valuesOffset, encoded);
        return encoded;
    }

    private bool TrySerializeEmitV1(ref EmitState emit, Span<byte> destination, out int bytesWritten)
    {
        int valueSize = Unsafe.SizeOf<T>();
        int valueAlign = Math.Max(4, valueSize);
        int rawNodeEnd = checked(Tree64Codec.HeaderSize + emit.NodeCount * Tree64Node.ByteSize);
        int valuesOffset = Tree64Codec.AlignUp(rawNodeEnd, valueAlign);
        int totalBytes = Tree64Codec.AlignUp(checked(valuesOffset + emit.ValueCount * valueSize), 4);
        if (destination.Length < totalBytes)
        {
            bytesWritten = 0;
            return false;
        }
        WriteEmitToSpanV1(ref emit, valuesOffset, destination.Slice(0, totalBytes));
        bytesWritten = totalBytes;
        return true;
    }

    private void WriteEmitToSpanV1(ref EmitState emit, int valuesOffset, Span<byte> encoded)
    {
        int valueSize = Unsafe.SizeOf<T>();
        Tree64Codec.WriteHeader(
            encoded, VoxelType<T>.SizeCode, _levels, Tree64StorageKind.Tree,
            (uint)emit.NodeCount, (uint)emit.ValueCount, (uint)valuesOffset);

        int rawNodeEnd = Tree64Codec.HeaderSize + emit.NodeCount * Tree64Node.ByteSize;
        if (valuesOffset > rawNodeEnd)
            encoded.Slice(rawNodeEnd, valuesOffset - rawNodeEnd).Clear();

        int rawValuesEnd = valuesOffset + emit.ValueCount * valueSize;
        if (encoded.Length > rawValuesEnd)
            encoded.Slice(rawValuesEnd, encoded.Length - rawValuesEnd).Clear();

        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(emit.Nodes.AsSpan(0, emit.NodeCount))
                .CopyTo(encoded.Slice(Tree64Codec.HeaderSize, emit.NodeCount * Tree64Node.ByteSize));
            if (emit.ValueCount > 0)
                MemoryMarshal.AsBytes(emit.Values.AsSpan(0, emit.ValueCount))
                    .CopyTo(encoded.Slice(valuesOffset, emit.ValueCount * valueSize));
        }
        else
        {
            for (int i = 0; i < emit.NodeCount; i++)
                Tree64Codec.WriteNodeUnchecked(encoded, i, in emit.Nodes[i]);
            for (int i = 0; i < emit.ValueCount; i++)
                Tree64Codec<T>.WriteValueUnchecked(encoded, valuesOffset, i, emit.Values[i]);
        }
    }

    /// <summary>Returns all pooled voxel, brick-slab, in-place layout, and emit scratch buffers to <see cref="ArrayPool{T}.Shared"/>.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inPlaceValid = false;
        if (_voxels is not null) { ArrayPool<T>.Shared.Return(_voxels); _voxels = null; }
        if (_brickValSlab is not null) { ArrayPool<T>.Shared.Return(_brickValSlab); _brickValSlab = null; }
        if (_emitNodes is not null) { ArrayPool<Tree64Node>.Shared.Return(_emitNodes); _emitNodes = null; }
        if (_emitValues is not null) { ArrayPool<T>.Shared.Return(_emitValues); _emitValues = null; }
        if (_inPlaceSlotKind is not null) { ArrayPool<byte>.Shared.Return(_inPlaceSlotKind); _inPlaceSlotKind = null; }
        if (_inPlaceSlotValCount is not null) { ArrayPool<byte>.Shared.Return(_inPlaceSlotValCount); _inPlaceSlotValCount = null; }
        if (_inPlaceSlotValIndex is not null) { ArrayPool<int>.Shared.Return(_inPlaceSlotValIndex); _inPlaceSlotValIndex = null; }
        if (_inPlaceSlotNodeIndex is not null) { ArrayPool<int>.Shared.Return(_inPlaceSlotNodeIndex); _inPlaceSlotNodeIndex = null; }
        if (_inPlaceDirtyBuf is not null) { ArrayPool<int>.Shared.Return(_inPlaceDirtyBuf); _inPlaceDirtyBuf = null; }
        _cachedTree = null;
    }
}

/// <summary>Convenience <see cref="uint"/> specialization of <see cref="MutableTree64{T}"/>.</summary>
public sealed class MutableTree64 : IDisposable
{
    private readonly MutableTree64<uint> _inner;

    /// <summary>Creates an empty mutable <see cref="uint"/> 64-tree.</summary>
    public MutableTree64(int levels) => _inner = new MutableTree64<uint>(levels);

    /// <summary>Creates a uniform mutable <see cref="uint"/> 64-tree.</summary>
    public MutableTree64(int levels, uint uniformValue) => _inner = new MutableTree64<uint>(levels, uniformValue);

    /// <summary>Creates a mutable <see cref="uint"/> 64-tree initialized from a dense voxel buffer.</summary>
    public MutableTree64(int levels, ReadOnlySpan<uint> values, DenseVoxelLayout layout = DenseVoxelLayout.Linear) =>
        _inner = new MutableTree64<uint>(levels, values, layout);

    /// <summary>Creates a mutable <see cref="uint"/> 64-tree initialized from an existing <see cref="Tree64"/>.</summary>
    public MutableTree64(Tree64 source) =>
        _inner = new MutableTree64<uint>(source is null ? throw new ArgumentNullException(nameof(source)) : source.AsGeneric());

    /// <summary>Gets the underlying generic <see cref="MutableTree64{T}"/> instance.</summary>
    public MutableTree64<uint> AsGeneric() => _inner;
    /// <summary>Gets the log2 side length.</summary>
    public int Levels => _inner.Levels;
    /// <summary>Gets the voxel count per axis.</summary>
    public int SideLength => _inner.SideLength;
    /// <summary>Gets the total logical voxel count.</summary>
    public long LongCount => _inner.LongCount;
    /// <summary>Gets the number of 4x4x4 bricks marked dirty since the last flush.</summary>
    public int DirtyBrickCount => _inner.DirtyBrickCount;
    /// <summary>Gets whether any modifications are pending flush.</summary>
    public bool HasPendingChanges => _inner.HasPendingChanges;

    /// <summary>Gets or sets the voxel value at <c>(x, y, z)</c>.</summary>
    public uint this[int x, int y, int z] { get => _inner[x, y, z]; set => _inner[x, y, z] = value; }
    /// <summary>Reads the voxel value at <c>(x, y, z)</c>.</summary>
    public uint Get(int x, int y, int z) => _inner.Get(x, y, z);
    /// <summary>Writes the voxel value at <c>(x, y, z)</c>.</summary>
    public void Set(int x, int y, int z, uint value) => _inner.Set(x, y, z, value);
    /// <summary>Replaces all 64 voxels of a 4x4x4 brick.</summary>
    public void SetBrick4x4x4(int brickX, int brickY, int brickZ, ReadOnlySpan<uint> brick64) =>
        _inner.SetBrick4x4x4(brickX, brickY, brickZ, brick64);
    /// <summary>Returns a zero-copy span over the 64 voxels of a 4x4x4 brick.</summary>
    public ReadOnlySpan<uint> GetBrick4x4x4Span(int brickX, int brickY, int brickZ) =>
        _inner.GetBrick4x4x4Span(brickX, brickY, brickZ);
    /// <summary>Clears the volume to zero.</summary>
    public void Clear() => _inner.Clear();
    /// <summary>Fills the volume uniformly with <paramref name="value"/>.</summary>
    public void Fill(uint value) => _inner.Fill(value);
    /// <summary>Flushes dirty bricks into an immutable <see cref="Tree64"/> snapshot.</summary>
    public Tree64 Flush(Tree64BuildOptions options = default) => new(_inner.Flush(options));
    /// <summary>Flushes dirty bricks directly into caller-owned bytes with zero steady-state allocations.</summary>
    public bool TryFlush(Span<byte> destination, out int bytesWritten, Tree64BuildOptions options = default) =>
        _inner.TryFlush(destination, out bytesWritten, options);
    /// <summary>Flushes dirty bricks directly into caller-owned 32-bit words.</summary>
    public bool TryFlush(Span<uint> destinationWords, out int wordsWritten, Tree64BuildOptions options = default) =>
        _inner.TryFlush(destinationWords, out wordsWritten, options);
    /// <summary>Updates a caller-owned byte buffer in place when layout is unchanged, falling back to full flush otherwise.</summary>
    public bool TryFlushInPlace(Span<byte> buffer, ref int bytesWritten, Tree64BuildOptions options = default) =>
        _inner.TryFlushInPlace(buffer, ref bytesWritten, options);
    /// <summary>Updates a caller-owned 32-bit word buffer in place when layout is unchanged, falling back to full flush otherwise.</summary>
    public bool TryFlushInPlace(Span<uint> bufferWords, ref int wordsWritten, Tree64BuildOptions options = default) =>
        _inner.TryFlushInPlace(bufferWords, ref wordsWritten, options);
    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();
}
