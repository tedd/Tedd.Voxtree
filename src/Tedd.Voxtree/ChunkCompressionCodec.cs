using System.IO.Compression;

namespace Tedd.Voxtree;

internal static class ChunkCompressionCodec
{
    internal static byte[] Compress(ReadOnlySpan<byte> source, ChunkCompression compression,
        CompressionLevel level)
    {
        using var output = new MemoryStream();
        CompressToStream(source, output, compression, level);
        return output.ToArray();
    }

    internal static void CompressToStream(ReadOnlySpan<byte> source, Stream output, ChunkCompression compression,
        CompressionLevel level)
    {
        using var encoder = CreateEncoder(output, compression, level);
        encoder.Write(source);
    }

#if NET10_0_OR_GREATER
    internal static bool TryGetMaxOneShotCompressedLength(int inputLength, ChunkCompression compression, out int maxLength)
    {
        maxLength = 0;
#if NET11_0_OR_GREATER
        if (compression == ChunkCompression.Zstandard)
        {
            long max = ZstandardEncoder.GetMaxCompressedLength(inputLength);
            if (max <= int.MaxValue - 64)
            {
                maxLength = (int)max;
                return true;
            }
            return false;
        }
#endif
        if (compression == ChunkCompression.Brotli)
        {
            int max = BrotliEncoder.GetMaxCompressedLength(inputLength);
            if (max > 0)
            {
                maxLength = max;
                return true;
            }
        }
        return false;
    }

    internal static bool TryCompressOneShot(ReadOnlySpan<byte> source, Span<byte> destination,
        ChunkCompression compression, CompressionLevel level, out int bytesWritten)
    {
        bytesWritten = 0;
#if NET11_0_OR_GREATER
        if (compression == ChunkCompression.Zstandard)
        {
            int quality = level switch
            {
                CompressionLevel.NoCompression => ZstandardCompressionOptions.MinQuality,
                CompressionLevel.Fastest => 1,
                CompressionLevel.SmallestSize => 19,
                _ => ZstandardCompressionOptions.DefaultQuality
            };
            return ZstandardEncoder.TryCompress(source, destination, out bytesWritten,
                quality, ZstandardCompressionOptions.DefaultWindowLog2);
        }
#endif
        if (compression == ChunkCompression.Brotli)
        {
            int quality = level switch
            {
                CompressionLevel.NoCompression => 0,
                CompressionLevel.Fastest => 1,
                CompressionLevel.SmallestSize => 11,
                _ => 4
            };
            return BrotliEncoder.TryCompress(source, destination, out bytesWritten, quality, window: 22);
        }
        return false;
    }
#endif

    internal static ReadOnlyMemory<byte> Decompress(byte[] source, int offset, int length, int expectedLength,
        ChunkCompression compression)
    {
        if (compression == ChunkCompression.Direct)
        {
            if (length != expectedLength) throw new InvalidDataException("Direct chunk payload has an invalid length.");
            return source.AsMemory(offset, length);
        }

#if NET10_0_OR_GREATER
        var output = GC.AllocateUninitializedArray<byte>(expectedLength);
#if NET11_0_OR_GREATER
        if (compression == ChunkCompression.Zstandard)
        {
            if (!ZstandardDecoder.TryDecompress(source.AsSpan(offset, length), output, out int zstdWritten) ||
                zstdWritten != expectedLength)
                throw new InvalidDataException("Decompressed chunk length does not match its header.");
            return output;
        }
#endif
        if (compression == ChunkCompression.Brotli)
        {
            if (!BrotliDecoder.TryDecompress(source.AsSpan(offset, length), output, out int brotliWritten) ||
                brotliWritten != expectedLength)
                throw new InvalidDataException("Decompressed chunk length does not match its header.");
            return output;
        }
#else
        var output = new byte[expectedLength];
#endif
        using var input = new MemoryStream(source, offset, length, writable: false, publiclyVisible: true);
        using var decoder = CreateDecoder(input, compression);
        var written = 0;
        while (written < output.Length)
        {
            var read = decoder.Read(output, written, output.Length - written);
            if (read == 0) break;
            written += read;
        }
        if (written != output.Length || decoder.ReadByte() != -1)
            throw new InvalidDataException("Decompressed chunk length does not match its header.");
        return output;
    }

    private static Stream CreateEncoder(Stream output, ChunkCompression compression,
        CompressionLevel level)
    {
        switch (compression)
        {
            case ChunkCompression.Brotli:
                return new BrotliStream(output, level, leaveOpen: true);
            case ChunkCompression.Deflate:
                return new DeflateStream(output, level, leaveOpen: true);
            case ChunkCompression.GZip:
                return new GZipStream(output, level, leaveOpen: true);
#if NET6_0_OR_GREATER
            case ChunkCompression.ZLib:
                return new ZLibStream(output, level, leaveOpen: true);
#endif
#if NET11_0_OR_GREATER
            case ChunkCompression.Zstandard:
                return new ZstandardStream(output, level, leaveOpen: true);
#endif
            default:
                throw new PlatformNotSupportedException($"{compression} compression is unavailable on this target framework.");
        }
    }

    private static Stream CreateDecoder(Stream input, ChunkCompression compression)
    {
        switch (compression)
        {
            case ChunkCompression.Brotli:
                return new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true);
            case ChunkCompression.Deflate:
                return new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
            case ChunkCompression.GZip:
                return new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
#if NET6_0_OR_GREATER
            case ChunkCompression.ZLib:
                return new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
#endif
#if NET11_0_OR_GREATER
            case ChunkCompression.Zstandard:
                return new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: true);
#endif
            default:
                throw new PlatformNotSupportedException($"{compression} compression is unavailable on this target framework.");
        }
    }
}
