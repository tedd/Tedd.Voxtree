using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd.Voxtree;

internal static partial class Tree64Codec<T> where T : unmanaged
{
    // -------------------------------------------------------------------------
    // Pass 2: SIMD 3D Occupancy Bitmap + 64-voxel Bitwise Shell Erosion
    //         + Zero-Read Empty Brick Skip (Dense -> Tree64 Shell)
    // -------------------------------------------------------------------------

    internal static byte[] BuildFromDenseShellOwnedFast(
        ReadOnlySpan<T> source,
        int levels,
        DenseVoxelLayout layout,
        Tree64ShellConnectivity connectivity)
    {
        VoxelType<T>.Validate();
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), "Dense builds require levels in 0..9.");
        DenseVoxel.Validate(layout);
        ValidateShellConnectivity(connectivity);

        int expectedCount = 1 << (levels * 3);
        if (source.Length != expectedCount)
            throw new ArgumentException($"Expected {expectedCount} values for levels={levels}.", nameof(source));

        if (levels <= 1)
            return BuildFromDenseOwnedFast(source, levels, layout, 0);

        if (ShouldUseParallel(levels))
        {
            ExecuteDenseShellParallel(source, levels, layout, connectivity, Span<byte>.Empty, out _, out var owned, allocateOwned: true);
            return owned!;
        }

        int side = 1 << levels;
        int wordsPerRow = side <= 64 ? 1 : (side >> 6);
        int totalWords = side * side * wordsPerRow;

        ulong[]? rentedOcc = null;
        ulong[]? rentedShell = null;
        try
        {
            Span<ulong> occ = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords)).AsSpan(0, totalWords);

            if (!BuildOccupancyBitmap(source, levels, side, wordsPerRow, layout, occ))
                return BuildUniformOwned(default, levels);

            Span<ulong> shell = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords)).AsSpan(0, totalWords);

            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            var scratch = new TopDownScratch(InitialNodeCapacity(levels), Math.Max(64, InitialValueCapacity(levels) >> 2));
            try
            {
                var root = BuildShellRootFromMask(source, shell, levels, side, wordsPerRow, layout, ref scratch);
                return FinalizeOwned(ref scratch, levels, in root);
            }
            finally
            {
                scratch.Dispose();
            }
        }
        finally
        {
            if (rentedOcc is not null) ArrayPool<ulong>.Shared.Return(rentedOcc);
            if (rentedShell is not null) ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }

    internal static bool TryBuildFromDenseShellFast(
        ReadOnlySpan<T> source,
        int levels,
        Span<byte> destination,
        out int bytesWritten,
        DenseVoxelLayout layout,
        Tree64ShellConnectivity connectivity)
    {
        VoxelType<T>.Validate();
        if ((uint)levels > Octree.MaxLevels)
            throw new ArgumentOutOfRangeException(nameof(levels), "Dense builds require levels in 0..9.");
        DenseVoxel.Validate(layout);
        ValidateShellConnectivity(connectivity);

        int expectedCount = 1 << (levels * 3);
        if (source.Length != expectedCount)
            throw new ArgumentException($"Expected {expectedCount} values for levels={levels}.", nameof(source));
        if (MemoryMarshal.AsBytes(source).Overlaps(destination))
            throw new ArgumentException("Destination buffer must not overlap source values.", nameof(destination));

        if (levels <= 1)
            return TryBuildFromDense(source, levels, destination, out bytesWritten, layout, 0);

        if (ShouldUseParallel(levels))
            return ExecuteDenseShellParallel(source, levels, layout, connectivity, destination, out bytesWritten, out _, allocateOwned: false);

        int side = 1 << levels;
        int wordsPerRow = side <= 64 ? 1 : (side >> 6);
        int totalWords = side * side * wordsPerRow;

        ulong[]? rentedOcc = null;
        ulong[]? rentedShell = null;
        try
        {
            Span<ulong> occ = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (rentedOcc = ArrayPool<ulong>.Shared.Rent(totalWords)).AsSpan(0, totalWords);

            if (!BuildOccupancyBitmap(source, levels, side, wordsPerRow, layout, occ))
                return TryBuildUniform(default, levels, destination, out bytesWritten);

            Span<ulong> shell = totalWords <= 256
                ? stackalloc ulong[256].Slice(0, totalWords)
                : (rentedShell = ArrayPool<ulong>.Shared.Rent(totalWords)).AsSpan(0, totalWords);

            ErodeOccupancyToShell(occ, shell, side, wordsPerRow, connectivity);

            var scratch = new TopDownScratch(InitialNodeCapacity(levels), Math.Max(64, InitialValueCapacity(levels) >> 2));
            try
            {
                var root = BuildShellRootFromMask(source, shell, levels, side, wordsPerRow, layout, ref scratch);
                return FinalizeTry(ref scratch, levels, in root, destination, out bytesWritten);
            }
            finally
            {
                scratch.Dispose();
            }
        }
        finally
        {
            if (rentedOcc is not null) ArrayPool<ulong>.Shared.Return(rentedOcc);
            if (rentedShell is not null) ArrayPool<ulong>.Shared.Return(rentedShell);
        }
    }

    // -------------------------------------------------------------------------
    // Stage 1: SIMD 3D Occupancy Bitmap Packing (1 bit per voxel: 1 = non-zero)
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildOccupancyBitmap(
        ReadOnlySpan<T> source,
        int levels,
        int side,
        int wordsPerRow,
        DenseVoxelLayout layout,
        Span<ulong> occ)
    {
        if (layout == DenseVoxelLayout.Linear)
            return BuildOccupancyLinearXyz(source, side, occ);
        if (layout == DenseVoxelLayout.Morton)
            return BuildOccupancyMorton(source, side, wordsPerRow, occ);
        return BuildOccupancyStrided(source, side, wordsPerRow, new LinearStrides(layout, side), occ);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildOccupancyLinearXyz(ReadOnlySpan<T> source, int side, Span<ulong> occ)
    {
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        ref ulong occRef = ref MemoryMarshal.GetReference(occ);
        nuint wordCount = (nuint)(uint)occ.Length;
        ulong anySolid = 0UL;

#if NET10_0_OR_GREATER
        if (side >= 64 && Vector256.IsHardwareAccelerated)
        {
            if (Unsafe.SizeOf<T>() == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref srcRef);
                Vector256<uint> z = Vector256<uint>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 64)
                {
                    ulong zm =
                        (ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off), z).ExtractMostSignificantBits() |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 8), z).ExtractMostSignificantBits() << 8) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 16), z).ExtractMostSignificantBits() << 16) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 24), z).ExtractMostSignificantBits() << 24) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 32), z).ExtractMostSignificantBits() << 32) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 40), z).ExtractMostSignificantBits() << 40) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 48), z).ExtractMostSignificantBits() << 48) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 56), z).ExtractMostSignificantBits() << 56);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
            if (Unsafe.SizeOf<T>() == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref srcRef);
                Vector256<byte> z = Vector256<byte>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 64)
                {
                    ulong zm =
                        (ulong)Vector256.Equals(Vector256.LoadUnsafe(ref bRef, off), z).ExtractMostSignificantBits() |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref bRef, off + 32), z).ExtractMostSignificantBits() << 32);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
            if (Unsafe.SizeOf<T>() == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref srcRef);
                Vector256<ushort> z = Vector256<ushort>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 64)
                {
                    ulong zm =
                        (ulong)Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off), z).ExtractMostSignificantBits() |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off + 16), z).ExtractMostSignificantBits() << 16) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off + 32), z).ExtractMostSignificantBits() << 32) |
                        ((ulong)Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off + 48), z).ExtractMostSignificantBits() << 48);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
            if (Unsafe.SizeOf<T>() == 8)
            {
                ref ulong lRef = ref Unsafe.As<T, ulong>(ref srcRef);
                Vector256<ulong> z = Vector256<ulong>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 64)
                {
                    ulong zm = 0UL;
                    for (int k = 0; k < 16; k++)
                        zm |= (ulong)Vector256.Equals(Vector256.LoadUnsafe(ref lRef, off + (nuint)(k << 2)), z).ExtractMostSignificantBits() << (k << 2);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
        }
        else if (side == 32 && Vector256.IsHardwareAccelerated)
        {
            if (Unsafe.SizeOf<T>() == 4)
            {
                ref uint uRef = ref Unsafe.As<T, uint>(ref srcRef);
                Vector256<uint> z = Vector256<uint>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 32)
                {
                    uint zm =
                        Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off), z).ExtractMostSignificantBits() |
                        (Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 8), z).ExtractMostSignificantBits() << 8) |
                        (Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 16), z).ExtractMostSignificantBits() << 16) |
                        (Vector256.Equals(Vector256.LoadUnsafe(ref uRef, off + 24), z).ExtractMostSignificantBits() << 24);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
            if (Unsafe.SizeOf<T>() == 1)
            {
                ref byte bRef = ref Unsafe.As<T, byte>(ref srcRef);
                Vector256<byte> z = Vector256<byte>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 32)
                {
                    uint zm = Vector256.Equals(Vector256.LoadUnsafe(ref bRef, off), z).ExtractMostSignificantBits();
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
            if (Unsafe.SizeOf<T>() == 2)
            {
                ref ushort sRef = ref Unsafe.As<T, ushort>(ref srcRef);
                Vector256<ushort> z = Vector256<ushort>.Zero;
                nuint off = 0;
                for (nuint w = 0; w < wordCount; w++, off += 32)
                {
                    uint zm =
                        Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off), z).ExtractMostSignificantBits() |
                        (Vector256.Equals(Vector256.LoadUnsafe(ref sRef, off + 16), z).ExtractMostSignificantBits() << 16);
                    ulong bits = ~zm;
                    Unsafe.Add(ref occRef, w) = bits;
                    anySolid |= bits;
                }
                return anySolid != 0UL;
            }
        }
#endif

        // Scalar fallback for small sides (4, 8, 16), 16-byte structs, and netstandard2.1.
        int bitsPerWord = Math.Min(64, side);
        nuint srcOff = 0;
        for (nuint w = 0; w < wordCount; w++)
        {
            ulong bits = 0UL;
            for (int b = 0; b < bitsPerWord; b++)
            {
                if (!IsZero(in Unsafe.Add(ref srcRef, srcOff + (nuint)(uint)b)))
                    bits |= 1UL << b;
            }
            srcOff += (nuint)(uint)bitsPerWord;
            Unsafe.Add(ref occRef, w) = bits;
            anySolid |= bits;
        }
        return anySolid != 0UL;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static bool BuildOccupancyMorton(
        ReadOnlySpan<T> source,
        int side,
        int wordsPerRow,
        Span<ulong> occ)
    {
        occ.Clear();
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        ref ulong occRef = ref MemoryMarshal.GetReference(occ);
        var spread = OctreeCodec.Spread3;
        var t2m = Tree64LookupTables.Tree64ToMorton64;
        ulong anySolid = 0UL;
        int planeWords = side * wordsPerRow;

        for (int bx = 0; bx < side; bx += 4)
        {
            uint mx = spread[bx];
            for (int by = 0; by < side; by += 4)
            {
                uint mxy = mx | (spread[by] << 1);
                for (int bz = 0; bz < side; bz += 4)
                {
                    int mortonBase = (int)(mxy | (spread[bz] << 2));
                    ref T blockRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);

#if NET10_0_OR_GREATER
                    // Fast SIMD all-zero 4x4x4 brick skip!
                    if (Vector256.IsHardwareAccelerated)
                    {
                        if (Unsafe.SizeOf<T>() == 4)
                        {
                            ref uint uRef = ref Unsafe.As<T, uint>(ref blockRef);
                            Vector256<uint> orAll =
                                Vector256.LoadUnsafe(ref uRef, 0) | Vector256.LoadUnsafe(ref uRef, 8) |
                                Vector256.LoadUnsafe(ref uRef, 16) | Vector256.LoadUnsafe(ref uRef, 24) |
                                Vector256.LoadUnsafe(ref uRef, 32) | Vector256.LoadUnsafe(ref uRef, 40) |
                                Vector256.LoadUnsafe(ref uRef, 48) | Vector256.LoadUnsafe(ref uRef, 56);
                            if (orAll == Vector256<uint>.Zero) continue;
                        }
                        else if (Unsafe.SizeOf<T>() == 1)
                        {
                            ref byte bRef = ref Unsafe.As<T, byte>(ref blockRef);
                            Vector256<byte> orAll = Vector256.LoadUnsafe(ref bRef, 0) | Vector256.LoadUnsafe(ref bRef, 32);
                            if (orAll == Vector256<byte>.Zero) continue;
                        }
                        else if (Unsafe.SizeOf<T>() == 2)
                        {
                            ref ushort sRef = ref Unsafe.As<T, ushort>(ref blockRef);
                            Vector256<ushort> orAll =
                                Vector256.LoadUnsafe(ref sRef, 0) | Vector256.LoadUnsafe(ref sRef, 16) |
                                Vector256.LoadUnsafe(ref sRef, 32) | Vector256.LoadUnsafe(ref sRef, 48);
                            if (orAll == Vector256<ushort>.Zero) continue;
                        }
                    }
#endif

                    int wz = bz >> 6;
                    int bitShift = bz & 63;
                    int baseWord = bx * planeWords + by * wordsPerRow + wz;
                    int slot = 0;
                    for (int dx = 0; dx < 4; dx++)
                    {
                        int xWord = baseWord + dx * planeWords;
                        for (int dy = 0; dy < 4; dy++)
                        {
                            ulong nib = 0UL;
                            if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot]))) nib |= 1UL;
                            if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 1]))) nib |= 2UL;
                            if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 2]))) nib |= 4UL;
                            if (!IsZero(in Unsafe.Add(ref blockRef, (nuint)t2m[slot + 3]))) nib |= 8UL;
                            slot += 4;
                            if (nib != 0UL)
                            {
                                Unsafe.Add(ref occRef, (nuint)(uint)(xWord + dy * wordsPerRow)) |= nib << bitShift;
                                anySolid |= nib;
                            }
                        }
                    }
                }
            }
        }
        return anySolid != 0UL;
    }

    private static bool BuildOccupancyStrided(
        ReadOnlySpan<T> source,
        int side,
        int wordsPerRow,
        in LinearStrides strides,
        Span<ulong> occ)
    {
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        ref ulong occRef = ref MemoryMarshal.GetReference(occ);
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        int bitsPerWord = Math.Min(64, side);
        ulong anySolid = 0UL;
        nuint wordIdx = 0;

        for (int x = 0; x < side; x++)
        {
            int ox = x * sx;
            for (int y = 0; y < side; y++)
            {
                int oxy = ox + y * sy;
                for (int w = 0; w < wordsPerRow; w++)
                {
                    int ozBase = oxy + (w << 6) * sz;
                    ulong bits = 0UL;
                    for (int b = 0; b < bitsPerWord; b++)
                    {
                        if (!IsZero(in Unsafe.Add(ref srcRef, (nuint)(uint)(ozBase + b * sz))))
                            bits |= 1UL << b;
                    }
                    Unsafe.Add(ref occRef, wordIdx++) = bits;
                    anySolid |= bits;
                }
            }
        }
        return anySolid != 0UL;
    }

    // -------------------------------------------------------------------------
    // Stage 2: Vectorized 64-Voxel-Per-Op Bitwise 3D Shell Erosion
    // -------------------------------------------------------------------------

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal static void ErodeOccupancyToShell(
        ReadOnlySpan<ulong> occ,
        Span<ulong> shell,
        int side,
        int wordsPerRow,
        Tree64ShellConnectivity connectivity)
    {
        if (wordsPerRow == 1)
        {
            if (connectivity == Tree64ShellConnectivity.SixConnected)
                ErodeSixConnectedSingleWord(occ, shell, side);
            else
                ErodeTwentySixConnectedSingleWord(occ, shell, side);
        }
        else
        {
            if (connectivity == Tree64ShellConnectivity.SixConnected)
                ErodeSixConnectedMultiWord(occ, shell, side, wordsPerRow);
            else
                ErodeTwentySixConnectedMultiWord(occ, shell, side, wordsPerRow);
        }
    }

    private static void ErodeSixConnectedSingleWord(ReadOnlySpan<ulong> occ, Span<ulong> shell, int side)
    {
        // Outer X boundary planes (x = 0 and x = side - 1): all solid voxels are exposed.
        occ.Slice(0, side).CopyTo(shell.Slice(0, side));
        int lastPlane = (side - 1) * side;
        occ.Slice(lastPlane, side).CopyTo(shell.Slice(lastPlane, side));

        ref ulong occRef = ref MemoryMarshal.GetReference(occ);
        ref ulong shRef = ref MemoryMarshal.GetReference(shell);
        nuint uSide = (nuint)(uint)side;

        for (int x = 1; x < side - 1; x++)
        {
            nuint rowBase = (nuint)(uint)x * uSide;
            Unsafe.Add(ref shRef, rowBase) = Unsafe.Add(ref occRef, rowBase);
            Unsafe.Add(ref shRef, rowBase + uSide - 1) = Unsafe.Add(ref occRef, rowBase + uSide - 1);

            nuint y = 1;
            nuint yEnd = uSide - 1;
#if NET10_0_OR_GREATER
            if (Avx2.IsSupported && side >= 8)
            {
                nuint vecLimit = yEnd - 3;
                for (; y < vecLimit; y += 4)
                {
                    nuint r = rowBase + y;
                    Vector256<ulong> c = Vector256.LoadUnsafe(ref occRef, r);
                    Vector256<ulong> interior =
                        c &
                        Vector256.LoadUnsafe(ref occRef, r - uSide) &
                        Vector256.LoadUnsafe(ref occRef, r + uSide) &
                        Vector256.LoadUnsafe(ref occRef, r - 1) &
                        Vector256.LoadUnsafe(ref occRef, r + 1) &
                        Vector256.ShiftLeft(c, 1) &
                        Vector256.ShiftRightLogical(c, 1);
                    Avx2.AndNot(interior, c).StoreUnsafe(ref shRef, r);
                }
            }
#endif
            for (; y < yEnd; y++)
            {
                nuint r = rowBase + y;
                ulong c = Unsafe.Add(ref occRef, r);
                ulong interior =
                    c &
                    Unsafe.Add(ref occRef, r - uSide) &
                    Unsafe.Add(ref occRef, r + uSide) &
                    Unsafe.Add(ref occRef, r - 1) &
                    Unsafe.Add(ref occRef, r + 1) &
                    (c << 1) &
                    (c >> 1);
                Unsafe.Add(ref shRef, r) = c & ~interior;
            }
        }
    }

    private static void ErodeTwentySixConnectedSingleWord(ReadOnlySpan<ulong> occ, Span<ulong> shell, int side)
    {
        int total = occ.Length;
        ulong[]? rentedYz = null;
        try
        {
            Span<ulong> yz = total <= 256
                ? stackalloc ulong[256].Slice(0, total)
                : (rentedYz = ArrayPool<ulong>.Shared.Rent(total)).AsSpan(0, total);

            ref ulong occRef = ref MemoryMarshal.GetReference(occ);
            ref ulong zRef = ref MemoryMarshal.GetReference(shell); // Reuse shell as temporary zSolid!
            ref ulong yzRef = ref MemoryMarshal.GetReference(yz);
            nuint uTotal = (nuint)(uint)total;
            nuint uSide = (nuint)(uint)side;

            // Pass 2a: Z-erosion across all rows (unit-stride 1D vector sweep).
            nuint i = 0;
#if NET10_0_OR_GREATER
            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 4 <= uTotal; i += 4)
                {
                    Vector256<ulong> c = Vector256.LoadUnsafe(ref occRef, i);
                    (c & Vector256.ShiftLeft(c, 1) & Vector256.ShiftRightLogical(c, 1)).StoreUnsafe(ref zRef, i);
                }
            }
#endif
            for (; i < uTotal; i++)
            {
                ulong c = Unsafe.Add(ref occRef, i);
                Unsafe.Add(ref zRef, i) = c & (c << 1) & (c >> 1);
            }

            // Pass 2b: Y-erosion per X-plane (y=0 and y=side-1 set to 0 so boundary voxels remain exposed).
            for (int x = 0; x < side; x++)
            {
                nuint rowBase = (nuint)(uint)x * uSide;
                Unsafe.Add(ref yzRef, rowBase) = 0UL;
                Unsafe.Add(ref yzRef, rowBase + uSide - 1) = 0UL;

                nuint y = 1;
                nuint yEnd = uSide - 1;
#if NET10_0_OR_GREATER
                if (Vector256.IsHardwareAccelerated && side >= 8)
                {
                    nuint vecLimit = yEnd - 3;
                    for (; y < vecLimit; y += 4)
                    {
                        nuint r = rowBase + y;
                        (Vector256.LoadUnsafe(ref zRef, r - 1) &
                         Vector256.LoadUnsafe(ref zRef, r) &
                         Vector256.LoadUnsafe(ref zRef, r + 1)).StoreUnsafe(ref yzRef, r);
                    }
                }
#endif
                for (; y < yEnd; y++)
                {
                    nuint r = rowBase + y;
                    Unsafe.Add(ref yzRef, r) =
                        Unsafe.Add(ref zRef, r - 1) &
                        Unsafe.Add(ref zRef, r) &
                        Unsafe.Add(ref zRef, r + 1);
                }
            }

            // Pass 2c: X-erosion + invert across all interior rows in one flat 1D vector sweep!
            occ.Slice(0, side).CopyTo(shell.Slice(0, side));
            int lastPlane = (side - 1) * side;
            occ.Slice(lastPlane, side).CopyTo(shell.Slice(lastPlane, side));

            nuint rIdx = uSide;
            nuint rEnd = (nuint)(uint)lastPlane;
#if NET10_0_OR_GREATER
            if (Avx2.IsSupported)
            {
                for (; rIdx + 4 <= rEnd; rIdx += 4)
                {
                    Vector256<ulong> c = Vector256.LoadUnsafe(ref occRef, rIdx);
                    Vector256<ulong> interior =
                        Vector256.LoadUnsafe(ref yzRef, rIdx - uSide) &
                        Vector256.LoadUnsafe(ref yzRef, rIdx) &
                        Vector256.LoadUnsafe(ref yzRef, rIdx + uSide);
                    Avx2.AndNot(interior, c).StoreUnsafe(ref zRef, rIdx);
                }
            }
#endif
            for (; rIdx < rEnd; rIdx++)
            {
                ulong c = Unsafe.Add(ref occRef, rIdx);
                ulong interior =
                    Unsafe.Add(ref yzRef, rIdx - uSide) &
                    Unsafe.Add(ref yzRef, rIdx) &
                    Unsafe.Add(ref yzRef, rIdx + uSide);
                Unsafe.Add(ref zRef, rIdx) = c & ~interior;
            }
        }
        finally
        {
            if (rentedYz is not null) ArrayPool<ulong>.Shared.Return(rentedYz);
        }
    }

    private static void ErodeSixConnectedMultiWord(ReadOnlySpan<ulong> occ, Span<ulong> shell, int side, int wordsPerRow)
    {
        int planeWords = side * wordsPerRow;
        occ.Slice(0, planeWords).CopyTo(shell.Slice(0, planeWords));
        int lastPlane = (side - 1) * planeWords;
        occ.Slice(lastPlane, planeWords).CopyTo(shell.Slice(lastPlane, planeWords));

        ref ulong occRef = ref MemoryMarshal.GetReference(occ);
        ref ulong shRef = ref MemoryMarshal.GetReference(shell);
        nuint uWpr = (nuint)(uint)wordsPerRow;
        nuint uPlane = (nuint)(uint)planeWords;

        for (int x = 1; x < side - 1; x++)
        {
            nuint xBase = (nuint)(uint)x * uPlane;
            occ.Slice((int)xBase, wordsPerRow).CopyTo(shell.Slice((int)xBase, wordsPerRow));
            int lastRow = (int)xBase + (side - 1) * wordsPerRow;
            occ.Slice(lastRow, wordsPerRow).CopyTo(shell.Slice(lastRow, wordsPerRow));

            for (int y = 1; y < side - 1; y++)
            {
                nuint rowBase = xBase + (nuint)(uint)y * uWpr;
                for (int w = 0; w < wordsPerRow; w++)
                {
                    nuint r = rowBase + (nuint)(uint)w;
                    ulong c = Unsafe.Add(ref occRef, r);
                    ulong zMinus = (c << 1) | (w > 0 ? (Unsafe.Add(ref occRef, r - 1) >> 63) : 0UL);
                    ulong zPlus = (c >> 1) | (w + 1 < wordsPerRow ? (Unsafe.Add(ref occRef, r + 1) << 63) : 0UL);
                    ulong interior =
                        c &
                        Unsafe.Add(ref occRef, r - uPlane) &
                        Unsafe.Add(ref occRef, r + uPlane) &
                        Unsafe.Add(ref occRef, r - uWpr) &
                        Unsafe.Add(ref occRef, r + uWpr) &
                        zMinus & zPlus;
                    Unsafe.Add(ref shRef, r) = c & ~interior;
                }
            }
        }
    }

    private static void ErodeTwentySixConnectedMultiWord(ReadOnlySpan<ulong> occ, Span<ulong> shell, int side, int wordsPerRow)
    {
        int total = occ.Length;
        int planeWords = side * wordsPerRow;
        ulong[] rentedYz = ArrayPool<ulong>.Shared.Rent(total);
        try
        {
            Span<ulong> yz = rentedYz.AsSpan(0, total);
            ref ulong occRef = ref MemoryMarshal.GetReference(occ);
            ref ulong zRef = ref MemoryMarshal.GetReference(shell);
            ref ulong yzRef = ref MemoryMarshal.GetReference(yz);
            nuint uWpr = (nuint)(uint)wordsPerRow;
            nuint uPlane = (nuint)(uint)planeWords;

            // Pass 2a: Z-erosion with cross-word 1-bit carry.
            for (int row = 0; row < side * side; row++)
            {
                nuint rowBase = (nuint)(uint)row * uWpr;
                for (int w = 0; w < wordsPerRow; w++)
                {
                    nuint r = rowBase + (nuint)(uint)w;
                    ulong c = Unsafe.Add(ref occRef, r);
                    ulong zMinus = (c << 1) | (w > 0 ? (Unsafe.Add(ref occRef, r - 1) >> 63) : 0UL);
                    ulong zPlus = (c >> 1) | (w + 1 < wordsPerRow ? (Unsafe.Add(ref occRef, r + 1) << 63) : 0UL);
                    Unsafe.Add(ref zRef, r) = c & zMinus & zPlus;
                }
            }

            // Pass 2b: Y-erosion per X-plane.
            for (int x = 0; x < side; x++)
            {
                nuint xBase = (nuint)(uint)x * uPlane;
                yz.Slice((int)xBase, wordsPerRow).Clear();
                yz.Slice((int)xBase + (side - 1) * wordsPerRow, wordsPerRow).Clear();

                nuint rStart = xBase + uWpr;
                nuint rEnd = xBase + (nuint)(uint)(side - 1) * uWpr;
                nuint r = rStart;
#if NET10_0_OR_GREATER
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; r + 4 <= rEnd; r += 4)
                    {
                        (Vector256.LoadUnsafe(ref zRef, r - uWpr) &
                         Vector256.LoadUnsafe(ref zRef, r) &
                         Vector256.LoadUnsafe(ref zRef, r + uWpr)).StoreUnsafe(ref yzRef, r);
                    }
                }
#endif
                for (; r < rEnd; r++)
                {
                    Unsafe.Add(ref yzRef, r) =
                        Unsafe.Add(ref zRef, r - uWpr) &
                        Unsafe.Add(ref zRef, r) &
                        Unsafe.Add(ref zRef, r + uWpr);
                }
            }

            // Pass 2c: X-erosion + invert.
            occ.Slice(0, planeWords).CopyTo(shell.Slice(0, planeWords));
            int lastPlane = (side - 1) * planeWords;
            occ.Slice(lastPlane, planeWords).CopyTo(shell.Slice(lastPlane, planeWords));

            nuint idx = uPlane;
            nuint idxEnd = (nuint)(uint)lastPlane;
#if NET10_0_OR_GREATER
            if (Avx2.IsSupported)
            {
                for (; idx + 4 <= idxEnd; idx += 4)
                {
                    Vector256<ulong> c = Vector256.LoadUnsafe(ref occRef, idx);
                    Vector256<ulong> interior =
                        Vector256.LoadUnsafe(ref yzRef, idx - uPlane) &
                        Vector256.LoadUnsafe(ref yzRef, idx) &
                        Vector256.LoadUnsafe(ref yzRef, idx + uPlane);
                    Avx2.AndNot(interior, c).StoreUnsafe(ref zRef, idx);
                }
            }
#endif
            for (; idx < idxEnd; idx++)
            {
                ulong c = Unsafe.Add(ref occRef, idx);
                ulong interior =
                    Unsafe.Add(ref yzRef, idx - uPlane) &
                    Unsafe.Add(ref yzRef, idx) &
                    Unsafe.Add(ref yzRef, idx + uPlane);
                Unsafe.Add(ref zRef, idx) = c & ~interior;
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedYz);
        }
    }

    // -------------------------------------------------------------------------
    // Stage 3: Zero-Read Masked 4x4x4 Brick Extraction directly from shell[]
    // -------------------------------------------------------------------------

    private static SubtreeOutcome BuildShellRootFromMask(
        ReadOnlySpan<T> source,
        ReadOnlySpan<ulong> shell,
        int levels,
        int side,
        int wordsPerRow,
        DenseVoxelLayout layout,
        ref TopDownScratch scratch)
    {
        ref T srcRef = ref MemoryMarshal.GetReference(source);
        ref ulong shRef = ref MemoryMarshal.GetReference(shell);
        int rootShift = Tree64Codec.RootShift(levels);
        ulong rootMask = Tree64Codec.RootActiveMask(levels);

        if (layout == DenseVoxelLayout.Linear)
            return BuildShellLinearXyzNode(ref srcRef, ref shRef, 0, 0, 0, side, side * side, wordsPerRow, rootShift, rootMask, ref scratch);
        if (layout == DenseVoxelLayout.Morton)
            return BuildShellMortonNode(ref srcRef, ref shRef, 0, 0, 0, 0, side, wordsPerRow, rootShift, rootMask, ref scratch);

        var strides = new LinearStrides(layout, side);
        return BuildShellStridedNode(ref srcRef, ref shRef, 0, 0, 0, side, in strides, wordsPerRow, rootShift, rootMask, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ReadBrickMask4x4x4(ref ulong shRef, int bx, int by, int bz, int side, int wordsPerRow)
    {
        int wz = bz >> 6;
        int bitShift = bz & 63;
        nuint uWpr = (nuint)(uint)wordsPerRow;
        nuint uPlane = (nuint)(uint)(side * wordsPerRow);
        nuint rowBase = (nuint)(uint)(bx * side * wordsPerRow + by * wordsPerRow + wz);

        if (wordsPerRow == 1)
        {
            nuint px = rowBase;
            ulong p0 =
                ((Unsafe.Add(ref shRef, px) >> bitShift) & 0xFUL) |
                (((Unsafe.Add(ref shRef, px + 1) >> bitShift) & 0xFUL) << 4) |
                (((Unsafe.Add(ref shRef, px + 2) >> bitShift) & 0xFUL) << 8) |
                (((Unsafe.Add(ref shRef, px + 3) >> bitShift) & 0xFUL) << 12);
            px += uPlane;
            ulong p1 =
                ((Unsafe.Add(ref shRef, px) >> bitShift) & 0xFUL) |
                (((Unsafe.Add(ref shRef, px + 1) >> bitShift) & 0xFUL) << 4) |
                (((Unsafe.Add(ref shRef, px + 2) >> bitShift) & 0xFUL) << 8) |
                (((Unsafe.Add(ref shRef, px + 3) >> bitShift) & 0xFUL) << 12);
            px += uPlane;
            ulong p2 =
                ((Unsafe.Add(ref shRef, px) >> bitShift) & 0xFUL) |
                (((Unsafe.Add(ref shRef, px + 1) >> bitShift) & 0xFUL) << 4) |
                (((Unsafe.Add(ref shRef, px + 2) >> bitShift) & 0xFUL) << 8) |
                (((Unsafe.Add(ref shRef, px + 3) >> bitShift) & 0xFUL) << 12);
            px += uPlane;
            ulong p3 =
                ((Unsafe.Add(ref shRef, px) >> bitShift) & 0xFUL) |
                (((Unsafe.Add(ref shRef, px + 1) >> bitShift) & 0xFUL) << 4) |
                (((Unsafe.Add(ref shRef, px + 2) >> bitShift) & 0xFUL) << 8) |
                (((Unsafe.Add(ref shRef, px + 3) >> bitShift) & 0xFUL) << 12);
            return p0 | (p1 << 16) | (p2 << 32) | (p3 << 48);
        }

        ulong mask = 0UL;
        nuint p = rowBase;
        for (int dx = 0; dx < 4; dx++, p += uPlane)
        {
            ulong plane =
                ((Unsafe.Add(ref shRef, p) >> bitShift) & 0xFUL) |
                (((Unsafe.Add(ref shRef, p + uWpr) >> bitShift) & 0xFUL) << 4) |
                (((Unsafe.Add(ref shRef, p + uWpr * 2) >> bitShift) & 0xFUL) << 8) |
                (((Unsafe.Add(ref shRef, p + uWpr * 3) >> bitShift) & 0xFUL) << 12);
            mask |= plane << (dx << 4);
        }
        return mask;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildShellLinearXyzNode(
        ref T srcRef,
        ref ulong shRef,
        int bx, int by, int bz,
        int side, int planeStride, int wordsPerRow,
        int childShift, ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildShellLinearXyzLeaf4(ref srcRef, ref shRef, bx, by, bz, side, planeStride, wordsPerRow, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int step = 1 << childShift;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int nx = bx + cx * step;
                for (int cy = 0; cy < 4; cy++)
                {
                    int ny = by + cy * step;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        var outcome = nextShift == 0
                            ? BuildShellLinearXyzLeaf4(ref srcRef, ref shRef, nx, ny, bz + cz * step, side, planeStride, wordsPerRow, ref scratch)
                            : BuildShellLinearXyzNode(ref srcRef, ref shRef, nx, ny, bz + cz * step, side, planeStride, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                        if (outcome.Kind == SubtreeKind.Node)
                        {
                            subMask |= 1UL << b;
                            readyChildren[readyChildCount++] = outcome.Node;
                        }
                        else if (outcome.Kind == SubtreeKind.Uniform)
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = outcome.UniformValue;
                        }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int nx = bx + ((b >> 4) & 3) * step;
                int ny = by + ((b >> 2) & 3) * step;
                int nz = bz + (b & 3) * step;

                var outcome = nextShift == 0
                    ? BuildShellLinearXyzLeaf4(ref srcRef, ref shRef, nx, ny, nz, side, planeStride, wordsPerRow, ref scratch)
                    : BuildShellLinearXyzNode(ref srcRef, ref shRef, nx, ny, nz, side, planeStride, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome BuildShellLinearXyzLeaf4(
        ref T srcRef,
        ref ulong shRef,
        int bx, int by, int bz,
        int side, int planeStride, int wordsPerRow,
        ref TopDownScratch scratch)
    {
        ulong leafMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        int count = Tree64BitOps.PopCount(leafMask);
        ref T dstRef = ref scratch.ReserveValues(count, out uint fvIdx);
        nuint outIdx = 0;
        nuint rStride = (nuint)(uint)side;
        nuint pStride = (nuint)(uint)planeStride;
        nuint px = (nuint)(uint)(bx * planeStride + by * side + bz);

        for (int dx = 0; dx < 4; dx++, px += pStride)
        {
            uint pm = (uint)(leafMask >> (dx << 4)) & 0xFFFFu;
            if (pm == 0u) continue;
            nuint py = px;
            for (int dy = 0; dy < 4; dy++, py += rStride, pm >>= 4)
            {
                uint nib = pm & 0xFu;
                if (nib == 0u) continue;
                while (nib != 0u)
                {
                    int dz = Tree64BitOps.TrailingZeroCount(nib);
                    Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref srcRef, py + (nuint)(uint)dz);
                    nib &= nib - 1u;
                }
            }
        }

        if (leafMask == ulong.MaxValue)
        {
            T first = dstRef;
            bool allSame = true;
            for (nuint k = 1; k < 64; k++)
            {
                if (!AreEqual(in Unsafe.Add(ref dstRef, k), in first))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
            {
                scratch.ValueCount -= 64;
                return SubtreeOutcome.Uniform(first);
            }
        }

        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildShellMortonNode(
        ref T srcRef,
        ref ulong shRef,
        int mortonBase,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        int childShift, ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildShellMortonLeaf4(ref srcRef, ref shRef, mortonBase, bx, by, bz, side, wordsPerRow, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int step = 1 << childShift;
        int subVoxelShift = childShift * 3;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            var t2m = Tree64LookupTables.Tree64ToMorton64;
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int nx = bx + cx * step;
                for (int cy = 0; cy < 4; cy++)
                {
                    int ny = by + cy * step;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        int nz = bz + cz * step;
                        int childMorton = mortonBase + ((int)t2m[b] << subVoxelShift);
                        var outcome = nextShift == 0
                            ? BuildShellMortonLeaf4(ref srcRef, ref shRef, childMorton, nx, ny, nz, side, wordsPerRow, ref scratch)
                            : BuildShellMortonNode(ref srcRef, ref shRef, childMorton, nx, ny, nz, side, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                        if (outcome.Kind == SubtreeKind.Node)
                        {
                            subMask |= 1UL << b;
                            readyChildren[readyChildCount++] = outcome.Node;
                        }
                        else if (outcome.Kind == SubtreeKind.Uniform)
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = outcome.UniformValue;
                        }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            var oddMorton = Tree64LookupTables.OddRootMorton;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int nx = bx + ((b >> 4) & 3) * step;
                int ny = by + ((b >> 2) & 3) * step;
                int nz = bz + (b & 3) * step;
                int childMorton = mortonBase + ((int)oddMorton[i] << subVoxelShift);
                var outcome = nextShift == 0
                    ? BuildShellMortonLeaf4(ref srcRef, ref shRef, childMorton, nx, ny, nz, side, wordsPerRow, ref scratch)
                    : BuildShellMortonNode(ref srcRef, ref shRef, childMorton, nx, ny, nz, side, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SubtreeOutcome BuildShellMortonLeaf4(
        ref T srcRef,
        ref ulong shRef,
        int mortonBase,
        int bx, int by, int bz,
        int side, int wordsPerRow,
        ref TopDownScratch scratch)
    {
        ulong leafMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        int count = Tree64BitOps.PopCount(leafMask);
        ref T dstRef = ref scratch.ReserveValues(count, out uint fvIdx);
        ref T blockRef = ref Unsafe.Add(ref srcRef, (nuint)(uint)mortonBase);
        var t2m = Tree64LookupTables.Tree64ToMorton64;
        nuint outIdx = 0;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref blockRef, (nuint)t2m[b]);
            rem &= rem - 1UL;
        }

        if (leafMask == ulong.MaxValue)
        {
            T first = dstRef;
            bool allSame = true;
            for (nuint k = 1; k < 64; k++)
            {
                if (!AreEqual(in Unsafe.Add(ref dstRef, k), in first))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
            {
                scratch.ValueCount -= 64;
                return SubtreeOutcome.Uniform(first);
            }
        }

        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private static SubtreeOutcome BuildShellStridedNode(
        ref T srcRef,
        ref ulong shRef,
        int bx, int by, int bz,
        int side, in LinearStrides strides, int wordsPerRow,
        int childShift, ulong activeMask,
        ref TopDownScratch scratch)
    {
        if (childShift == 0)
            return BuildShellStridedLeaf4(ref srcRef, ref shRef, bx, by, bz, side, in strides, wordsPerRow, ref scratch);

        Span<Tree64Node> readyChildren = stackalloc Tree64Node[64];
        Span<T> leafValues = stackalloc T[64];
        int readyChildCount = 0;
        ulong subMask = 0UL;
        ulong leafMask = 0UL;
        int step = 1 << childShift;
        int nextShift = childShift - 2;

        if (activeMask == Tree64Codec.FullActiveMask)
        {
            int b = 0;
            for (int cx = 0; cx < 4; cx++)
            {
                int nx = bx + cx * step;
                for (int cy = 0; cy < 4; cy++)
                {
                    int ny = by + cy * step;
                    for (int cz = 0; cz < 4; cz++, b++)
                    {
                        int nz = bz + cz * step;
                        var outcome = nextShift == 0
                            ? BuildShellStridedLeaf4(ref srcRef, ref shRef, nx, ny, nz, side, in strides, wordsPerRow, ref scratch)
                            : BuildShellStridedNode(ref srcRef, ref shRef, nx, ny, nz, side, in strides, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                        if (outcome.Kind == SubtreeKind.Node)
                        {
                            subMask |= 1UL << b;
                            readyChildren[readyChildCount++] = outcome.Node;
                        }
                        else if (outcome.Kind == SubtreeKind.Uniform)
                        {
                            leafMask |= 1UL << b;
                            leafValues[b] = outcome.UniformValue;
                        }
                    }
                }
            }
        }
        else
        {
            var oddSlots = Tree64LookupTables.OddRootSlots;
            for (int i = 0; i < 8; i++)
            {
                int b = oddSlots[i];
                int nx = bx + ((b >> 4) & 3) * step;
                int ny = by + ((b >> 2) & 3) * step;
                int nz = bz + (b & 3) * step;
                var outcome = nextShift == 0
                    ? BuildShellStridedLeaf4(ref srcRef, ref shRef, nx, ny, nz, side, in strides, wordsPerRow, ref scratch)
                    : BuildShellStridedNode(ref srcRef, ref shRef, nx, ny, nz, side, in strides, wordsPerRow, nextShift, Tree64Codec.FullActiveMask, ref scratch);

                if (outcome.Kind == SubtreeKind.Node)
                {
                    subMask |= 1UL << b;
                    readyChildren[readyChildCount++] = outcome.Node;
                }
                else if (outcome.Kind == SubtreeKind.Uniform)
                {
                    leafMask |= 1UL << b;
                    leafValues[b] = outcome.UniformValue;
                }
            }
        }

        return FinalizeInternalNode(subMask, leafMask, activeMask, readyChildren.Slice(0, readyChildCount), leafValues, ref scratch);
    }

    private static SubtreeOutcome BuildShellStridedLeaf4(
        ref T srcRef,
        ref ulong shRef,
        int bx, int by, int bz,
        int side, in LinearStrides strides, int wordsPerRow,
        ref TopDownScratch scratch)
    {
        ulong leafMask = ReadBrickMask4x4x4(ref shRef, bx, by, bz, side, wordsPerRow);
        if (leafMask == 0UL)
            return SubtreeOutcome.Empty;

        int count = Tree64BitOps.PopCount(leafMask);
        ref T dstRef = ref scratch.ReserveValues(count, out uint fvIdx);
        int baseOff = strides.Index(bx, by, bz);
        int sx = strides.X, sy = strides.Y, sz = strides.Z;
        nuint outIdx = 0;
        ulong rem = leafMask;
        while (rem != 0UL)
        {
            int b = Tree64BitOps.TrailingZeroCount(rem);
            int dx = (b >> 4) & 3;
            int dy = (b >> 2) & 3;
            int dz = b & 3;
            Unsafe.Add(ref dstRef, outIdx++) = Unsafe.Add(ref srcRef, (nuint)(uint)(baseOff + dx * sx + dy * sy + dz * sz));
            rem &= rem - 1UL;
        }

        if (leafMask == ulong.MaxValue)
        {
            T first = dstRef;
            bool allSame = true;
            for (nuint k = 1; k < 64; k++)
            {
                if (!AreEqual(in Unsafe.Add(ref dstRef, k), in first))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame)
            {
                scratch.ValueCount -= 64;
                return SubtreeOutcome.Uniform(first);
            }
        }

        return SubtreeOutcome.FromNode(new Tree64Node(0UL, leafMask, 0u, fvIdx));
    }
}
