using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

/// <summary>Identifies a chunk in an unbounded, signed three-dimensional grid.</summary>
public readonly struct ChunkCoordinate : IEquatable<ChunkCoordinate>
{
    /// <summary>Creates a chunk coordinate.</summary>
    public ChunkCoordinate(long x, long y, long z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    /// <summary>The chunk X coordinate.</summary>
    public long X { get; }
    /// <summary>The chunk Y coordinate.</summary>
    public long Y { get; }
    /// <summary>The chunk Z coordinate.</summary>
    public long Z { get; }

    /// <summary>Deconstructs this coordinate.</summary>
    public void Deconstruct(out long x, out long y, out long z)
    {
        x = X;
        y = Y;
        z = Z;
    }

    /// <inheritdoc />
    public bool Equals(ChunkCoordinate other) => X == other.X && Y == other.Y && Z == other.Z;
    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ChunkCoordinate other && Equals(other);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(X, Y, Z);
    /// <inheritdoc />
    public override string ToString() => $"({X}, {Y}, {Z})";

    /// <summary>Tests two coordinates for equality.</summary>
    public static bool operator ==(ChunkCoordinate left, ChunkCoordinate right) => left.Equals(right);
    /// <summary>Tests two coordinates for inequality.</summary>
    public static bool operator !=(ChunkCoordinate left, ChunkCoordinate right) => !left.Equals(right);
}

/// <summary>Identifies a base or level-of-detail chunk in an unbounded world.</summary>
public readonly struct ChunkAddress : IEquatable<ChunkAddress>
{
    /// <summary>Creates an address from an LOD level and its chunk coordinate.</summary>
    public ChunkAddress(int lodLevel, ChunkCoordinate coordinate)
    {
        if (lodLevel < 0) throw new ArgumentOutOfRangeException(nameof(lodLevel));
        LodLevel = lodLevel;
        Coordinate = coordinate;
    }

    /// <summary>Creates an address from an LOD level and chunk-coordinate components.</summary>
    public ChunkAddress(int lodLevel, long x, long y, long z) :
        this(lodLevel, new ChunkCoordinate(x, y, z)) { }

    /// <summary>Zero-based LOD level. Level zero is the base chunk layer.</summary>
    public int LodLevel { get; }
    /// <summary>The coordinate within this LOD layer.</summary>
    public ChunkCoordinate Coordinate { get; }
    /// <summary>The chunk X coordinate.</summary>
    public long X => Coordinate.X;
    /// <summary>The chunk Y coordinate.</summary>
    public long Y => Coordinate.Y;
    /// <summary>The chunk Z coordinate.</summary>
    public long Z => Coordinate.Z;

    /// <inheritdoc />
    public bool Equals(ChunkAddress other) =>
        LodLevel == other.LodLevel && Coordinate == other.Coordinate;
    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ChunkAddress other && Equals(other);
    /// <inheritdoc />
    public override int GetHashCode()
    {
        var coordinateHash = Coordinate.GetHashCode();
        return LodLevel == 0 ? coordinateHash : HashCode.Combine(coordinateHash, LodLevel);
    }
    /// <inheritdoc />
    public override string ToString() => $"LOD {LodLevel} {Coordinate}";

    /// <summary>Tests two addresses for equality.</summary>
    public static bool operator ==(ChunkAddress left, ChunkAddress right) => left.Equals(right);
    /// <summary>Tests two addresses for inequality.</summary>
    public static bool operator !=(ChunkAddress left, ChunkAddress right) => !left.Equals(right);
}

/// <summary>Maps immutable chunks into an effectively unbounded, signed global voxel coordinate system.</summary>
/// <remarks>
/// Chunk coordinates address entries in <see cref="Chunks"/>; voxel coordinates passed to
/// <see cref="Get(int, long, long, long)"/> and <see cref="TryGet(int, long, long, long, out uint)"/>
/// are global. Chunk side length must be a power of two,
/// so each global coordinate is routed with an arithmetic shift and a bit mask. This type is not
/// thread-safe; synchronize access when chunks can be changed concurrently with reads.
/// </remarks>
public sealed partial class WorldEntity
{
    /// <summary>Number of most-recently-used chunks retained by the lookup cache.</summary>
    public const int RecentChunkCapacity = 10;

    private readonly RecentChunkMap<OctreeChunk> _chunks = new(RecentChunkCapacity);
    private readonly int _chunkMask;

    /// <summary>Creates a global coordinate system for chunks of one fixed schema.</summary>
    /// <param name="chunkSize">Chunk side length; it must be a power of two in the range 1..512.</param>
    /// <param name="channelCount">Number of channels required in every chunk.</param>
    public WorldEntity(int chunkSize, int channelCount)
    {
        ChunkShift = ValidateChunkSize(chunkSize);
        if (channelCount <= 0) throw new ArgumentOutOfRangeException(nameof(channelCount));
        ChunkSize = chunkSize;
        ChannelCount = channelCount;
        _chunkMask = chunkSize - 1;
    }

    /// <summary>The fixed power-of-two chunk side length.</summary>
    public int ChunkSize { get; }
    /// <summary>The base-two logarithm of <see cref="ChunkSize"/> used for global-to-chunk shifts.</summary>
    public int ChunkShift { get; }
    /// <summary>The number of channels required in every chunk.</summary>
    public int ChannelCount { get; }
    /// <summary>The number of loaded base-layer chunks.</summary>
    public int ChunkCount => _chunks.BaseCount;
    /// <summary>The number of loaded chunks across every LOD layer.</summary>
    public int ResidentChunkCount => _chunks.Count;
    /// <summary>A read-only view of the base-layer chunk dictionary.</summary>
    public IReadOnlyDictionary<ChunkCoordinate, OctreeChunk> Chunks => _chunks.Items;
    /// <summary>A read-only view of resident chunks across every LOD layer.</summary>
    public IReadOnlyDictionary<ChunkAddress, OctreeChunk> ResidentChunks => _chunks.AllItems;
    /// <summary>The largest LOD level whose power-of-two coverage fits in a signed Int64.</summary>
    public int MaxLodLevel => 62 - ChunkShift;

    /// <summary>Returns the chunk coordinate containing a global voxel coordinate.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ChunkCoordinate GetChunkCoordinate(long x, long y, long z) =>
        new(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift);

    /// <summary>Returns the LOD chunk containing a global base-voxel coordinate.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ChunkAddress GetChunkAddress(int lodLevel, long x, long y, long z)
    {
        var shift = GetLodChunkShift(lodLevel);
        return new ChunkAddress(lodLevel, x >> shift, y >> shift, z >> shift);
    }

    /// <summary>Returns the coordinate shift for an LOD layer.</summary>
    public int GetLodChunkShift(int lodLevel)
    {
        ValidateLodLevel(lodLevel);
        return ChunkShift + lodLevel;
    }

    /// <summary>Returns the side length, in base voxels, covered by an LOD chunk.</summary>
    public long GetLodChunkCoverage(int lodLevel) => 1L << GetLodChunkShift(lodLevel);

    /// <summary>Resolves global voxel coordinates into a chunk coordinate and chunk-local coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResolveCoordinates(long x, long y, long z, out ChunkCoordinate chunk,
        out int localX, out int localY, out int localZ)
    {
        chunk = new ChunkCoordinate(x >> ChunkShift, y >> ChunkShift, z >> ChunkShift);
        localX = (int)(x & _chunkMask);
        localY = (int)(y & _chunkMask);
        localZ = (int)(z & _chunkMask);
    }

    /// <summary>Resolves global base-voxel coordinates into an LOD address and sample coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResolveLodCoordinates(int lodLevel, long x, long y, long z,
        out ChunkAddress address, out int localX, out int localY, out int localZ)
    {
        var chunkShift = GetLodChunkShift(lodLevel);
        address = new ChunkAddress(lodLevel, x >> chunkShift, y >> chunkShift, z >> chunkShift);
        localX = (int)((x >> lodLevel) & _chunkMask);
        localY = (int)((y >> lodLevel) & _chunkMask);
        localZ = (int)((z >> lodLevel) & _chunkMask);
    }

    /// <summary>Adds or replaces a chunk at a chunk coordinate.</summary>
    public void SetChunk(long chunkX, long chunkY, long chunkZ, OctreeChunk chunk) =>
        SetChunk(new ChunkCoordinate(chunkX, chunkY, chunkZ), chunk);

    /// <summary>Adds or replaces a chunk at a chunk coordinate.</summary>
    public void SetChunk(ChunkCoordinate coordinate, OctreeChunk chunk)
        => SetChunk(new ChunkAddress(0, coordinate), chunk);

    /// <summary>Adds or replaces a base or LOD chunk and marks it dirty.</summary>
    public void SetChunk(ChunkAddress address, OctreeChunk chunk)
    {
        ValidateChunkAddress(address);
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        if (chunk.SideLength != ChunkSize || chunk.ChannelCount != ChannelCount)
            throw new ArgumentException("Chunk schema does not match the world entity.", nameof(chunk));
        _chunks.Set(address, chunk, chunk.SerializedLength, isDirty: true);
    }


    /// <summary>Adds or replaces an LOD chunk and marks it dirty.</summary>
    public void SetLodChunk(int lodLevel, long chunkX, long chunkY, long chunkZ, OctreeChunk chunk) =>
        SetChunk(new ChunkAddress(lodLevel, chunkX, chunkY, chunkZ), chunk);

    /// <summary>Gets a loaded chunk by chunk coordinate.</summary>
    public bool TryGetChunk(long chunkX, long chunkY, long chunkZ, out OctreeChunk? chunk) =>
        TryGetChunk(new ChunkCoordinate(chunkX, chunkY, chunkZ), out chunk);

    /// <summary>Gets a loaded chunk by chunk coordinate.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetChunk(ChunkCoordinate coordinate, out OctreeChunk? chunk) =>
        _chunks.TryGetValue(coordinate, out chunk);

    /// <summary>Gets a resident base or LOD chunk without performing storage I/O.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetChunk(ChunkAddress address, out OctreeChunk? chunk)
    {
        ValidateChunkAddress(address);
        return _chunks.TryGetValue(address, out chunk);
    }

    /// <summary>Flushes a dirty base-layer chunk when storage is configured, then unloads it.</summary>
    public bool RemoveChunk(long chunkX, long chunkY, long chunkZ) =>
        RemoveChunk(new ChunkCoordinate(chunkX, chunkY, chunkZ));

    /// <summary>Flushes a dirty base-layer chunk when storage is configured, then unloads it.</summary>
    public bool RemoveChunk(ChunkCoordinate coordinate) =>
        RemoveChunk(new ChunkAddress(0, coordinate));

    /// <summary>Flushes a dirty base or LOD chunk when storage is configured, then unloads it.</summary>
    public bool RemoveChunk(ChunkAddress address) => UnloadChunkCore(address);

    /// <summary>Equivalent to <see cref="RemoveChunk(ChunkAddress)"/>.</summary>
    public bool UnloadChunk(ChunkAddress address) => RemoveChunk(address);

    /// <summary>Flushes a dirty base-layer chunk when storage is configured, then unloads it.</summary>
    public bool UnloadChunk(ChunkCoordinate coordinate) => RemoveChunk(coordinate);

    /// <summary>Flushes a dirty base-layer chunk when storage is configured, then unloads it.</summary>
    public bool UnloadChunk(long chunkX, long chunkY, long chunkZ) =>
        RemoveChunk(chunkX, chunkY, chunkZ);

    /// <summary>Flushes every dirty chunk when storage is configured, then unloads all chunks.</summary>
    public void Clear()
    {
        if (StorageOptions is not null) SaveAllChunks();
        _chunks.Clear();
    }

    /// <summary>Reads a base sample, loading storage or clean zero data on demand when configured.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(int channel, long x, long y, long z, out uint value)
    {
        if ((uint)channel >= (uint)ChannelCount) ThrowChannelOutOfRange();
        long cx = x >> ChunkShift, cy = y >> ChunkShift, cz = z >> ChunkShift;
        if (!_chunks.TryGetBase(cx, cy, cz, out var chunk))
            return TryGetCold(channel, new ChunkCoordinate(cx, cy, cz), x, y, z, out value);
        value = ReadChunkVoxel(chunk!, channel, (int)(x & _chunkMask), (int)(y & _chunkMask), (int)(z & _chunkMask));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadChunkVoxel(OctreeChunk chunk, int channel, int localX, int localY, int localZ)
    {
        if (chunk.TryGetDirectChannelArray(channel) is { } arr)
        {
            if (arr.Length == OctreeCodec.HeaderSize + 1 &&
                (StorageKind)(arr[1] & 0x03) == StorageKind.Uniform)
            {
                byte b = arr[OctreeCodec.HeaderSize];
                if ((sbyte)b >= 0) return b;
            }
            return ReadChunkVoxelArraySlow(arr, ChunkShift, localX, localY, localZ);
        }
        var data = chunk.GetChannelSpanUnchecked(channel);
        var kind = OctreeCodec.GetStorageKindUnchecked(data);
        if (kind == StorageKind.Uniform && data.Length == OctreeCodec.HeaderSize + 1)
        {
            byte b = data[OctreeCodec.HeaderSize];
            if ((sbyte)b >= 0) return b;
        }
        return ReadChunkVoxelSlow(data, ChunkShift, kind, localX, localY, localZ);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadChunkVoxelArraySlow(byte[] data, int levels, int x, int y, int z) =>
        OctreeCodec.GetTrustedArray(data, levels, x, y, z);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ReadChunkVoxelSlow(ReadOnlySpan<byte> data, int levels, StorageKind kind, int x, int y, int z) =>
        OctreeCodec.GetTrusted(data, levels, kind, x, y, z);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetCold(int channel, ChunkCoordinate coordinate, long x, long y, long z, out uint value)
    {
        if (StorageOptions is not null &&
            TryGetOrLoadChunk(new ChunkAddress(0, coordinate), out var chunk))
        {
            value = ReadChunkVoxel(chunk!, channel, (int)(x & _chunkMask), (int)(y & _chunkMask), (int)(z & _chunkMask));
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Reads a base channel value and its stored leaf LOD level at global voxel coordinates.</summary>
    /// <remarks>Uses the same on-demand loading as the value-only getter. False means the chunk
    /// is unavailable and returns zero outputs. The leaf level is local to the selected channel;
    /// no merging across chunk boundaries is attempted.</remarks>
    public bool TryGet(int channel, long x, long y, long z, out uint value, out int lodLevel)
    {
        ValidateChannel(channel);
        ResolveCoordinates(x, y, z, out var coordinate, out var localX, out var localY, out var localZ);
        lodLevel = 0;
        if (_chunks.TryGetValue(coordinate, out var chunk) ||
            (StorageOptions is not null &&
             TryGetOrLoadChunk(new ChunkAddress(0, coordinate), out chunk)))
        {
            value = chunk!.GetChannel(channel).Get(localX, localY, localZ, out lodLevel);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Reads a base channel value and its stored leaf LOD level, throwing when the chunk is unavailable.</summary>
    /// <remarks>LOD zero is one voxel; LOD N is an aligned uniform cube with side 2^N.
    /// Dense channels return zero.</remarks>
    public uint Get(int channel, long x, long y, long z, out int lodLevel)
    {
        if (TryGet(channel, x, y, z, out var value, out lodLevel)) return value;
        throw new InvalidOperationException("The chunk containing the queried voxel is not loaded.");
    }

    /// <summary>Gets a base channel's stored leaf LOD level and returns its voxel value at global coordinates.</summary>
    public int GetLod(int channel, long x, long y, long z, out uint value)
    {
        value = Get(channel, x, y, z, out var lodLevel);
        return lodLevel;
    }

    /// <summary>Reads an LOD sample at global base-voxel coordinates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLod(int lodLevel, int channel, long x, long y, long z, out uint value)
    {
        ValidateChannel(channel);
        ResolveLodCoordinates(lodLevel, x, y, z, out var address,
            out var localX, out var localY, out var localZ);
        if (_chunks.TryGetValue(address, out var chunk) ||
            (StorageOptions is not null && TryGetOrLoadChunk(address, out chunk)))
        {
            value = chunk!.GetChannel(channel).Get(localX, localY, localZ);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Reads a channel at global voxel coordinates, throwing when its chunk is not loaded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Get(int channel, long x, long y, long z)
    {
        if (TryGet(channel, x, y, z, out var value)) return value;
        return ThrowChunkNotLoaded();
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint ThrowChunkNotLoaded() =>
        throw new InvalidOperationException("The chunk containing the queried voxel is not loaded.");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowChannelOutOfRange() =>
        throw new ArgumentOutOfRangeException("channel");

    /// <summary>Reads an LOD sample at global base-voxel coordinates.</summary>
    public uint GetLod(int lodLevel, int channel, long x, long y, long z)
    {
        if (TryGetLod(lodLevel, channel, x, y, z, out var value)) return value;
        throw new InvalidOperationException("The LOD chunk containing the queried voxel is not loaded.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateChannel(int channel)
    {
        if ((uint)channel >= (uint)ChannelCount) throw new ArgumentOutOfRangeException(nameof(channel));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateChunkAddress(ChunkAddress address) => ValidateLodLevel(address.LodLevel);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateLodLevel(int lodLevel)
    {
        if ((uint)lodLevel > (uint)MaxLodLevel)
            throw new ArgumentOutOfRangeException(nameof(lodLevel),
                $"LOD level must be in the range 0..{MaxLodLevel}.");
    }

    internal static int ValidateChunkSize(int chunkSize)
    {
        if (chunkSize <= 0 || (chunkSize & (chunkSize - 1)) != 0 || chunkSize > (1 << Octree.MaxLevels))
            throw new ArgumentOutOfRangeException(nameof(chunkSize),
                $"Chunk size must be a power of two in the range 1..{1 << Octree.MaxLevels}.");
        var shift = 0;
        while ((1 << shift) != chunkSize) shift++;
        return shift;
    }
}

/// <summary>A dictionary with a fast, 2-way set-associative lookup cache.</summary>
internal sealed class RecentChunkMap<TChunk> where TChunk : class
{
    private const int CacheSize = 64;
    private const int SetMask = CacheSize - 2; // 32 two-way sets (even indices 0, 2, ..., 62)

    private readonly Dictionary<ChunkAddress, TChunk> _items = new();
    private readonly Dictionary<ChunkCoordinate, TChunk> _baseItems = new();
    private readonly Dictionary<ChunkAddress, ResidencyState> _residency = new();
    private readonly ReadOnlyDictionary<ChunkCoordinate, TChunk> _readOnlyItems;
    private readonly ReadOnlyDictionary<ChunkAddress, TChunk> _readOnlyAllItems;
    private readonly CacheEntry[] _cache = new CacheEntry[CacheSize];
    // Zero-write-barrier L0 MRU slot index into _cache: skips 64-bit multiply hash on localized runs with 0 GC barriers (ALG-05).
    private int _lastSlot;
    private ulong _access;
    private long _estimatedBytes;

    internal RecentChunkMap(int recentCapacity)
    {
        _ = recentCapacity;
        _readOnlyItems = new ReadOnlyDictionary<ChunkCoordinate, TChunk>(_baseItems);
        _readOnlyAllItems = new ReadOnlyDictionary<ChunkAddress, TChunk>(_items);
    }

    internal int Count => _items.Count;
    internal int BaseCount => _baseItems.Count;
    internal long EstimatedBytes => _estimatedBytes;
    internal IReadOnlyDictionary<ChunkCoordinate, TChunk> Items => _readOnlyItems;
    internal IReadOnlyDictionary<ChunkAddress, TChunk> AllItems => _readOnlyAllItems;
    internal IEnumerable<KeyValuePair<ChunkAddress, TChunk>> Entries => _items;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetSetIndex(long x, long y, long z, int lodLevel)
    {
        ulong h = unchecked(
            (ulong)x * 0x9E3779B97F4A7C15UL ^
            (ulong)y * 0xBF58476D1CE4E5B9UL ^
            (ulong)z * 0x94D049BB133111EBUL ^
            ((ulong)(uint)lodLevel * 0x517CC1B727220A95UL));
        return (int)((h ^ (h >> 32)) & SetMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetBase(long x, long y, long z, out TChunk? value)
    {
        var cache = _cache;
#if NET10_0_OR_GREATER
        ref var last = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(cache);
        ref var mru = ref Unsafe.Add(ref last, (nuint)(uint)_lastSlot);
#else
        ref var mru = ref cache[_lastSlot];
#endif
        var mruVal = mru.Value;
        if (mruVal is not null && mru.LodLevel == 0 &&
            mru.Coordinate.X == x && mru.Coordinate.Y == y && mru.Coordinate.Z == z)
        {
            mru.State!.LastAccessSequence = ++_access;
            value = mruVal;
            return true;
        }
        return TryGetBaseL1(x, y, z, out value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetBaseL1(long x, long y, long z, out TChunk? value)
    {
        int set = GetSetIndex(x, y, z, 0);
        var cache = _cache;
#if NET10_0_OR_GREATER
        ref var c0 = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(cache);
        ref var e0 = ref Unsafe.Add(ref c0, (nuint)(uint)set);
#else
        ref var e0 = ref cache[set];
#endif
        if (e0.Value is not null && e0.LodLevel == 0 &&
            e0.Coordinate.X == x && e0.Coordinate.Y == y && e0.Coordinate.Z == z)
        {
            e0.State!.LastAccessSequence = ++_access;
            _lastSlot = set;
            value = e0.Value;
            return true;
        }
#if NET10_0_OR_GREATER
        ref var e1 = ref Unsafe.Add(ref c0, (nuint)(uint)(set + 1));
#else
        ref var e1 = ref cache[set + 1];
#endif
        if (e1.Value is not null && e1.LodLevel == 0 &&
            e1.Coordinate.X == x && e1.Coordinate.Y == y && e1.Coordinate.Z == z)
        {
            e1.State!.LastAccessSequence = ++_access;
            _lastSlot = set + 1;
            value = e1.Value;
            return true;
        }
        return TryGetValueMiss(new ChunkCoordinate(x, y, z), set, out value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetValue(ChunkCoordinate coordinate, out TChunk? value) =>
        TryGetBase(coordinate.X, coordinate.Y, coordinate.Z, out value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetValueMiss(ChunkCoordinate coordinate, int set, out TChunk? value)
    {
        if (_baseItems.TryGetValue(coordinate, out var found))
        {
            var address = new ChunkAddress(0, coordinate);
            var state = _residency[address];
            state.LastAccessSequence = ++_access;
            _lastSlot = InsertCache(set, address, found, state);
            value = found;
            return true;
        }
        value = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetValue(ChunkAddress address, out TChunk? value)
    {
        var cache = _cache;
        ref var mru = ref cache[_lastSlot];
        if (mru.Value is not null && mru.LodLevel == address.LodLevel && mru.Coordinate == address.Coordinate)
        {
            mru.State!.LastAccessSequence = ++_access;
            value = mru.Value;
            return true;
        }
        int set = GetSetIndex(address.X, address.Y, address.Z, address.LodLevel);
        ref var e0 = ref cache[set];
        if (e0.Value is not null && e0.LodLevel == address.LodLevel && e0.Coordinate == address.Coordinate)
        {
            e0.State!.LastAccessSequence = ++_access;
            _lastSlot = set;
            value = e0.Value;
            return true;
        }
        ref var e1 = ref cache[set + 1];
        if (e1.Value is not null && e1.LodLevel == address.LodLevel && e1.Coordinate == address.Coordinate)
        {
            e1.State!.LastAccessSequence = ++_access;
            _lastSlot = set + 1;
            value = e1.Value;
            return true;
        }
        return TryGetValueAddressMiss(address, set, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetValueAddressMiss(ChunkAddress address, int set, out TChunk? value)
    {
        if (_items.TryGetValue(address, out var found))
        {
            var state = _residency[address];
            state.LastAccessSequence = ++_access;
            _lastSlot = InsertCache(set, address, found, state);
            value = found;
            return true;
        }
        value = null;
        return false;
    }

    internal bool TryPeekValue(ChunkAddress address, out TChunk? value) =>
        _items.TryGetValue(address, out value);

    internal bool TryPeekEntry(ChunkAddress address, out TChunk? value, out bool isDirty)
    {
        if (_items.TryGetValue(address, out value))
        {
            isDirty = _residency[address].IsDirty;
            return true;
        }
        isDirty = false;
        return false;
    }

    internal void Set(ChunkAddress address, TChunk value, long estimatedBytes, bool isDirty,
        bool isImplicitEmpty = false)
    {
        if (estimatedBytes < 0) throw new ArgumentOutOfRangeException(nameof(estimatedBytes));
        var exists = _residency.TryGetValue(address, out var state);
        var nextEstimatedBytes = checked(_estimatedBytes - (state?.EstimatedBytes ?? 0) + estimatedBytes);
        _items[address] = value;
        if (address.LodLevel == 0) _baseItems[address.Coordinate] = value;
        if (!exists)
        {
            state = new ResidencyState();
            _residency.Add(address, state);
        }
        state!.EstimatedBytes = estimatedBytes;
        state.IsDirty = isDirty;
        state.IsImplicitEmpty = isImplicitEmpty;
        state.LastAccessSequence = ++_access;
        _estimatedBytes = nextEstimatedBytes;

        int set = GetSetIndex(address.X, address.Y, address.Z, address.LodLevel);
        _lastSlot = InsertCache(set, address, value, state);
    }

    internal bool Remove(ChunkAddress address)
    {
        if (!_items.Remove(address)) return false;
        if (address.LodLevel == 0) _baseItems.Remove(address.Coordinate);
        _estimatedBytes -= _residency[address].EstimatedBytes;
        _residency.Remove(address);

        int set = GetSetIndex(address.X, address.Y, address.Z, address.LodLevel);
        var cache = _cache;
        ref var e0 = ref cache[set];
        if (e0.Value is not null && e0.LodLevel == address.LodLevel && e0.Coordinate == address.Coordinate)
            e0 = default;
        else
        {
            ref var e1 = ref cache[set + 1];
            if (e1.Value is not null && e1.LodLevel == address.LodLevel && e1.Coordinate == address.Coordinate)
                e1 = default;
        }
        return true;
    }

    internal void Clear()
    {
        _items.Clear();
        _baseItems.Clear();
        _residency.Clear();
        Array.Clear(_cache, 0, _cache.Length);
        _lastSlot = 0;
        _access = 0;
        _estimatedBytes = 0;
    }

    internal bool TryGetResidencyInfo(ChunkAddress address, out ChunkResidencyInfo info)
    {
        if (_residency.TryGetValue(address, out var state))
        {
            info = new ChunkResidencyInfo(address, state.EstimatedBytes,
                state.LastAccessSequence, state.IsDirty, state.IsImplicitEmpty);
            return true;
        }
        info = default;
        return false;
    }

    internal List<EvictionCandidate> GetEvictionCandidates(ChunkAddress? excluded)
    {
        var candidates = new List<EvictionCandidate>(_residency.Count);
        foreach (var pair in _residency)
        {
            if (excluded.HasValue && pair.Key == excluded.Value) continue;
            candidates.Add(new EvictionCandidate(pair.Key, _items[pair.Key],
                pair.Value.IsDirty, pair.Value.LastAccessSequence));
        }
        candidates.Sort(static (left, right) => left.LastAccessSequence.CompareTo(right.LastAccessSequence));
        return candidates;
    }

    internal void MarkClean(ChunkAddress address, TChunk expected)
    {
        if (_items.TryGetValue(address, out var current) && ReferenceEquals(current, expected))
        {
            _residency[address].IsDirty = false;
            _residency[address].IsImplicitEmpty = false;
        }
    }

    internal void MarkAllDirty()
    {
        foreach (var state in _residency.Values)
            if (!state.IsImplicitEmpty) state.IsDirty = true;
    }

    private int InsertCache(int set, ChunkAddress address, TChunk value, ResidencyState state)
    {
        var cache = _cache;
        ref var e0 = ref cache[set];
        if (e0.Value is null || (e0.LodLevel == address.LodLevel && e0.Coordinate == address.Coordinate))
        {
            e0 = new CacheEntry(address, value, state);
            return set;
        }
        ref var e1 = ref cache[set + 1];
        if (e1.Value is null || (e1.LodLevel == address.LodLevel && e1.Coordinate == address.Coordinate))
        {
            e1 = new CacheEntry(address, value, state);
            return set + 1;
        }
        if (e0.State!.LastAccessSequence <= e1.State!.LastAccessSequence)
        {
            e0 = new CacheEntry(address, value, state);
            return set;
        }
        e1 = new CacheEntry(address, value, state);
        return set + 1;
    }

    private struct CacheEntry
    {
        internal CacheEntry(ChunkAddress address, TChunk value, ResidencyState state)
        {
            Coordinate = address.Coordinate;
            LodLevel = address.LodLevel;
            Value = value;
            State = state;
        }

        internal ChunkCoordinate Coordinate;
        internal int LodLevel;
        internal TChunk? Value;
        internal ResidencyState? State;
    }

    private sealed class ResidencyState
    {
        internal long EstimatedBytes;
        internal ulong LastAccessSequence;
        internal bool IsDirty;
        internal bool IsImplicitEmpty;
    }

    internal readonly struct EvictionCandidate
    {
        internal EvictionCandidate(ChunkAddress address, TChunk value,
            bool isDirty, ulong lastAccessSequence)
        {
            Address = address;
            Value = value;
            IsDirty = isDirty;
            LastAccessSequence = lastAccessSequence;
        }

        internal ChunkAddress Address { get; }
        internal TChunk Value { get; }
        internal bool IsDirty { get; }
        internal ulong LastAccessSequence { get; }
    }
}
