using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>Binary wire format version for <see cref="Tree64{T}"/> packets.</summary>
public enum Tree64FormatVersion : byte
{
    /// <summary>Format v1 (default): 16-byte header + 24-byte uniform nodes + aligned values table.</summary>
    V1 = 1,
    /// <summary>Format v2: 32-byte header + 32-byte cache-line-aligned internal nodes + 16-byte cache-line-aligned leaf nodes + 16-byte aligned values table.</summary>
    V2 = 2
}

/// <summary>
/// Per-operation execution and encoding options for <see cref="Tree64{T}"/> builders, converters, and decoders.
/// </summary>
public readonly struct Tree64BuildOptions : IEquatable<Tree64BuildOptions>
{
    private readonly int _maxDegreeOfParallelism;
    private readonly byte _formatVersion;

    /// <summary>Default options: automatic hardware-adapted parallelism and Format v1 encoding.</summary>
    public static Tree64BuildOptions Default => default;

    /// <summary>Strictly single-threaded inline execution (zero inner worker dispatch or barrier overhead).</summary>
    public static Tree64BuildOptions SingleThreaded => new(maxDegreeOfParallelism: 1, formatVersion: Tree64FormatVersion.V1);

    /// <summary>Automatic hardware-adapted parallelism with Binary Format v2 encoding.</summary>
    public static Tree64BuildOptions FormatV2 => new(maxDegreeOfParallelism: 0, formatVersion: Tree64FormatVersion.V2);

    /// <summary>Creates build options with optional concurrency limit and binary format version.</summary>
    /// <param name="maxDegreeOfParallelism"><c>0</c> for automatic hardware-adapted default, <c>1</c> for strictly single-threaded inline execution, or <c>&gt; 1</c> to cap concurrency.</param>
    /// <param name="formatVersion">Target binary packet format version (<see cref="Tree64FormatVersion.V1"/> or <see cref="Tree64FormatVersion.V2"/>).</param>
    public Tree64BuildOptions(int maxDegreeOfParallelism = 0, Tree64FormatVersion formatVersion = Tree64FormatVersion.V1)
    {
        if (maxDegreeOfParallelism < 0)
            throw new ArgumentOutOfRangeException(nameof(maxDegreeOfParallelism), "MaxDegreeOfParallelism must be >= 0.");
        if (formatVersion != Tree64FormatVersion.V1 && formatVersion != Tree64FormatVersion.V2)
            throw new ArgumentOutOfRangeException(nameof(formatVersion), "Unsupported Tree64 format version.");
        _maxDegreeOfParallelism = maxDegreeOfParallelism;
        _formatVersion = (byte)formatVersion;
    }

    /// <summary>Gets the maximum worker concurrency (<c>0</c> = automatic, <c>1</c> = single-threaded inline).</summary>
    public int MaxDegreeOfParallelism => _maxDegreeOfParallelism;

    /// <summary>Gets the target binary format version (defaults to <see cref="Tree64FormatVersion.V1"/>).</summary>
    public Tree64FormatVersion FormatVersion => _formatVersion == 0 ? Tree64FormatVersion.V1 : (Tree64FormatVersion)_formatVersion;

    /// <summary>Returns a copy with the specified <see cref="MaxDegreeOfParallelism"/>.</summary>
    public Tree64BuildOptions WithMaxDegreeOfParallelism(int maxDegreeOfParallelism) =>
        new(maxDegreeOfParallelism, FormatVersion);

    /// <summary>Returns a copy with the specified <see cref="FormatVersion"/>.</summary>
    public Tree64BuildOptions WithFormatVersion(Tree64FormatVersion formatVersion) =>
        new(_maxDegreeOfParallelism, formatVersion);

    /// <inheritdoc />
    public bool Equals(Tree64BuildOptions other) =>
        _maxDegreeOfParallelism == other._maxDegreeOfParallelism && FormatVersion == other.FormatVersion;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Tree64BuildOptions other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_maxDegreeOfParallelism, FormatVersion);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Tree64BuildOptions left, Tree64BuildOptions right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Tree64BuildOptions left, Tree64BuildOptions right) => !left.Equals(right);
}

/// <summary>The top-level representation stored inside a <see cref="Tree64{T}"/> or <see cref="Tree64"/> packet.</summary>
public enum Tree64StorageKind : byte
{
    /// <summary>Every voxel in the volume is zero / <c>default(T)</c> (16-byte header only).</summary>
    Empty = 0,
    /// <summary>Every voxel in the volume shares one non-zero value.</summary>
    Uniform = 1,
    /// <summary>Word-aligned hierarchical 64-tree (<c>4x4x4</c> branching factor with 64-bit child and leaf masks).</summary>
    Tree = 2,
    /// <summary>Raw linear X/Y/Z-major dense voxel table following the 16-byte header.</summary>
    Dense = 3
}

/// <summary>
/// Neighborhood connectivity used when extracting only the exposed voxel shell into a <see cref="Tree64{T}"/>.
/// </summary>
public enum Tree64ShellConnectivity : byte
{
    /// <summary>
    /// Keeps a non-zero voxel when at least one of its 6 face-adjacent neighbors (<c>±X, ±Y, ±Z</c>)
    /// is empty (<c>default(T)</c>) or lies outside the volume boundary.
    /// </summary>
    SixConnected = 0,

    /// <summary>
    /// Keeps a non-zero voxel when at least one of its 26 face-, edge-, or corner-adjacent neighbors
    /// is empty (<c>default(T)</c>) or lies outside the volume boundary (watertight under exact diagonal DDA ties).
    /// </summary>
    TwentySixConnected = 1
}

/// <summary>
/// A 24-byte (six <see cref="uint"/> words) GPU- and SIMD-aligned 64-tree node describing a <c>4x4x4</c> grid
/// of child sub-cubes (each of side <c>1 &lt;&lt; childShift</c>).
/// </summary>
/// <remarks>
/// <para>
/// Child slot index <c>b</c> in <c>0..63</c> is <c>((cx &lt;&lt; 4) | (cy &lt;&lt; 2) | cz)</c> where <c>cx, cy, cz</c> are in <c>0..3</c>.
/// <see cref="ChildMask"/> and <see cref="LeafMask"/> are disjoint (<c>(ChildMask &amp; LeafMask) == 0</c>):
/// </para>
/// <list type="bullet">
/// <item><description>Neither bit set: the entire <c>(1 &lt;&lt; childShift)^3</c> sub-cube is empty (<c>default(T)</c> / zero) and occupies zero payload bytes.</description></item>
/// <item><description><see cref="LeafMask"/> bit <c>b</c> set: the sub-cube is a uniform non-zero leaf whose value is stored at <c>Values[FirstValueIndex + popcnt(LeafMask &amp; ((1UL &lt;&lt; b) - 1))]</c>.</description></item>
/// <item><description><see cref="ChildMask"/> bit <c>b</c> set: the sub-cube is subdivided into child node <c>Nodes[FirstChildIndex + popcnt(ChildMask &amp; ((1UL &lt;&lt; b) - 1))]</c>.</description></item>
/// </list>
/// </remarks>
[StructLayout(LayoutKind.Sequential, Size = 24)]
public readonly struct Tree64Node : IEquatable<Tree64Node>
{
    /// <summary>Size of one encoded node in bytes.</summary>
    public const int ByteSize = 24;

    /// <summary>Size of one encoded node in 32-bit words.</summary>
    public const int WordCount = 6;

    /// <summary>Low 32 bits of the 64-bit subdivided-child bitmask.</summary>
    public readonly uint ChildMaskLo;
    /// <summary>High 32 bits of the 64-bit subdivided-child bitmask.</summary>
    public readonly uint ChildMaskHi;
    /// <summary>Low 32 bits of the 64-bit uniform non-zero leaf bitmask.</summary>
    public readonly uint LeafMaskLo;
    /// <summary>High 32 bits of the 64-bit uniform non-zero leaf bitmask.</summary>
    public readonly uint LeafMaskHi;
    /// <summary>Index in the node array of the first subdivided child.</summary>
    public readonly uint FirstChildIndex;
    /// <summary>Index in the value array of the first uniform non-zero leaf value.</summary>
    public readonly uint FirstValueIndex;

    /// <summary>Creates a 64-tree node from 64-bit masks and contiguous base indices.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Tree64Node(ulong childMask, ulong leafMask, uint firstChildIndex, uint firstValueIndex)
    {
        ChildMaskLo = (uint)childMask;
        ChildMaskHi = (uint)(childMask >> 32);
        LeafMaskLo = (uint)leafMask;
        LeafMaskHi = (uint)(leafMask >> 32);
        FirstChildIndex = firstChildIndex;
        FirstValueIndex = firstValueIndex;
    }

    /// <summary>Gets the 64-bit subdivided-child bitmask.</summary>
    public ulong ChildMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ChildMaskLo | ((ulong)ChildMaskHi << 32);
    }

    /// <summary>Gets the 64-bit uniform non-zero leaf bitmask.</summary>
    public ulong LeafMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => LeafMaskLo | ((ulong)LeafMaskHi << 32);
    }

    /// <summary>Returns whether two nodes have identical bitmasks and base indices.</summary>
    public bool Equals(Tree64Node other) =>
        ChildMaskLo == other.ChildMaskLo &&
        ChildMaskHi == other.ChildMaskHi &&
        LeafMaskLo == other.LeafMaskLo &&
        LeafMaskHi == other.LeafMaskHi &&
        FirstChildIndex == other.FirstChildIndex &&
        FirstValueIndex == other.FirstValueIndex;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Tree64Node other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(ChildMaskLo, ChildMaskHi, LeafMaskLo, LeafMaskHi, FirstChildIndex, FirstValueIndex);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Tree64Node left, Tree64Node right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Tree64Node left, Tree64Node right) => !left.Equals(right);
}

/// <summary>Hit information returned by hierarchical 64-tree DDA ray traversal.</summary>
/// <typeparam name="T">Unmanaged voxel value type.</typeparam>
public readonly struct Tree64RayHit<T> where T : unmanaged
{
    /// <summary>Creates a ray hit result.</summary>
    public Tree64RayHit(
        float distance,
        int x,
        int y,
        int z,
        int lodLevel,
        sbyte normalX,
        sbyte normalY,
        sbyte normalZ,
        T value,
        int steps)
    {
        Distance = distance;
        X = x;
        Y = y;
        Z = z;
        LodLevel = lodLevel;
        NormalX = normalX;
        NormalY = normalY;
        NormalZ = normalZ;
        Value = value;
        Steps = steps;
    }

    /// <summary>Ray parameter <c>t &gt;= 0</c> along <c>origin + direction * t</c> at entry into the hit leaf.</summary>
    public float Distance { get; }
    /// <summary>Voxel X coordinate at entry into the hit leaf.</summary>
    public int X { get; }
    /// <summary>Voxel Y coordinate at entry into the hit leaf.</summary>
    public int Y { get; }
    /// <summary>Voxel Z coordinate at entry into the hit leaf.</summary>
    public int Z { get; }
    /// <summary>Log2 side length of the hit leaf (<c>0</c> for a <c>1^3</c> voxel, <c>2</c> for a <c>4^3</c> coarse leaf, etc.).</summary>
    public int LodLevel { get; }
    /// <summary>Side length in voxels (<c>1 &lt;&lt; LodLevel</c>) of the hit leaf cube.</summary>
    public int LeafSize => 1 << LodLevel;
    /// <summary>Outward unit face normal X component (<c>-1</c>, <c>0</c>, or <c>1</c>; <c>0</c> if the ray started inside a solid leaf).</summary>
    public sbyte NormalX { get; }
    /// <summary>Outward unit face normal Y component (<c>-1</c>, <c>0</c>, or <c>1</c>).</summary>
    public sbyte NormalY { get; }
    /// <summary>Outward unit face normal Z component (<c>-1</c>, <c>0</c>, or <c>1</c>).</summary>
    public sbyte NormalZ { get; }
    /// <summary>Non-zero voxel value of the hit leaf.</summary>
    public T Value { get; }
    /// <summary>Number of DDA leaf/empty steps visited before terminating.</summary>
    public int Steps { get; }
}

/// <summary>
/// Struct-constrained top-down procedural classifier for building a <see cref="Tree64{T}"/> directly
/// without allocating or evaluating a dense voxel array.
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public interface ITree64Sampler<T> where T : unmanaged
{
    /// <summary>
    /// Classifies the active <c>4x4x4</c> (or <c>2x2x2</c> at an odd-depth root) child sub-cubes of a parent node
    /// rooted at <c>(parentX, parentY, parentZ)</c>, where each child has side <c>1 &lt;&lt; childShift</c>.
    /// </summary>
    /// <param name="parentX">Base X voxel coordinate of the parent node.</param>
    /// <param name="parentY">Base Y voxel coordinate of the parent node.</param>
    /// <param name="parentZ">Base Z voxel coordinate of the parent node.</param>
    /// <param name="childShift">Bit-shift of each child sub-cube (<c>childSide = 1 &lt;&lt; childShift</c>). Zero means <c>1x1x1</c> leaf voxels.</param>
    /// <param name="activeSlotsMask">64-bit mask of valid child slots <c>b = (cx &lt;&lt; 4) | (cy &lt;&lt; 2) | cz</c> inside the volume.</param>
    /// <param name="subdivideMask">
    /// Output bitmask (subset of <paramref name="activeSlotsMask"/>) of child slots that must descend to finer nodes.
    /// Must be zero when <paramref name="childShift"/> is zero.
    /// </param>
    /// <param name="leafMask">
    /// Output bitmask (subset of <paramref name="activeSlotsMask"/> and disjoint from <paramref name="subdivideMask"/>)
    /// of child slots that are uniform non-zero leaves of side <c>1 &lt;&lt; childShift</c>.
    /// Slots absent from both masks are treated as uniform zero (<c>default(T)</c> / empty air).
    /// </param>
    /// <param name="slotValues">
    /// Scratch span of length 64. For every bit <c>b</c> set in <paramref name="leafMask"/>, <c>slotValues[b]</c>
    /// must be written with that slot's non-zero uniform value.
    /// </param>
    void ClassifyNode(
        int parentX,
        int parentY,
        int parentZ,
        int childShift,
        ulong activeSlotsMask,
        out ulong subdivideMask,
        out ulong leafMask,
        Span<T> slotValues);
}

/// <summary>
/// Classification returned by <see cref="ITree64FastSampler{T}.TryClassifySubcube"/> for O(1) subtree pruning.
/// </summary>
public enum Tree64SubcubeClassification : byte
{
    /// <summary>The entire sub-cube is empty (<c>default(T)</c>) and requires zero payload bytes.</summary>
    Empty = 0,
    /// <summary>The entire sub-cube shares one non-zero uniform value.</summary>
    Uniform = 1,
    /// <summary>The sub-cube contains mixed voxels and must be classified at its 4x4x4 children.</summary>
    Mixed = 2
}

/// <summary>
/// High-throughput procedural classifier for <see cref="Tree64{T}"/> that supports O(1) sub-cube pruning
/// and writes leaf values already compacted in ascending bit order (<c>0..PopCount(leafMask)-1</c>),
/// eliminating 64-slot scatter and compaction overhead.
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public interface ITree64FastSampler<T> where T : unmanaged
{
    /// <summary>
    /// Attempts to classify an entire <c>(1 &lt;&lt; shift)^3</c> sub-cube rooted at <c>(x, y, z)</c>
    /// before inspecting its 4x4x4 child grid.
    /// </summary>
    Tree64SubcubeClassification TryClassifySubcube(int x, int y, int z, int shift, out T uniformValue);

    /// <summary>
    /// Classifies the active <c>4x4x4</c> (or <c>2x2x2</c> at an odd-depth root) child sub-cubes of a parent node
    /// rooted at <c>(parentX, parentY, parentZ)</c>, writing non-zero leaf values already compacted in ascending
    /// bit order of <paramref name="leafMask"/> into <paramref name="compactedLeafValues"/> (<c>0..PopCount(leafMask)-1</c>).
    /// </summary>
    void ClassifyNodeCompact(
        int parentX,
        int parentY,
        int parentZ,
        int childShift,
        ulong activeSlotsMask,
        out ulong subdivideMask,
        out ulong leafMask,
        Span<T> compactedLeafValues);
}

/// <summary>
/// Batched SIMD-friendly procedural classifier for <see cref="Tree64{T}"/> that combines O(1) coarse sub-cube pruning,
/// internal-node child classification, and contiguous <c>4x4x4</c> leaf brick evaluation so callers can evaluate all
/// 64 leaf voxels in straight-line SIMD (<c>Vector256&lt;T&gt;</c> /
/// <c>Vector512&lt;T&gt;</c>) with zero per-voxel bitmask scatter or branching.
/// </summary>
/// <typeparam name="T">Unmanaged voxel value type of size 1, 2, 4, 8, or 16 bytes.</typeparam>
public interface ITree64BatchSampler<T> where T : unmanaged
{
    /// <summary>
    /// Attempts to classify an entire <c>(1 &lt;&lt; shift)^3</c> sub-cube rooted at <c>(x, y, z)</c>
    /// before inspecting its <c>4x4x4</c> child grid.
    /// </summary>
    Tree64SubcubeClassification TryClassifySubcube(int x, int y, int z, int shift, out T uniformValue);

    /// <summary>
    /// Classifies the active <c>4x4x4</c> (or <c>2x2x2</c> at an odd-depth root) children of an internal node
    /// (<c>childShift &gt;= 2</c>) rooted at <c>(parentX, parentY, parentZ)</c>.
    /// </summary>
    /// <param name="parentX">Base X voxel coordinate of the parent node.</param>
    /// <param name="parentY">Base Y voxel coordinate of the parent node.</param>
    /// <param name="parentZ">Base Z voxel coordinate of the parent node.</param>
    /// <param name="childShift">Bit-shift of each child sub-cube (<c>&gt;= 2</c>; <c>childSide = 1 &lt;&lt; childShift</c>).</param>
    /// <param name="activeSlotsMask">64-bit mask of valid child slots <c>b = (cx &lt;&lt; 4) | (cy &lt;&lt; 2) | cz</c> inside the volume.</param>
    /// <param name="subdivideMask">Output bitmask of child slots that must descend to finer nodes.</param>
    /// <param name="leafMask">Output bitmask (disjoint from <paramref name="subdivideMask"/>) of uniform non-zero coarse leaf slots.</param>
    /// <param name="slotValues">Scratch span of length 64 where <c>slotValues[b]</c> holds the uniform value for every bit <c>b</c> set in <paramref name="leafMask"/>.</param>
    void ClassifyInternalNode(
        int parentX,
        int parentY,
        int parentZ,
        int childShift,
        ulong activeSlotsMask,
        out ulong subdivideMask,
        out ulong leafMask,
        Span<T> slotValues);

    /// <summary>
    /// Evaluates a full <c>4x4x4</c> leaf brick rooted at <c>(baseX, baseY, baseZ)</c> directly into
    /// <paramref name="brick64"/> in Tree64 slot order <c>((lx &lt;&lt; 4) | (ly &lt;&lt; 2) | lz)</c>.
    /// </summary>
    /// <remarks>
    /// Return <see cref="Tree64SubcubeClassification.Empty"/> or <see cref="Tree64SubcubeClassification.Uniform"/>
    /// (with <paramref name="uniformValue"/>) to short-circuit without writing <paramref name="brick64"/>.
    /// Return <see cref="Tree64SubcubeClassification.Mixed"/> after writing all 64 slots of <paramref name="brick64"/>
    /// (writing <c>default(T)</c> for empty voxels); the builder vector-scans, compacts, and collapses empty or uniform bricks automatically.
    /// </remarks>
    Tree64SubcubeClassification FillLeafBrick4x4x4(
        int baseX,
        int baseY,
        int baseZ,
        Span<T> brick64,
        out T uniformValue);
}

/// <summary>
/// A 32-byte (eight <see cref="uint"/> words), cache-line-aligned Binary Format v2 internal 64-tree node.
/// Exactly two internal nodes fit in one 64-byte CPU cache line (zero cache-line splits, power-of-two shift <c>idx &lt;&lt; 5</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public readonly struct Tree64InternalNodeV2 : IEquatable<Tree64InternalNodeV2>
{
    /// <summary>Size of one internal v2 node in bytes.</summary>
    public const int ByteSize = 32;

    /// <summary>Size of one internal v2 node in 32-bit words.</summary>
    public const int WordCount = 8;

    /// <summary>Low 32 bits of the 64-bit subdivided-child bitmask.</summary>
    public readonly uint ChildMaskLo;
    /// <summary>High 32 bits of the 64-bit subdivided-child bitmask.</summary>
    public readonly uint ChildMaskHi;
    /// <summary>Low 32 bits of the 64-bit uniform non-zero coarse-leaf bitmask.</summary>
    public readonly uint LeafMaskLo;
    /// <summary>High 32 bits of the 64-bit uniform non-zero coarse-leaf bitmask.</summary>
    public readonly uint LeafMaskHi;
    /// <summary>Index of the first subdivided child (into internal nodes when <c>shift &gt;= 4</c>, or into leaf nodes when <c>shift == 2</c>).</summary>
    public readonly uint FirstChildIndex;
    /// <summary>Index into the value table of the first uniform coarse-leaf value.</summary>
    public readonly uint FirstValueIndex;
    /// <summary>Reserved flags word (0 in v2).</summary>
    public readonly uint Flags;
    /// <summary>Reserved alignment padding word (0 in v2).</summary>
    public readonly uint Reserved;

    /// <summary>Creates a 32-byte Format v2 internal node.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Tree64InternalNodeV2(ulong childMask, ulong leafMask, uint firstChildIndex, uint firstValueIndex, uint flags = 0u)
    {
        ChildMaskLo = (uint)childMask;
        ChildMaskHi = (uint)(childMask >> 32);
        LeafMaskLo = (uint)leafMask;
        LeafMaskHi = (uint)(leafMask >> 32);
        FirstChildIndex = firstChildIndex;
        FirstValueIndex = firstValueIndex;
        Flags = flags;
        Reserved = 0u;
    }

    /// <summary>Gets the 64-bit subdivided-child bitmask.</summary>
    public ulong ChildMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ChildMaskLo | ((ulong)ChildMaskHi << 32);
    }

    /// <summary>Gets the 64-bit uniform non-zero coarse-leaf bitmask.</summary>
    public ulong LeafMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => LeafMaskLo | ((ulong)LeafMaskHi << 32);
    }

    /// <inheritdoc />
    public bool Equals(Tree64InternalNodeV2 other) =>
        ChildMaskLo == other.ChildMaskLo && ChildMaskHi == other.ChildMaskHi &&
        LeafMaskLo == other.LeafMaskLo && LeafMaskHi == other.LeafMaskHi &&
        FirstChildIndex == other.FirstChildIndex && FirstValueIndex == other.FirstValueIndex &&
        Flags == other.Flags && Reserved == other.Reserved;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Tree64InternalNodeV2 other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(ChildMaskLo, ChildMaskHi, LeafMaskLo, LeafMaskHi, FirstChildIndex, FirstValueIndex, Flags);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Tree64InternalNodeV2 left, Tree64InternalNodeV2 right) => left.Equals(right);
    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Tree64InternalNodeV2 left, Tree64InternalNodeV2 right) => !left.Equals(right);
}

/// <summary>
/// A 16-byte (four <see cref="uint"/> words), cache-line-aligned Binary Format v2 4x4x4 leaf node.
/// Exactly four leaf nodes fit in one 64-byte CPU cache line (zero cache-line splits, power-of-two shift <c>idx &lt;&lt; 4</c>,
/// 33% smaller than Format v1's 24-byte uniform node by omitting the always-zero <c>ChildMask</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly struct Tree64LeafNodeV2 : IEquatable<Tree64LeafNodeV2>
{
    /// <summary>Size of one leaf v2 node in bytes.</summary>
    public const int ByteSize = 16;

    /// <summary>Size of one leaf v2 node in 32-bit words.</summary>
    public const int WordCount = 4;

    /// <summary>Low 32 bits of the 64-bit non-zero voxel occupancy bitmask.</summary>
    public readonly uint LeafMaskLo;
    /// <summary>High 32 bits of the 64-bit non-zero voxel occupancy bitmask.</summary>
    public readonly uint LeafMaskHi;
    /// <summary>Index into the value table of the first voxel value in this 4x4x4 leaf.</summary>
    public readonly uint FirstValueIndex;
    /// <summary>Precomputed population count (<c>PopCount(LeafMask)</c>) of stored values in this leaf.</summary>
    public readonly uint ValuePopCount;

    /// <summary>Creates a 16-byte Format v2 leaf node.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Tree64LeafNodeV2(ulong leafMask, uint firstValueIndex, uint valuePopCount)
    {
        LeafMaskLo = (uint)leafMask;
        LeafMaskHi = (uint)(leafMask >> 32);
        FirstValueIndex = firstValueIndex;
        ValuePopCount = valuePopCount;
    }

    /// <summary>Gets the 64-bit voxel occupancy bitmask.</summary>
    public ulong LeafMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => LeafMaskLo | ((ulong)LeafMaskHi << 32);
    }

    /// <inheritdoc />
    public bool Equals(Tree64LeafNodeV2 other) =>
        LeafMaskLo == other.LeafMaskLo && LeafMaskHi == other.LeafMaskHi &&
        FirstValueIndex == other.FirstValueIndex && ValuePopCount == other.ValuePopCount;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Tree64LeafNodeV2 other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(LeafMaskLo, LeafMaskHi, FirstValueIndex, ValuePopCount);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Tree64LeafNodeV2 left, Tree64LeafNodeV2 right) => left.Equals(right);
    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Tree64LeafNodeV2 left, Tree64LeafNodeV2 right) => !left.Equals(right);
}
