using System.Buffers;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

// Exclusively owned. Keys are shared across channels; validity bits distinguish an
// unwritten channel from an explicit zero. Only initialized keys are searched.
internal sealed class SparseVoxelEdits<T> : IDisposable where T : unmanaged
{
    private readonly int _capacity;
    private readonly int _wordsPerChannel;
    private readonly T[]?[] _values;
    private ushort[]? _shortKeys;
    private int[]? _wideKeys;
    private ulong[]? _present;
    private int _lastIndex = -1;

    internal SparseVoxelEdits(int levels, int channels, int capacity)
    {
        _capacity = capacity;
        _wordsPerChannel = (capacity + 63) / 64;
        _values = new T[channels][];
        try
        {
            if (levels <= 5) _shortKeys = ArrayPool<ushort>.Shared.Rent(capacity);
            else _wideKeys = ArrayPool<int>.Shared.Rent(capacity);
            var words = checked(channels * _wordsPerChannel);
            _present = ArrayPool<ulong>.Shared.Rent(words);
            _present.AsSpan(0, words).Clear();
        }
        catch { Dispose(); throw; }
    }

    internal int Count { get; private set; }
    internal int Key(int index) => _shortKeys is not null ? _shortKeys[index] : _wideKeys![index];
    internal bool HasChannel(int channel) => _values[channel] is not null;
    internal bool HasValue(int channel, int index) =>
        (_present![channel * _wordsPerChannel + (index >> 6)] & (1UL << (index & 63))) != 0;
    internal T Value(int channel, int index) => _values[channel]![index];

    internal byte[]? TryPatchTreeChannel(ReadOnlySpan<byte> source, int headerSize, int levels, int channel)
    {
        if (OctreeCodec.GetStorageKindUnchecked(source) != StorageKind.Tree ||
            levels < 3 || Count == 0 || Count > 256 || Count > OctreeCodec.GetVoxelCount(levels) / 32)
            return null;
        if (headerSize == OctreeCodec.HeaderSize && typeof(T) == typeof(uint))
            return OctreeCodec.TryPatchSparse(source, levels, (SparseVoxelEdits<uint>)(object)this, channel);
        return Unsafe.SizeOf<T>() switch
        {
            1 => GenericOctreeCodec<byte>.TryPatchTree(source, headerSize, levels, this, channel),
            2 => GenericOctreeCodec<ushort>.TryPatchTree(source, headerSize, levels, this, channel),
            4 => GenericOctreeCodec<uint>.TryPatchTree(source, headerSize, levels, this, channel),
            8 => GenericOctreeCodec<ulong>.TryPatchTree(source, headerSize, levels, this, channel),
            16 => GenericOctreeCodec<VoxelUInt128>.TryPatchTree(source, headerSize, levels, this, channel),
            _ => throw new NotSupportedException()
        };
    }

    internal byte[]? TryEncodeUniformChannel(ReadOnlySpan<byte> source, int headerSize, int levels, int channel)
    {
        // Keep sorting and stack usage bounded. Dense rebuilding handles small volumes
        // and larger overlays where most branches may need to be visited anyway.
        if (OctreeCodec.GetStorageKindUnchecked(source) != StorageKind.Uniform ||
            levels < 3 || Count > 64 || Count > OctreeCodec.GetVoxelCount(levels) / 64)
            return null;
        return Unsafe.SizeOf<T>() switch
        {
            1 => GenericOctreeCodec<byte>.BuildSparse(source, headerSize, levels, this, channel),
            2 => GenericOctreeCodec<ushort>.BuildSparse(source, headerSize, levels, this, channel),
            4 => GenericOctreeCodec<uint>.BuildSparse(source, headerSize, levels, this, channel),
            8 => GenericOctreeCodec<ulong>.BuildSparse(source, headerSize, levels, this, channel),
            16 => GenericOctreeCodec<VoxelUInt128>.BuildSparse(source, headerSize, levels, this, channel),
            _ => throw new NotSupportedException()
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Find(int key)
    {
        int last = _lastIndex;
        if ((uint)last < (uint)Count)
        {
            if (_shortKeys is not null ? _shortKeys[last] == (ushort)key : _wideKeys![last] == key)
                return last;
        }
        int found = _shortKeys is not null
            ? _shortKeys.AsSpan(0, Count).IndexOf((ushort)key)
            : _wideKeys.AsSpan(0, Count).IndexOf(key);
        if (found >= 0) _lastIndex = found;
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGet(int channel, int key, out T value)
    {
        var index = Find(key);
        if (index >= 0 && HasValue(channel, index))
        {
            value = Value(channel, index);
            return true;
        }
        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySet(int channel, int key, T value)
    {
        var index = Find(key);
        if (index < 0 && Count == _capacity) return false;
        // Rent before publishing a new key, so allocation failure cannot create an empty entry.
        var values = _values[channel] ??= ArrayPool<T>.Shared.Rent(_capacity);
        if (index < 0)
        {
            index = Count;
            if (_shortKeys is not null) _shortKeys[index] = (ushort)key;
            else _wideKeys![index] = key;
            Count++;
        }
        _lastIndex = index;
        values[index] = value;
        _present![channel * _wordsPerChannel + (index >> 6)] |= 1UL << (index & 63);
        return true;
    }

    internal int SelectChannelToMaterialize()
    {
        int channelCount = _values.Length;
        int wordsPerChannel = _wordsPerChannel;
        var present = _present!;
        int activeWords = (Count + 63) >> 6;
        Span<int> totals = channelCount <= 64 ? stackalloc int[channelCount] : new int[channelCount];
        Span<int> exclusives = channelCount <= 64 ? stackalloc int[channelCount] : new int[channelCount];

        // Word-wise bitwise POPCNT replaces O(channels^2 * Count) per-bit scans (ALG-13, SIMD-16).
        for (int w = 0; w < activeWords; w++)
        {
            ulong atLeastOne = 0;
            ulong atLeastTwo = 0;
            for (int c = 0; c < channelCount; c++)
            {
                if (_values[c] is null) continue;
                ulong bits = present[c * wordsPerChannel + w];
                atLeastTwo |= atLeastOne & bits;
                atLeastOne |= bits;
            }
            ulong uniqueMask = atLeastOne & ~atLeastTwo;
            for (int c = 0; c < channelCount; c++)
            {
                if (_values[c] is null) continue;
                ulong bits = present[c * wordsPerChannel + w];
                if (bits == 0) continue;
                totals[c] += VoxelHardwareTopology.PopCount(bits);
                exclusives[c] += VoxelHardwareTopology.PopCount(bits & uniqueMask);
            }
        }

        var bestChannel = -1;
        var bestExclusive = -1;
        var bestTotal = -1;
        for (var channel = 0; channel < channelCount; channel++)
        {
            if (_values[channel] is null) continue;
            int exclusive = exclusives[channel];
            int total = totals[channel];
            if (exclusive < bestExclusive || (exclusive == bestExclusive && total <= bestTotal)) continue;
            bestChannel = channel;
            bestExclusive = exclusive;
            bestTotal = total;
        }
        return bestChannel;
    }

    internal void RemoveChannel(int channel)
    {
        if (_values[channel] is not { } removed) return;
        var remainingChannels = 0;
        for (var other = 0; other < _values.Length; other++)
            if (other != channel && _values[other] is not null) remainingChannels++;

        if (remainingChannels == 0)
        {
            _present!.AsSpan(0, checked(_values.Length * _wordsPerChannel)).Clear();
            _values[channel] = null;
            Count = 0;
            _lastIndex = -1;
            ArrayPool<T>.Shared.Return(removed);
            return;
        }

        var wordCount = checked(_values.Length * _wordsPerChannel);
        var present = ArrayPool<ulong>.Shared.Rent(wordCount);
        present.AsSpan(0, wordCount).Clear();
        var write = 0;
        for (var read = 0; read < Count; read++)
        {
            var retained = false;
            for (var other = 0; other < _values.Length; other++)
            {
                if (other == channel || _values[other] is null || !HasValue(other, read)) continue;
                retained = true;
                break;
            }
            if (!retained) continue;

            if (_shortKeys is not null) _shortKeys[write] = _shortKeys[read];
            else _wideKeys![write] = _wideKeys[read];
            for (var other = 0; other < _values.Length; other++)
            {
                if (other == channel || _values[other] is null || !HasValue(other, read)) continue;
                _values[other]![write] = _values[other]![read];
                present[other * _wordsPerChannel + (write >> 6)] |= 1UL << (write & 63);
            }
            write++;
        }

        var previousPresent = _present!;
        _present = present;
        _values[channel] = null;
        Count = write;
        _lastIndex = -1;
        ArrayPool<ulong>.Shared.Return(previousPresent);
        ArrayPool<T>.Shared.Return(removed);
    }

    public void Dispose()
    {
        if (_shortKeys is not null) ArrayPool<ushort>.Shared.Return(_shortKeys);
        if (_wideKeys is not null) ArrayPool<int>.Shared.Return(_wideKeys);
        if (_present is not null) ArrayPool<ulong>.Shared.Return(_present);
        _shortKeys = null;
        _wideKeys = null;
        _present = null;
        for (var channel = 0; channel < _values.Length; channel++)
        {
            if (_values[channel] is { } values) ArrayPool<T>.Shared.Return(values);
            _values[channel] = null;
        }
        Count = 0;
        _lastIndex = -1;
    }
}
