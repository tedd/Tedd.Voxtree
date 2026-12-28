using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Tedd.Voxtree;

internal static class OctreeThrowHelper
{
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ThrowUnbuilt() =>
        throw new InvalidOperationException("The octree has not been built.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ThrowInvalidView() =>
        throw new InvalidOperationException("The octree view is not initialized.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ThrowCoordinate(string parameterName, int value) =>
        throw new ArgumentOutOfRangeException(parameterName, value, "Coordinate is outside the octree.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ThrowInvalidCoordinate(int x, int y, int z, int sideLength)
    {
        if ((uint)x >= (uint)sideLength) ThrowCoordinate(nameof(x), x);
        if ((uint)y >= (uint)sideLength) ThrowCoordinate(nameof(y), y);
        ThrowCoordinate(nameof(z), z);
        return 0;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static uint ThrowMalformed() =>
        throw new FormatException("The octree data is malformed.");
}
