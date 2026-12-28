using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

/// <summary>Compression applied around an already encoded chunk packet.</summary>
public enum ChunkCompression : byte
{
    /// <summary>Store the octree packet directly.</summary>
    Direct = 0,
    /// <summary>Brotli compression.</summary>
    Brotli = 1,
    /// <summary>Raw Deflate compression.</summary>
    Deflate = 2,
    /// <summary>GZip compression.</summary>
    GZip = 3,
    /// <summary>ZLib compression.</summary>
    ZLib = 4,
    /// <summary>Zstandard compression; natively available on .NET 11 and later.</summary>
    Zstandard = 5
}

/// <summary>Configures disk persistence for an unbounded chunk world.</summary>
public sealed class ChunkStorageOptions
{
    private int _maximumSideChannelBytes = 64 * 1024 * 1024;

    /// <summary>Creates storage rooted at a filesystem directory.</summary>
    public ChunkStorageOptions(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("A storage directory is required.", nameof(directoryPath));
        DirectoryPath = Path.GetFullPath(directoryPath);
    }

    /// <summary>The absolute storage root.</summary>
    public string DirectoryPath { get; }
    /// <summary>The format used by subsequent saves. Files identify their own format when loaded.</summary>
    public ChunkCompression Compression { get; set; } = ChunkCompression.Zstandard;
    /// <summary>The compression tradeoff used by subsequent saves.</summary>
    public CompressionLevel CompressionLevel { get; set; } = CompressionLevel.Optimal;
    /// <summary>
    /// Maximum additional serialized bytes permitted for side-channel directories and payloads
    /// when a world saves or loads one chunk. Defaults to 64 MiB.
    /// </summary>
    public int MaximumSideChannelBytes
    {
        get => _maximumSideChannelBytes;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _maximumSideChannelBytes = value;
        }
    }

    /// <summary>Returns the sharded path for a chunk coordinate.</summary>
    public string GetChunkPath(ChunkCoordinate coordinate) =>
        ChunkFile.GetPath(this, new ChunkAddress(0, coordinate));

    /// <summary>Returns the sharded path for a base or LOD chunk address.</summary>
    public string GetChunkPath(ChunkAddress address) => ChunkFile.GetPath(this, address);

    /// <summary>Returns the sharded path for a coordinate in an LOD layer.</summary>
    public string GetChunkPath(int lodLevel, ChunkCoordinate coordinate) =>
        GetChunkPath(new ChunkAddress(lodLevel, coordinate));

    /// <summary>Reports whether the current target framework natively supports a format.</summary>
    public static bool IsCompressionSupported(ChunkCompression compression) => compression switch
    {
        ChunkCompression.Direct or ChunkCompression.Brotli or ChunkCompression.Deflate or
            ChunkCompression.GZip => true,
#if NET6_0_OR_GREATER
        ChunkCompression.ZLib => true,
#else
        ChunkCompression.ZLib => false,
#endif
#if NET11_0_OR_GREATER
        ChunkCompression.Zstandard => true,
#else
        ChunkCompression.Zstandard => false,
#endif
        _ => false
    };
}

/// <summary>Residency and replacement metadata for one loaded chunk.</summary>
public readonly struct ChunkResidencyInfo
{
    internal ChunkResidencyInfo(ChunkAddress address, long estimatedBytes,
        ulong lastAccessSequence, bool isDirty, bool isImplicitEmpty)
    {
        Address = address;
        EstimatedBytes = estimatedBytes;
        LastAccessSequence = lastAccessSequence;
        IsDirty = isDirty;
        IsImplicitEmpty = isImplicitEmpty;
    }

    /// <summary>The complete base or LOD address.</summary>
    public ChunkAddress Address { get; }
    /// <summary>The chunk coordinate.</summary>
    public ChunkCoordinate Coordinate => Address.Coordinate;
    /// <summary>The zero-based LOD level.</summary>
    public int LodLevel => Address.LodLevel;
    /// <summary>The encoded packet bytes attributed to this resident chunk.</summary>
    public long EstimatedBytes { get; }
    /// <summary>A world-local monotonic timestamp; larger values were used more recently.</summary>
    public ulong LastAccessSequence { get; }
    /// <summary>Whether the resident snapshot has changed since it was loaded or saved.</summary>
    public bool IsDirty { get; }
    /// <summary>Whether this is a clean zero chunk materialized for absent storage.</summary>
    public bool IsImplicitEmpty { get; }
}

internal static class ChunkFile
{
    private const int LegacyHeaderSize = 44;
    private const int HeaderSize = 48;
    private const byte LegacyVersion = 1;
    private const byte Version = 2;
    private static readonly uint[] Crc32Table = CreateCrc32Table();
#if NET10_0_OR_GREATER
    private static readonly uint s_tempSalt = (uint)Environment.ProcessId ^ (uint)Environment.TickCount;
    private static long s_tempCounter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountInt64Chars(long value)
    {
        if (value == 0) return 1;
        int len = value < 0 ? 1 : 0;
        ulong v = value < 0 ? unchecked((ulong)(-value)) : (ulong)value;
        while (v >= 10) { v /= 10; len++; }
        return len + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char HexDigit(int nibble) => (char)(nibble < 10 ? ('0' + nibble) : ('a' + nibble - 10));
#endif

    internal static string GetPath(ChunkStorageOptions options, ChunkAddress address)
    {
#if NET10_0_OR_GREATER
        var dir = options.DirectoryPath;
        int dirLen = dir.Length;
        bool hasTrailingSep = dirLen > 0 && (dir[dirLen - 1] == Path.DirectorySeparatorChar || dir[dirLen - 1] == Path.AltDirectorySeparatorChar);
        int lod = address.LodLevel;
        int lodLen = lod == 0 ? 0 : (4 + CountInt64Chars(lod) + 1); // "lod-" + lod + sep
        var c = address.Coordinate;
        int xLen = CountInt64Chars(c.X);
        int yLen = CountInt64Chars(c.Y);
        int zLen = CountInt64Chars(c.Z);
        // <dir>[sep][lod-<lod><sep>]<xx><sep><zz><sep><X>_<Y>_<Z>.vxc
        int totalLen = dirLen + (hasTrailingSep ? 0 : 1) + lodLen + 2 + 1 + 2 + 1 + xLen + 1 + yLen + 1 + zLen + 4;
        return string.Create(totalLen, (dir, hasTrailingSep, lod, c.X, c.Y, c.Z), static (dst, st) =>
        {
            char sep = Path.DirectorySeparatorChar;
            int pos = 0;
            st.dir.AsSpan().CopyTo(dst);
            pos += st.dir.Length;
            if (!st.hasTrailingSep) dst[pos++] = sep;
            if (st.lod != 0)
            {
                "lod-".AsSpan().CopyTo(dst[pos..]);
                pos += 4;
                st.lod.TryFormat(dst[pos..], out int lw, default, CultureInfo.InvariantCulture);
                pos += lw;
                dst[pos++] = sep;
            }
            byte xb = unchecked((byte)st.X);
            dst[pos++] = HexDigit(xb >> 4);
            dst[pos++] = HexDigit(xb & 0xF);
            dst[pos++] = sep;
            byte zb = unchecked((byte)st.Z);
            dst[pos++] = HexDigit(zb >> 4);
            dst[pos++] = HexDigit(zb & 0xF);
            dst[pos++] = sep;
            st.X.TryFormat(dst[pos..], out int xw, default, CultureInfo.InvariantCulture);
            pos += xw;
            dst[pos++] = '_';
            st.Y.TryFormat(dst[pos..], out int yw, default, CultureInfo.InvariantCulture);
            pos += yw;
            dst[pos++] = '_';
            st.Z.TryFormat(dst[pos..], out int zw, default, CultureInfo.InvariantCulture);
            pos += zw;
            ".vxc".AsSpan().CopyTo(dst[pos..]);
        });
#else
        var coordinate = address.Coordinate;
        var xShard = ((byte)coordinate.X).ToString("x2", CultureInfo.InvariantCulture);
        var zShard = ((byte)coordinate.Z).ToString("x2", CultureInfo.InvariantCulture);
        var name = string.Concat(
            coordinate.X.ToString(CultureInfo.InvariantCulture), "_",
            coordinate.Y.ToString(CultureInfo.InvariantCulture), "_",
            coordinate.Z.ToString(CultureInfo.InvariantCulture), ".vxc");
        var layerDirectory = address.LodLevel == 0
            ? options.DirectoryPath
            : Path.Combine(options.DirectoryPath,
                "lod-" + address.LodLevel.ToString(CultureInfo.InvariantCulture));
        return Path.Combine(layerDirectory, xShard, zShard, name);
#endif
    }

    internal static void Save(ChunkStorageOptions options, ChunkAddress address,
        ReadOnlySpan<byte> packet)
    {
        var compression = options.Compression;
        ValidateCompression(compression, storedValue: false);
        var coordinate = address.Coordinate;
        var path = GetPath(options, address);
        uint crc = ComputeCrc32(packet);

        if (compression == ChunkCompression.Direct)
        {
            int totalLength = checked(HeaderSize + packet.Length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLength);
            try
            {
                WriteHeader(rented.AsSpan(0, HeaderSize), compression, packet.Length, packet.Length, coordinate, crc, address.LodLevel);
                packet.CopyTo(rented.AsSpan(HeaderSize, packet.Length));
                WriteAtomically(path, rented, totalLength);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

#if NET10_0_OR_GREATER
        // Zero-stream single-buffer pooled compression for Zstandard (.NET 11+) and Brotli (.NET 10+) (MEM-03).
        if (ChunkCompressionCodec.TryGetMaxOneShotCompressedLength(packet.Length, compression, out int maxPayload))
        {
            int capacity = checked(HeaderSize + maxPayload);
            byte[] rented = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                if (ChunkCompressionCodec.TryCompressOneShot(packet, rented.AsSpan(HeaderSize, maxPayload),
                        compression, options.CompressionLevel, out int payloadLen))
                {
                    WriteHeader(rented.AsSpan(0, HeaderSize), compression, packet.Length, payloadLen, coordinate, crc, address.LodLevel);
                    WriteAtomically(path, rented, HeaderSize + payloadLen);
                    return;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
#endif

        // Compress straight into a single buffer leaving HeaderSize bytes at the front (MEM-03).
        using var output = new MemoryStream(Math.Min(checked(HeaderSize + packet.Length), 65536));
        output.SetLength(HeaderSize);
        output.Position = HeaderSize;
        ChunkCompressionCodec.CompressToStream(packet, output, compression, options.CompressionLevel);
        int total = checked((int)output.Length);
        int payloadLength = total - HeaderSize;
        byte[] buffer = output.GetBuffer();
        WriteHeader(buffer.AsSpan(0, HeaderSize), compression, packet.Length, payloadLength, coordinate, crc, address.LodLevel);
        WriteAtomically(path, buffer, total);
    }

    private static void WriteHeader(Span<byte> header, ChunkCompression compression,
        int packetLength, int payloadLength, ChunkCoordinate coordinate, uint crc, int lodLevel)
    {
        header[0] = (byte)'T'; header[1] = (byte)'V'; header[2] = (byte)'C'; header[3] = (byte)'F';
        header[4] = Version; header[5] = (byte)compression;
        header[6] = 0; header[7] = HeaderSize;
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], packetLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], payloadLength);
        BinaryPrimitives.WriteInt64LittleEndian(header[16..], coordinate.X);
        BinaryPrimitives.WriteInt64LittleEndian(header[24..], coordinate.Y);
        BinaryPrimitives.WriteInt64LittleEndian(header[32..], coordinate.Z);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], crc);
        BinaryPrimitives.WriteInt32LittleEndian(header[44..], lodLevel);
    }

    internal static ReadOnlyMemory<byte> Load(ChunkStorageOptions options, ChunkAddress address, int maximumPacketLength)
    {
        var coordinate = address.Coordinate;
        var path = GetPath(options, address);
        var file = File.ReadAllBytes(path);
        if (file.Length < LegacyHeaderSize || file[0] != 'T' || file[1] != 'V' ||
            file[2] != 'C' || file[3] != 'F')
            throw new InvalidDataException("Invalid chunk-file header.");

        int headerSize;
        if (file[4] == LegacyVersion && address.LodLevel == 0 &&
            file[6] == 0 && file[7] == LegacyHeaderSize)
            headerSize = LegacyHeaderSize;
        else if (file[4] == Version && file.Length >= HeaderSize &&
                 file[6] == 0 && file[7] == HeaderSize)
            headerSize = HeaderSize;
        else
            throw new InvalidDataException("Invalid chunk-file header.");

        var compression = (ChunkCompression)file[5];
        ValidateCompression(compression, storedValue: true);
        var packetLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(8));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(12));
        if (packetLength <= 0 || packetLength > maximumPacketLength || payloadLength < 0 ||
            payloadLength != file.Length - headerSize)
            throw new InvalidDataException("Invalid chunk-file lengths.");
        if (BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(16)) != coordinate.X ||
            BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(24)) != coordinate.Y ||
            BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32)) != coordinate.Z)
            throw new InvalidDataException("Chunk-file coordinates do not match its path.");
        if (headerSize == HeaderSize &&
            BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(44)) != address.LodLevel)
            throw new InvalidDataException("Chunk-file LOD level does not match its path.");

        var packet = ChunkCompressionCodec.Decompress(file, headerSize, payloadLength,
            packetLength, compression);
        if (ComputeCrc32(packet.Span) != BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(40)))
            throw new InvalidDataException("Chunk-file checksum mismatch.");
        return packet;
    }

    private static void ValidateCompression(ChunkCompression compression, bool storedValue)
    {
        if (!Enum.IsDefined(typeof(ChunkCompression), compression))
        {
            if (storedValue) throw new InvalidDataException("Unknown chunk compression format.");
            throw new ArgumentOutOfRangeException(nameof(compression));
        }
        if (!ChunkStorageOptions.IsCompressionSupported(compression))
            throw new PlatformNotSupportedException($"{compression} compression is unavailable on this target framework.");
    }

    private static void WriteAtomically(string path, byte[] data, int length)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
            Directory.CreateDirectory(directory);
#if NET10_0_OR_GREATER
        ulong id = (ulong)Interlocked.Increment(ref s_tempCounter);
        uint salt = s_tempSalt;
        var temporary = string.Create(path.Length + 1 + 8 + 16 + 4, (path, salt, id), static (dst, st) =>
        {
            st.path.AsSpan().CopyTo(dst);
            int p = st.path.Length;
            dst[p++] = '.';
            st.salt.TryFormat(dst[p..], out _, "x8", CultureInfo.InvariantCulture);
            p += 8;
            st.id.TryFormat(dst[p..], out _, "x16", CultureInfo.InvariantCulture);
            p += 16;
            ".tmp".AsSpan().CopyTo(dst[p..]);
        });
#else
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
#endif
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                stream.Write(data, 0, length);
                stream.Flush();
            }
#if NET10_0_OR_GREATER
            File.Move(temporary, path, overwrite: true);
#else
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
#endif
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
#if NET10_0_OR_GREATER
        if (Pclmulqdq.IsSupported && Sse41.IsSupported && BitConverter.IsLittleEndian && data.Length >= 64)
        {
            ref byte src = ref MemoryMarshal.GetReference(data);
            nuint len = (nuint)data.Length;
            nuint offset = 0;

            // 4-lane PCLMULQDQ folding for bit-reflected IEEE 802.3 CRC-32 (0xedb88320, SIMD-17).
            Vector128<ulong> x0 = Vector128.LoadUnsafe(ref src, 0).AsUInt64() ^ Vector128.CreateScalar((ulong)crc);
            Vector128<ulong> x1 = Vector128.LoadUnsafe(ref src, 16).AsUInt64();
            Vector128<ulong> x2 = Vector128.LoadUnsafe(ref src, 32).AsUInt64();
            Vector128<ulong> x3 = Vector128.LoadUnsafe(ref src, 48).AsUInt64();
            offset = 64;

            if (len - offset >= 64)
            {
                // k1 = x^(512+64) mod P, k2 = x^512 mod P (bit-reflected, shifted left 1)
                Vector128<ulong> k1k2 = Vector128.Create(0x154442BD4UL, 0x1C6E41596UL);
                do
                {
                    Vector128<ulong> d0 = Vector128.LoadUnsafe(ref src, offset).AsUInt64();
                    Vector128<ulong> d1 = Vector128.LoadUnsafe(ref src, offset + 16).AsUInt64();
                    Vector128<ulong> d2 = Vector128.LoadUnsafe(ref src, offset + 32).AsUInt64();
                    Vector128<ulong> d3 = Vector128.LoadUnsafe(ref src, offset + 48).AsUInt64();
                    x0 = Pclmulqdq.CarrylessMultiply(x0, k1k2, 0x00) ^ Pclmulqdq.CarrylessMultiply(x0, k1k2, 0x11) ^ d0;
                    x1 = Pclmulqdq.CarrylessMultiply(x1, k1k2, 0x00) ^ Pclmulqdq.CarrylessMultiply(x1, k1k2, 0x11) ^ d1;
                    x2 = Pclmulqdq.CarrylessMultiply(x2, k1k2, 0x00) ^ Pclmulqdq.CarrylessMultiply(x2, k1k2, 0x11) ^ d2;
                    x3 = Pclmulqdq.CarrylessMultiply(x3, k1k2, 0x00) ^ Pclmulqdq.CarrylessMultiply(x3, k1k2, 0x11) ^ d3;
                    offset += 64;
                } while (len - offset >= 64);
            }

            // Fold 4x128 -> 1x128 using k3 = x^(128+64) mod P, k4 = x^128 mod P.
            Vector128<ulong> k3k4 = Vector128.Create(0x1751997D0UL, 0x0CCAA009EUL);
            x1 ^= Pclmulqdq.CarrylessMultiply(x0, k3k4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x0, k3k4, 0x11);
            x2 ^= Pclmulqdq.CarrylessMultiply(x1, k3k4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x1, k3k4, 0x11);
            x3 ^= Pclmulqdq.CarrylessMultiply(x2, k3k4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x2, k3k4, 0x11);

            while (len - offset >= 16)
            {
                Vector128<ulong> d = Vector128.LoadUnsafe(ref src, offset).AsUInt64();
                x3 = Pclmulqdq.CarrylessMultiply(x3, k3k4, 0x00) ^ Pclmulqdq.CarrylessMultiply(x3, k3k4, 0x11) ^ d;
                offset += 16;
            }

            // Fold 128 -> 64 -> 32 via Barrett reduction.
            Vector128<ulong> mask32 = Vector128.Create(0xFFFFFFFFUL, 0UL);
            Vector128<ulong> r = Pclmulqdq.CarrylessMultiply(x3, k3k4, 0x10) ^ Sse2.ShiftRightLogical128BitLane(x3, 8);
            Vector128<ulong> k5 = Vector128.Create(0x163CD6124UL, 0UL);
            r = Pclmulqdq.CarrylessMultiply(r & mask32, k5, 0x00) ^ Sse2.ShiftRightLogical128BitLane(r, 4);

            Vector128<ulong> barrett = Vector128.Create(0x1F7011641UL, 0x1DB710641UL);
            Vector128<ulong> t1 = Pclmulqdq.CarrylessMultiply(r & mask32, barrett, 0x00);
            Vector128<ulong> t2 = Pclmulqdq.CarrylessMultiply(t1 & mask32, barrett, 0x10);
            crc = (r ^ t2).AsUInt32().GetElement(1);
            data = data[(int)offset..];
        }
#endif
        // Each table accounts for one byte and the zero bytes that follow it.
        // Eight independent lookups replace eight dependent checksum updates.
        var tables = Crc32Table;
        while (data.Length >= 8)
        {
            var low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            var high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = tables[7 * 256 + (byte)low] ^ tables[6 * 256 + (byte)(low >> 8)] ^
                  tables[5 * 256 + (byte)(low >> 16)] ^ tables[4 * 256 + (byte)(low >> 24)] ^
                  tables[3 * 256 + (byte)high] ^ tables[2 * 256 + (byte)(high >> 8)] ^
                  tables[256 + (byte)(high >> 16)] ^ tables[(byte)(high >> 24)];
            data = data[8..];
        }
        foreach (var value in data) crc = (crc >> 8) ^ tables[(byte)(crc ^ value)];
        return ~crc;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[8 * 256];
        for (uint index = 0; index < 256; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ (0xedb88320u & (uint)-(int)(value & 1));
            table[index] = value;
        }
        for (var index = 256; index < table.Length; index++)
        {
            var previous = table[index - 256];
            table[index] = (previous >> 8) ^ table[(byte)previous];
        }
        return table;
    }
}
