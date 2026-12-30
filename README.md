# Tedd.Voxtree

Tedd.Voxtree is a compact voxel storage library for read-optimized chunks,
streamed worlds, and exact-width unmanaged values. A single channel is stored in
one versioned, contiguous octree or dense encoding and exposed through two views:

- `Octree`, a sealed owned wrapper.
- `OctreeSpan`, a `readonly ref struct` over caller-owned encoded memory.

`OctreeChunk` groups independently encoded channels. `WorldEntity` maps those
chunks into signed 64-bit global coordinates for effectively unbounded worlds.
`OctreeWorld` remains the bounded sparse-region representation when unloaded and
known-air extents must be distinguished. Linear and Morton-ordered dense blocks
can be extracted, edited, rebuilt, saved, and reloaded. See the
[online documentation](https://tedd.no/Tedd.Voxtree/docs.html) and the
[bulk editing and streaming guide](docs/BULK_STREAMING.md) for full API
references, architecture notes, and extended examples.

Caller-buffer builds and `OctreeSpan` lookups allocate no managed memory on valid
inputs. Owned builds retain one final `byte[]` per tree. Nonuniform Morton-ordered
channels with one-byte values and sides of 8, 16 or 32 also rent a temporary
buffer. A pool miss can allocate up to 64 KiB of scratch space.

## Installation

The package includes `net11.0`, `net10.0`, and `netstandard2.1` assets.
The .NET 10/11 builds use runtime-vectorized uniform-region detection, equality and masked
searches/counting, and uninitialized result-array allocation when every byte is
subsequently written. The .NET Standard build uses portable scalar fallbacks.
The API and encoded byte format are identical across targets; runtime-specific
performance must be measured on the deployment hardware.

```shell
dotnet add package Tedd.Voxtree
```

To reference version 3.6.0, add this entry to your project.

```xml
<PackageReference Include="Tedd.Voxtree" Version="3.6.0" />
```

## Supported capabilities

| Layer | Types and capabilities |
| --- | --- |
| Dense buffers | Six linear axis orders, Morton order, and brick-native `Brick4x4x4` order, checked and typed indexing, conversion, channel-major views, and aligned or rectangular extraction |
| Single channel | Owned `Octree`/`Octree<T>` and zero-copy `OctreeSpan`/`OctreeSpan<T>`; owned, caller-buffer, and dense builds; validation and versioned serialization |
| GPU ray-tracing (`Tree64`) | Word-aligned Format v1 and full-parity cache-line-aligned Format v2 (32 B internal + 16 B leaf) 64-trees (`Tree64`/`Tree64<T>`, `Tree64Span`/`Tree64Span<T>`), zero-dependency GLSL 4.60 compute shaders (`Tree64GpuShaders` for Format v2 decode, 3-pass dense/procedural `64³` build, and bit-mirrored DDA raycast), trusted zero-copy wrappers (`CreateTrusted`, `FromTrustedBuffer`/`FromTrustedMemory`), parallel top-down, `ITree64FastSampler<T>`, and SIMD leaf-brick `ITree64BatchSampler<T>` builders, SIMD batched queries (`GetBatch`, `CopyRegion`, AVX2 `RaycastBatch` AoS/SoA), O(depth) direct-splice `WithVoxel`/`WithBrick4x4x4`, dirty-brick `MutableTree64<T>` with zero-copy `TryFlushInPlace`, zero-alloc `TryToOctree`, reusable `Tree64ConverterScratch<T>`, and outer-parallel `ConvertBatch` full/shell converters |
| Spatial queries | Point lookup, filters, `Any`, match counts, bounded hit enumeration, rectangular decode, aligned block decode, and nearest-match search |
| Multi-channel chunks | Immutable `OctreeChunk`/`OctreeChunk<T>` snapshots, selective channel rebuilds, full chunk packets, and borrowed channel encodings |
| Intensive editing | `HotOctreeChunk`/`HotOctreeChunk<T>` retain channel-major dense Morton data and re-encode once on commit |
| Sparse editing | `DeferredOctreeChunk`/`DeferredOctreeChunk<T>` retain pooled point edits and patch touched octree branches incrementally; `DeferredChunkStore` synchronizes scheduled repackaging over a lock-free flat table with 128B-padded per-chunk slots |
| Bounded sparse worlds | `OctreeWorld`/`OctreeWorld<T>` distinguish unloaded, known-empty, and resident regions; support single-load optimistic SeqLock reads, direct-mapped chunk caching, striped reader locks, parallel cross-chunk queries/extraction, manifests, fixed capacities, and caller-owned workspace |
| Unbounded worlds | `WorldEntity`/`WorldEntity<T>` route signed 64-bit coordinates to power-of-two chunks with shifts and use a zero-write-barrier L0 MRU + O(1) 64-slot 2-way lookup cache before the chunk dictionary |
| Persistence and residency | Automatic on-demand loads, clean implicit-zero chunks, dirty tracking, atomic saves with 4-lane `PCLMULQDQ` IEEE CRC-32 and one-shot pooled Zstandard/Brotli compression, dirty flush on unload, parallel pooled `SaveAllChunks`, access sequencing, and a dynamic soft resident-byte target |
| Compression | Direct chunk packets, Brotli, Deflate, GZip, ZLib, and Zstandard; the .NET 11 Zstandard codec is the default |
| LOD | Application-generated power-of-two LOD layers with shift-based addressing, independent residency, and independent disk namespaces |
| Locality caches | Owned and caller-backed neighborhood windows with incremental slab refresh and explicit revision/invalidation control |
| Concurrency & hardware adaptation | Immutable chunk publication, lock-free owned-tree replacement, single-load SeqLock + striped `OctreeWorld`, lock-free flat-table per-chunk `DeferredChunkStore`, and L3-cache-domain-aware adaptive parallelism with dynamic work stealing (`VoxelHardwareTopology`, `VoxelParallelOptions`) |
| Generic values | Core voxel, chunk, neighborhood, query, and world APIs have exact-bit generic forms for unmanaged values whose size is 1, 2, 4, 8, or 16 bytes |

The library does not generate LOD data, select an LOD, simulate moving entities,
or infer whether unloaded data is air. Those policies remain application concerns.

## Data model

An octree has `levels` in the inclusive range `0..9`:

```text
side  = 1 << levels
count = side * side * side
```

Level `0` represents one voxel. Level `9` represents a `512 x 512 x 512` volume.
Consequently every chunk side is a power of two. These are **single encoded
chunk/channel** limits. Outer worlds support depths
through 20, with Int64 logical voxel counts and independently configurable chunk
depth. For example:

```csharp
var world = new OctreeWorld(levels: 10, chunkLevels: 5, channelCount: 4,
    chunkCapacity: 256, branchCapacity: 2048);
// A 1024-cubed world containing independently loadable 32-cubed chunks.
// No dense 1024-cubed buffer is allocated; the initial state is unloaded.
```

For an unbounded signed coordinate system, configure `WorldEntity` with the
power-of-two side length directly. A side of 32 produces `ChunkShift == 5`;
global coordinates are routed with `>> 5`, including negative coordinates:

```csharp
var world = new WorldEntity(chunkSize: 32, channelCount: 4);
var chunk = OctreeChunk.Empty(levels: 5, channelCount: 4);
world.SetChunk(chunkX: -1, chunkY: 0, chunkZ: 2, chunk);

uint material = world.Get(channel: 0, x: -1, y: 7, z: 64);
// Global (-1, 7, 64) resolves to chunk (-1, 0, 2), local (31, 7, 0).
```

`WorldEntity.Chunks` is a read-only view of its base-layer chunk dictionary;
`ResidentChunks` includes base and LOD addresses. Point and chunk reads first
consult an O(1) 64-slot 2-way set-associative cache before falling back to the
backing dictionary. `SetChunk`, `TryGetChunk`, `RemoveChunk`, and `Chunks` use
chunk coordinates; `Get`, `TryGet`, and `ResolveCoordinates` use global voxel
coordinates. `WorldEntity` is not thread-safe.

Edit-intensive chunks can be promoted to exclusively owned, channel-major dense
Morton storage. Repeated edits then avoid repeated octree decode/rebuild cycles:

```csharp
var hot = world.MarkChunkHot(-1, 0, 2);
hot[0, 31, 7, 0] = 17;
world.CommitHotChunk(-1, 0, 2, hot); // Re-encode once and replace the snapshot.
```

`HotOctreeChunk` and `HotOctreeChunk<T>` are not thread-safe; one worker must own
each editor. The world continues exposing the immutable source until publication.
`TryCommitHotChunk` rejects a stale source rather than overwriting a newer chunk.

`WorldEntity` can persist chunks in a coordinate-sharded directory and maintain
an estimated resident-byte target:

```csharp
var storage = new ChunkStorageOptions("world/chunks")
{
    Compression = ChunkCompression.Zstandard,
    CompressionLevel = CompressionLevel.Fastest
};
var streamed = new WorldEntity(32, 4, storage, maxResidentBytes: 512L * 1024 * 1024);
streamed.SetChunk(-1, 0, 2, chunk);       // New snapshots are dirty.
streamed.SaveAllChunks();                 // Writes dirty chunks only.
streamed.UnloadChunk(-1, 0, 2);          // Flushes if dirty, then unloads.
uint value = streamed.Get(0, -1, 7, 64); // Loads automatically on demand.

// A missing file is materialized as a clean zero chunk and remains fileless.
uint air = streamed.Get(0, 3200, 0, 0);

streamed.MaxResidentBytes = 256L * 1024 * 1024; // Dynamic soft target.
int evicted = streamed.TrimToMemoryTarget();     // Save dirty LRU chunks, then evict.
```

Files record their compression format, LOD level, coordinates, lengths, and
CRC32, followed by the versioned chunk packet. The save preference therefore
need not match the format of existing files. Supported formats are direct octree packets, Brotli,
Deflate, GZip, ZLib, and Zstandard. Zstandard is the default and uses .NET 11's
native implementation; select another format on earlier targets. ZLib is native
on the .NET 10/11 targets but is unavailable through the .NET Standard 2.1 asset.

`SetChunk` and committed hot edits mark their address dirty. `SaveAllChunks`
writes only dirty residents; `UnloadChunk`, `RemoveChunk`, `Clear`, and LRU
eviction flush dirty data before release. Disk-loaded chunks and missing-file
zero chunks remain clean, so an untouched implicit-zero chunk is never written.

`EstimatedResidentBytes` counts serialized chunk-packet bytes, not total CLR
object or process memory. `MaxResidentBytes` is consequently a soft target.
Assigning it is side-effect free; explicit trimming enforces a changed value,
while storage loads trim older residents automatically and retain the requested
chunk if it alone exceeds the target. World accessors advance each chunk's exact
world-local `LastAccessSequence`; metadata inspection and `Chunks` enumeration do
not. Storage operations are synchronous, and `WorldEntity` remains non-thread-safe.

LOD storage uses the same fixed-size chunk schema while each successive level
covers twice the base-world distance per axis. For 32-sample chunks, LOD 0 covers
32 base voxels, LOD 1 covers 64, and LOD 2 covers 128; routing uses shifts 5, 6,
and 7 respectively:

```csharp
var lodAddress = streamed.GetChunkAddress(lodLevel: 2, x: -1, y: 7, z: 128);
streamed.SetChunk(lodAddress, externallyGeneratedLodChunk);
streamed.SaveChunk(lodAddress);
uint coarse = streamed.GetLod(lodLevel: 2, channel: 0, x: -1, y: 7, z: 128);
```

`ChunkAddress` keeps LOD namespaces independent on disk and in memory. The
library performs only power-of-two addressing, storage, and residency. LOD
generation, invalidation, selection, and semantic consistency remain the
application's responsibility.

A dense channel must contain exactly `count` values. The default layout uses

```text
index = (x * side * side) + (y * side) + z
```

`z` changes fastest, followed by `y`, then `x`. Pass the matching `DenseVoxelLayout` when your buffer uses a different order.

The generic APIs (`Octree<T>`, `OctreeSpan<T>`, chunks, neighborhoods, and worlds)
accept any unmanaged 1-, 2-, 4-, 8-, or 16-byte value type, including every
`IBinaryInteger<TSelf>` implementation and exact-width custom structs. See
[Generic voxel values](docs/GENERIC_VALUES.md) for representation and format details.

## Dense linear and Morton layouts

Axis names run from the slowest to the fastest coordinate. For a Y-up world,
choose `LinearYXZ` for contiguous Z rows or `LinearYZX` for contiguous X rows.
Both store a complete horizontal layer together. For vertical column scans,
`LinearXZY` and `LinearZXY` keep Y contiguous.

| DenseVoxelLayout | Index for side length s |
| --- | --- |
| `Linear` or `LinearXYZ` | `(x * s + y) * s + z` |
| `LinearXZY` | `(x * s + z) * s + y` |
| `LinearYXZ` | `(y * s + x) * s + z` |
| `LinearYZX` | `(y * s + z) * s + x` |
| `LinearZXY` | `(z * s + x) * s + y` |
| `LinearZYX` | `(z * s + y) * s + x` |
| `Morton` | Interleaved bits with X in the lowest bit |
| `Brick4x4x4` | Contiguous `4×4×4` bricks in `Tree64Node` bit order (`((x & 3) << 4) \| ((y & 3) << 2) \| (z & 3)`) for `side >= 4` (`LinearXYZ` for `side < 4`) |

Dense constructors, `Build`, `CopyTo` and `CopyBlockTo` accept all eight orders. Buffer order leaves
the serialized tree and the meaning of `Get(x, y, z)` unchanged. Use
`DenseVoxel.Convert` to reorder one channel in caller-provided storage.

For a buffer of vertical columns, select XZY when indexing and building.
Omitting the layout on output produces XYZ data.

```csharp
var columns = new byte[4 * 4 * 4];
columns[DenseVoxel.GetIndex(1, 2, 3, 2, DenseVoxelLayout.LinearXZY)] = 42;
var terrain = new Octree<byte>(2, columns, DenseVoxelLayout.LinearXZY);
var xyz = new byte[columns.Length];
terrain.CopyTo(xyz);
byte cell = xyz[DenseVoxel.GetIndex(1, 2, 3, 2)]; // 42
```

To convert between XYZ and Morton order, pass both layouts explicitly.

```csharp
const int levels = 5;
const int side = 1 << levels;
var linear = new uint[side * side * side];
var morton = new uint[linear.Length];

linear[(1 * side + 2) * side + 3] = 42;
DenseVoxel.Convert(linear, morton, levels,
    DenseVoxelLayout.Linear, DenseVoxelLayout.Morton);

int mortonIndex = DenseVoxel.GetIndex(1, 2, 3, levels, DenseVoxelLayout.Morton);
uint value = morton[mortonIndex]; // 42

var tree = new Octree(levels);
tree.Build(morton, DenseVoxelLayout.Morton);
tree.CopyTo(morton, DenseVoxelLayout.Morton);
```

`DenseVoxelBlockSpan` overlays channel-major caller storage and indexes it by
channel and coordinates. `CopyRegionTo` uses packed XYZ order for an arbitrary
`VoxelBox`.

For a known layout, `DenseVoxel.GetIndex<LinearYXZ>(x, y, z, levels)` checks the
depth and coordinates. In a loop with validated bounds, use the unchecked
`default(TLayout).Index(x, y, z, side)` with `where TLayout : struct, IVoxelLayout`.
The unchecked method takes the **side length**. Select the layout once before
entering the loop.

[Windows x64 disassembly](src/Tedd.Voxtree.Benchmark/BENCHMARKS.md#dense-layout-code-generation)
on .NET 11.0.1 showed the same instructions for each typed index and its direct
formula. A runtime enum passed per voxel retained a jump table.

## Generic voxel values

Generic forms preserve the complete bit representation without numeric
conversion, boxing, or per-value allocation:

```csharp
const int levels = 5;
var values = new UInt128[1 << (levels * 3)];
values[DenseVoxel<UInt128>.GetIndex(3, 7, 11, levels,
    DenseVoxelLayout.Linear)] = UInt128.MaxValue;

var tree = new Octree<UInt128>(levels, values);
UInt128 value = tree.Get(3, 7, 11);

var encoded = new byte[Octree<UInt128>.GetMaximumSize(levels)];
int written = Octree<UInt128>.Build(values, levels, encoded);
var view = new OctreeSpan<UInt128>(encoded.AsSpan(0, written));
```

Enums, native integers, `Int128`/`UInt128`, and deterministic-layout unmanaged
structs are supported when their width is exactly 1, 2, 4, 8, or 16 bytes.
Generic encodings use format version 2 and record the element width; the original
`UInt32` API retains its version-1 encoding.

## Owned tree

Use `Octree` when the tree must outlive an input buffer, cross an `async` boundary, or be retained in a heap object:

```csharp
using Tedd.Voxtree;

const int levels = 2;
const int side = 1 << levels;

var values = new uint[side * side * side];
values[(1 * side * side) + (2 * side) + 3] = 42;

var tree = new Octree(levels, values);

uint value = tree.Get(1, 2, 3);       // 42
uint same = tree[1, 2, 3];            // 42
bool inside = tree.Contains(1, 2, 3); // true

if (tree.TryGet(1, 2, 3, out uint found))
{
    // found == 42
}
```

The equivalent staged form is useful when the wrapper is created before its source is available:

```csharp
var tree = new Octree(levels);
tree.Build(values);
```

`Build` replaces the wrapper's owned encoding. The voxel data is read-only between builds.

### Querying compressed leaf LOD

Point getters can return both the voxel value and the LOD level of the stored leaf
containing its coordinate:

```csharp
uint value = tree.Get(x, y, z, out int lodLevel);
int sameLod = tree.GetLod(x, y, z, out uint sameValue);
bool available = tree.TryGet(x, y, z, out uint found, out int foundLod);
```

LOD 0 represents one voxel, LOD 1 an aligned uniform `2×2×2` cube, and LOD 2
an aligned uniform `4×4×4` cube. Neighboring leaves can have different values
and different LOD levels. Uniform storage returns the tree's `Levels`; dense
storage returns 0 because it retains no collapsed leaf topology. Reads traverse
the stored tree once and allocate no managed memory.

The same overloads are available on `Octree<T>`, `OctreeSpan`, `OctreeSpan<T>`,
and `OctreeLookup`. For a chunk, select the channel first:

```csharp
int lodLevel = chunk.GetChannel(channel).GetLod(x, y, z, out uint value);
```

`OctreeWorld` and `WorldEntity`, including their generic variants, accept the
channel before the coordinates: `world.Get(channel, x, y, z, out lodLevel)` or
`world.GetLod(channel, x, y, z, out value)`. Loaded chunks report that channel's
leaf level; collapsed known-empty `OctreeWorld` regions report their outer
region level. `WorldEntity` reports leaves within the selected base-layer chunk.
`TryGet` returns default outputs when data is unavailable or coordinates are
outside the volume; invalid channels throw.

Mutable dense editors contain values rather than current compressed topology.
Query an immutable snapshot after `Commit()` or `Repackage()` to obtain its
current leaf levels. Captured snapshots and compiled lookups retain their own
leaf levels after subsequent edits or builds.

### Uniform volumes

Initialize air, water, or another constant volume from a single value:

```csharp
var air = new Octree(levels: 5, value: 0u);
var water = new Octree<ushort>(levels: 5, value: (ushort)7);
water.BuildUniform((ushort)9);

var chunk = OctreeChunk.FromUniform(levels: 5, new uint[] { 7, 0 });
var typedChunk = OctreeChunk<ushort>.FromUniform(levels: 5, new ushort[] { 7, 0 });
```

Each chunk value initializes an entire channel. Owned trees allocate only the
final encoded byte array; no dense source or voxel scan is required. Uniform
encoding size depends on the value's bits, not the represented voxel count.
Depth-zero volumes use dense storage when it is no larger.

For caller-owned storage, use `GetUniformSize`, `BuildUniform`, and
`TryBuildUniform` on either `Octree` or `Octree<T>`:

```csharp
Span<byte> encoded = stackalloc byte[Octree.GetUniformSize(7u, levels: 5)];
int written = Octree.BuildUniform(7u, levels: 5, encoded);
var view = new OctreeSpan(encoded[..written]);
```

These caller-buffer operations allocate nothing. Insufficient capacity causes
`TryBuildUniform` to return `false`, report zero bytes written, and leave the
destination unchanged.

## Caller-owned and span-backed tree

Use the static sizing/building API with `OctreeSpan` when the storage lifetime is controlled by the caller. The following path uses stack storage throughout:

```csharp
using Tedd.Voxtree;

const int levels = 2;
const int side = 1 << levels;

Span<uint> values = stackalloc uint[side * side * side];
values.Clear(); // Stack storage is not guaranteed to be initialized.
values[(1 * side * side) + (2 * side) + 3] = 42;

int required = Octree.GetRequiredSize(values, levels);
Span<byte> storage = stackalloc byte[required];

if (!Octree.TryBuild(values, levels, storage, out int bytesWritten))
{
    throw new InvalidOperationException("The destination is too small.");
}

// Always exclude unused destination capacity.
var tree = new OctreeSpan(storage[..bytesWritten]);
uint value = tree[1, 2, 3];
```

`GetRequiredSize` calculates the exact encoded length for the supplied values. `Octree.Build(values, levels, destination)` is the throwing caller-buffer alternative and returns the number of bytes written. In both cases, construct the view from `destination[..bytesWritten]`, not the unsliced destination.

When one buffer will serve many volumes, `Octree.GetMaximumSize(levels)` returns a value-independent capacity. This avoids the sizing traversal; each build still reports its exact used length.

`OctreeSpan` does not copy or own its input. The backing bytes must remain alive and unchanged for the entire lifetime of the view. As a `ref struct`, the view is stack-bound: it cannot be boxed, stored in an ordinary class or struct field, captured by a closure, or used across `await` or `yield`.

For pooled or unmanaged buffers, apply the same lifetime rule and return or free the buffer only after the last lookup.

## Existing encoded data

Use `TryCreate` for untrusted or fallible span-backed input:

```csharp
ReadOnlySpan<byte> packet = GetPacket();

if (!OctreeSpan.TryCreate(packet, out OctreeSpan tree) || !tree.IsWellFormed())
{
    return; // Reject malformed or unsupported input.
}

uint value = tree.Get(0, 0, 0);
```

Use `FromEncoded` when an owned copy is required:

```csharp
byte[] packet = File.ReadAllBytes("volume.octree");
Octree tree = Octree.FromEncoded(packet);
```

`FromEncoded` validates the encoding and copies it. `AsSpan()` obtains a zero-copy, stack-bound view over an owned `Octree`. The `Data` property exposes encoded data as read-only memory (`ReadOnlyMemory<byte>` on `Octree`, `ReadOnlySpan<byte>` on `OctreeSpan`).

`CopyTo(Span<uint>)` and `TryCopyTo(Span<uint>)` decode the complete tree in the default XYZ order.

```csharp
var dense = new uint[tree.Count];
tree.CopyTo(dense);
```

Pass `DenseVoxelLayout.Morton` to `CopyTo` or `TryCopyTo` to decode directly into
Morton order. Morton builds reuse scanned uniform runs, and decoding fills
contiguous Morton octants without a linear scratch buffer. See
[dense conversion details](docs/BULK_STREAMING.md#linear-and-morton-indexing) and
the [repeatable before/after benchmarks](src/Tedd.Voxtree.Benchmark/Archive/MortonBefore/README.md).

## Single-channel API summary

| API | Purpose | Allocation behavior |
| --- | --- | --- |
| `new Octree(levels)` | Create an unbuilt owned wrapper | Wrapper allocation only |
| `new Octree(levels, values)` | Build an owned tree | Wrapper plus one encoded `byte[]` |
| `Octree.Build(values)` | Build or rebuild an owned tree | One final encoded `byte[]` |
| `Octree.GetRequiredSize(values, levels)` | Calculate exact caller-buffer capacity | No managed allocation |
| `Octree.GetMaximumSize(levels)` | Calculate reusable worst-case capacity without inspecting values | No managed allocation |
| `Octree.Build(values, levels, destination)` | Build into a caller buffer; return bytes written | No managed allocation |
| `Octree.TryBuild(values, levels, destination, out bytesWritten)` | Non-throwing insufficient-capacity path | No managed allocation |
| `Octree.FromEncoded(data)` | Validate and copy an existing encoding | Wrapper plus one owned `byte[]` |
| `new OctreeSpan(data)` | Create a zero-copy view | No managed allocation |
| `OctreeSpan.TryCreate(data, out tree)` | Attempt to create a zero-copy view | No managed allocation |
| `Get` / `[x, y, z]` | Read a voxel | No managed allocation |
| `TryGet` | Read only when coordinates are valid | No managed allocation |
| `Contains` | Test coordinate bounds | No managed allocation |
| `CopyTo` / `TryCopyTo` | Decode into a caller-provided `Span<uint>` | No managed allocation |

Both representations expose `Levels`, `SideLength`, `Count`, `EncodedLength`, and `Data`. `Octree` also exposes `IsBuilt`; `OctreeSpan` exposes `IsValid` and `IsWellFormed()`. `Octree.MaxLevels` is `9`, and `Octree.FormatVersion` identifies the current byte-format version.

## Area and proximity queries

`Octree` and `OctreeSpan` provide allocation-free spatial queries:

| Method | Behavior |
| --- | --- |
| `Any(box, filter)` | Stops at the first matching voxel |
| `CountMatches(box, filter)` | Counts uniform regions without expanding them |
| `Query(box, filter, destination, out written)` | Writes `VoxelHit` results; returns false if more matches exist |
| `CopyRegionTo(box, destination)` | Decodes only a region into packed X/Y/Z-major values |
| `TryFindNearest(x, y, z, radius, filter, out hit)` | Finds the nearest matching voxel center within an inclusive Euclidean radius |

`VoxelBox` uses inclusive minima and exclusive maxima. Bounds must be inside the
chunk; an empty box produces no matches. Nearest-query centers must be inside
the chunk, and ties resolve by ascending X, then Y, then Z. Region traversal
prunes disjoint octants; nearest traversal also prunes by the closest possible
distance to an octant. Homogeneous regions are handled in bulk.
For tree-backed occupancy boxes of at most four cells, `Any` selects point
lookups to avoid general traversal setup for small support footprints.

`VoxelFilter.Any`, `NonZero`, `EqualTo(value)`, `NotEqualTo(value)`, and
`Masked(mask, expected)` avoid predicate delegates and boxing. A default filter
matches everything, including air. Use `NonZero` only when zero means empty in
the queried channel. For material-dependent collision, maintain a collision
channel or collision bits and query that classification.

```csharp
// Integer cells immediately below a 2-by-2 footprint; Y is the vertical axis.
var feet = new VoxelBox(x, y - 1, z, x + 2, y, z + 2);
bool hasSupport = collisionChannel.Any(feet, VoxelFilter.NonZero);

if (blocks.TryFindNearest(x, y, z, 8, VoxelFilter.EqualTo(waterBlockId), out var water))
{
    // water.X, water.Y, water.Z identify the nearest matching voxel center.
}

Span<VoxelHit> hits = stackalloc VoxelHit[64];
bool complete = blocks.Query(searchBox, VoxelFilter.NonZero, hits, out int written);
// hits[..written] is usable even when complete is false.
```

These queries operate on voxel cells. They do not implement continuous or swept
collision detection. A falling decision must also account for entity bounds,
velocity, collision rules, and neighboring chunks. Use `OctreeWorld.TryAny` for
cross-chunk occupancy checks, or split boxes into local channel queries. Unloaded
world regions remain unknown; the application decides whether to load or defer.
Query and regional decode destinations must not overlap encoded
bytes. Validate untrusted encoded data before spatial queries; malformed input
may leave partial destination output.

## Sparse edits and scheduled repackaging

`DeferredOctreeChunk` and `DeferredOctreeChunk<T>` keep point edits beside an
immutable compressed snapshot. Reads through the owner consult those edits
first. Positions are shared across channels; writing the same position and
channel overwrites its previous value, including explicit zero values.

```csharp
using var edits = new DeferredOctreeChunk(
    chunk, capacity: 256, deferredWritesEnabled: true); // true is the default
edits[0, 1, 2, 3] = 43;
uint current = edits[0, 1, 2, 3];
OctreeChunk updated = edits.Repackage();
```

Capacity is the limit for distinct positions in the current sparse overlay,
independently of channel count. Key and per-touched-channel value buffers are
rented from shared pools at that capacity; untouched channels do not rent value
buffers. On overflow, affected
channels become pooled dense Morton buffers while untouched channels remain in
their encoded form. Shared positions can require more than one affected channel
to be materialized before the sparse table has room.

`MakeHot()` explicitly expands every channel for bulk editing, copies channels
already materialized, and decodes only the remaining channels. It returns a
borrowed `HotOctreeChunk`; finish through the owner's `Repackage()`, and stop
using borrowed spans afterward. The owner remains usable for further edits.
Repackaging encodes dense or sparsely changed channels and shares the untouched
encodings. `GetChunk()`, `CopyBlockTo()`, `SerializedLength`, and
`CopyEncodedTo()` apply every pending representation before exposing complete
content. `PendingPositionCount` reports positions still held sparsely; `IsHot`
is true when any channel is dense.

Set `deferredWritesEnabled: false` to retain the same owner and repackaging API
while promoting to dense Morton storage on the first write. Construction remains
lazy in both modes. The option is fixed for the owner's lifetime and is exposed
through `DeferredWritesEnabled`.

For multiple chunks and a client-scheduled worker, use `DeferredChunkStore` or
`DeferredChunkStore<T>`. All store operations are synchronized; the store owns
its editors and exposes immutable snapshots only.

```csharp
using var edits = new DeferredChunkStore(
    capacity: 256, deferredWritesEnabled: true); // Applies to newly installed chunks.
var address = new ChunkAddress(0, -1, 0, 2);
edits.SetChunk(address, chunk);
edits.Set(address, channel: 0, x: 1, y: 2, z: 3, value: 43);
uint current = edits.Get(address, channel: 0, x: 1, y: 2, z: 3);

ChunkAddress[] pending = edits.GetPendingRepackageChunks();
int processed = edits.Repackage(maxChunks: 4); // May run on a client worker.
OctreeChunk updated = edits.GetChunk(address); // Flushes this chunk if necessary.
world.SetChunk(address, updated); // Publish explicitly into a WorldEntity.
```

Use the store as the authoritative read/write path while edits are pending.
Existing worlds and previously returned snapshots retain their published values
until explicitly replaced. The pending-address copy is advisory and deduplicated;
another operation may repackage or remove an address before it is processed.
Repackaging holds the store lock, so bound each batch to limit stalls. Publication
into a `WorldEntity` requires the application's usual synchronization.

Dispose owners and stores when finished to return pooled sparse and dense edit
buffers. A standalone owner requires exclusive access; disposing it discards
unpublished edits. Pool retention consumes memory even when managed allocation
counters report no new array allocations.

## Repeated checks around moving entities

`OctreeNeighborhoodCache` is a persistent, reusable dense window. Construct it
once with a power-of-two side length, or pass caller-owned `Memory<uint>`.
`OctreeNeighborhoodSpan` provides the same window over `Span<uint>` for stack,
pooled, or unmanaged storage without allocating a wrapper.

```csharp
var neighborhood = new OctreeNeighborhoodCache(side: 8); // 2 KiB voxel buffer.

// Before each query batch:
int refreshed = neighborhood.Update(collisionChannel, entityX, entityY, entityZ);
bool occupied = neighborhood.Get(entityX, entityY - 1, entityZ) != 0;
bool supported = neighborhood.Any(footprintInsideCachedBounds, VoxelFilter.NonZero);
```

Update centers and clamps the window to the chunk. It preserves overlapping cells
with ring indexing and fills only newly exposed slabs. A one-cell axis move of
an 8-cubed window refreshes 64 values; an unchanged window refreshes zero.
Teleports or source replacement refresh the whole window. Rebuilding an owned
`Octree` changes its encoding identity, which Update detects automatically.
Call Update before each query batch: Get/Any deliberately read the last cache
snapshot without consulting the tree.

For a borrowed `OctreeSpan`, pass a revision to
`Update(view, revision, x, y, z)` and change it on every in-place encoding update.
`Invalidate()` forces a refill; `Invalidate(changedBox)` does so only when the
changed region intersects the window. Neither cache form is thread-safe.
Its storage must remain exclusive and alive while in use. Cache bounds must fit
inside one chunk; inspect `Bounds` before issuing cached queries.

Cache capacity costs `4 * side^3` bytes plus wrapper metadata. A cache per worker
or active entity can help repeated local reads, but refresh overhead may exceed
the benefit for one short occupancy test. The benchmark suite includes this cost.
The .NET 10 support benchmark measured roughly 81 ns for a moving four-cell
`Any` check versus 806 ns when maintaining an 8-cubed cache for that check alone.
Repeated reads of compressed neighborhoods did benefit from caching; already
dense data generally did not. See the recorded benchmarks below.

## Channels, block updates, and dynamic entities

Use independent `Octree` instances as channels with the same levels and coordinate
layout, or group them in an `OctreeChunk`. Its dense import/export operates on
all channels in one channel-major buffer; `WithDenseChannel` rebuilds only one
changed channel. The existing UInt32 payload also supports packed bitfields; `Masked`
filters can select collision or material bits without unpacking every channel.

```csharp
const int levels = 5;
const int channels = 4;
var values = new uint[(1 << (levels * 3)) * channels];
var dense = new DenseVoxelBlockSpan(
    values, levels, channels, DenseVoxelLayout.Morton);

dense[channel: 0, x: 1, y: 2, z: 3] = 42; // Material
dense[channel: 1, x: 1, y: 2, z: 3] = 1;  // Collision

OctreeChunk chunk = OctreeChunk.FromDense(
    levels, channels, values, DenseVoxelLayout.Morton);

// Rebuild one channel while sharing every unchanged channel encoding.
dense.GetChannelSpan(3).Fill(12);
chunk = chunk.WithDenseChannel(
    channel: 3, dense.GetChannelSpan(3), DenseVoxelLayout.Morton);

// Retain dense Morton storage during intensive edits, then encode once.
HotOctreeChunk hot = chunk.MarkHot();
hot[channel: 0, x: 1, y: 2, z: 3] = 43;
OctreeChunk snapshot = hot.UnmarkHot();

// Reuse one maximum-capacity packet buffer across chunks with this schema.
var packet = new byte[OctreeChunk.GetMaximumSerializedLength(levels, channels)];
if (!snapshot.TryCopyEncodedTo(packet, out int used))
    throw new InvalidOperationException("Packet buffer is too short.");

// A stack-bound view aliases caller memory and allocates nothing. Construction
// checks the packet envelope; IsWellFormed performs full channel-tree validation.
var packetView = new OctreeChunkSpan(packet.AsSpan(0, used));
if (!packetView.IsWellFormed()) throw new FormatException("Invalid chunk packet.");
uint material = packetView.GetChannel(0).Get(1, 2, 3);

// An owned chunk retains the ReadOnlyMemory packet and allocates channel descriptors.
OctreeChunk restored = OctreeChunk.FromEncoded(packet.AsMemory(0, used));
```

`CopyEncodedTo` is the throwing serialization API; `TryCopyEncodedTo` reports an
undersized reusable destination with `false` and `bytesWritten == 0`.
`OctreeChunkSpan` and `OctreeChunkSpan<T>` provide allocation-free, zero-copy
packet access while their caller-owned bytes remain alive and immutable.
Use `TryCreateValidated` to validate the packet envelope and every voxel tree in
one traversal. Use `EnumerateChannelData` for an allocation-free forward scan of
all encoded channel slices.
`FromEncoded` performs full validation and retains the exact packet, so
`TryGetSerializedData` can expose that contiguous memory without rebuilding it
for legacy voxel-only packets.

Chunk-level side channels store custom data that is not associated with individual
voxels. Each non-negative integer ID addresses one owned byte array. Allocate a
zeroed buffer or copy caller data, then access the owned buffer directly as bytes
or any unmanaged element type:

```csharp
const int navigationId = 100;
chunk.CreateSideChannel(navigationId, byteLength: 16 * sizeof(float));
Span<float> navigation = chunk.GetSideChannel<float>(navigationId);
navigation[0] = 1.5f;

// The source is copied; subsequent access aliases the chunk-owned buffer.
float[] replacement = { 2.0f, 3.0f };
chunk.SetSideChannel(navigationId,
    MemoryMarshal.AsBytes(replacement.AsSpan()).ToArray());
Span<float> current = chunk.GetSideChannel<float>(navigationId);

int firstId = chunk.GetSideChannelId(0); // IDs enumerate in ascending order.
bool removed = chunk.DeleteSideChannel(navigationId);
```

`CreateSideChannel` rejects an existing ID; `SetSideChannel` creates or replaces
it. Creation and replacement accept byte arrays only and always copy them. Size
buffers to an integral number of the native elements requested from
`GetSideChannel<T>`. The side-channel schema, byte order, and type identity
belong to the application.
`WithDenseChannel` and hot-chunk commits copy side channels into the replacement
chunk, so their mutable buffers are not shared.

Packets containing side channels use a directory before the payloads. Each side
entry records its ID, byte size, and absolute payload position. `FromEncoded`
copies side payloads into owned arrays; `OctreeChunkSpan` exposes read-only,
zero-copy side spans. `SerializedLength` includes the directory and payloads.
Use the four-argument `GetMaximumSerializedLength` overload when sizing a reusable
packet buffer for a bounded number of side channels.

Disk-backed worlds accept up to `ChunkStorageOptions.MaximumSideChannelBytes`
additional serialized bytes per chunk; the default is 64 MiB. Direct writes
through a returned side-channel span cannot automatically mark a resident world
entry dirty. Call `SetChunk` again to mark it dirty for `SaveAllChunks`, or call
`SaveChunk` explicitly after the mutation.

| Data | Suggested initial layout |
| --- | --- |
| Block/material ID | Independent channel |
| Collision class/flags | Independent channel or packed material bits |
| Orientation | Separate when sparsely populated or rarely queried |
| Fluid type and amount | Consider packing together when read and updated together |
| Light, temperature, simulation state | Independent channels by update/access pattern |
| Moving entities | Separate mutable spatial hash/grid or dynamic AABB index |

Independent channels preserve homogeneous regions when an unrelated attribute
varies, allow selective reads, and let a fluid update avoid rebuilding the block
channel. Packed attributes reduce traversals when all attributes are always
needed. `SpatialChannels` benchmarks both layouts using identical data; no layout
is universally optimal. Group publication of related channels at the application
level if readers require a consistent multi-channel snapshot.

This is a read-optimized chunk representation. Use `MarkHot()` on an isolated
chunk, or `MarkChunkHot()` on a world, to retain a mutable Morton-ordered dense
representation across repeated edits. `Commit()`/`UnmarkHot()` return a chunk
with immutable voxel encodings; the world-specific commit methods also publish it. Do not
rebuild voxel octrees for entity movement: keep entity IDs, positions, velocity,
and bounds in a separate mutable index and query voxel collision channels for
terrain interaction.

## Bounded sparse worlds

`OctreeWorld` provides a finite coordinate space without allocating a dense
world or a complete chunk-reference grid. Unloaded data remains unknown; known
zero regions and resident chunks collapse independently in its outer octree:

```csharp
using var world = new OctreeWorld(
    levels: 10, chunkLevels: 5, channelCount: 4,
    chunkCapacity: 256, branchCapacity: 2048);

// Generation or storage established that this adjacent chunk-sized region is air.
if (!world.TrySetEmptyRegion(x: 32, y: 0, z: 0, levels: 5))
    throw new InvalidOperationException("Increase branch capacity.");

// LoadChunk uses chunk coordinates; point and query APIs use voxel coordinates.
world.LoadChunk(0, 0, 0, OctreeChunk.Empty(levels: 5, channelCount: 4));
uint material = world.Get(channel: 0, x: 1, y: 2, z: 3);

var box = new VoxelBox(0, 0, 0, 64, 32, 32);
if (!world.TryAny(box, channel: 1, VoxelFilter.NonZero, out bool occupied))
{
    // The region contains unloaded data, so a negative answer is inconclusive.
}

// This block crosses from the resident chunk into the known-empty region.
var allChannels = new uint[(1 << (5 * 3)) * world.ChannelCount];
world.CopyBlockTo(16, 0, 0, levels: 5, allChannels, DenseVoxelLayout.Morton);
```

`GetRegion` reports `Unloaded`, `Empty`, or `Loaded`. `QueryRegions`
exports a caller-buffer manifest, and `TryLoadRegion` imports or translates it:

```csharp
var bounds = new VoxelBox(0, 0, 0, 128, 128, 128);
var manifest = new OctreeWorldRegion[1 + 7 * world.BranchCount];
if (!world.QueryRegions(bounds, manifest, out int regionCount))
    throw new InvalidOperationException("Manifest capacity is insufficient.");

using var destination = new OctreeWorld(
    levels: 16, chunkLevels: 5, channelCount: 4,
    chunkCapacity: 256, branchCapacity: 4096);

foreach (var region in manifest.AsSpan(0, regionCount))
{
    if (!destination.TryLoadRegion(region, offsetX: 2048))
        throw new InvalidOperationException("Destination capacity is insufficient.");
}
```

Capacity can be provisioned internally or supplied as exclusive caller-owned
memory. After construction, normal operations allocate no managed memory apart
from synchronization warmup and contention paths:

```csharp
const int branches = 2048;
const int chunkSlots = 256;
var workspace = new int[
    OctreeWorld.GetRequiredWorkspaceLength(branches, chunkSlots)];
var chunks = new OctreeChunk?[chunkSlots];

using var world = new OctreeWorld(
    levels: 10, chunkLevels: 5, channelCount: 4,
    workspace, chunks, branchCapacity: branches);
```

Use `initiallyEmpty: true` only when the complete world is known to contain
zeros in every channel. It is an assertion about data, not an unloaded-data
policy. The generic `OctreeWorld<T>` mirrors this API.

## Tree64 GPU 64-tree, raycasting, and Format v2

`Tree64`, `Tree64<T>`, `Tree64Span`, and `Tree64Span<T>` encode a cubic voxel
channel as a `4×4×4` branching 64-tree with 64-bit occupancy bitmasks designed
for real-time CPU and GPU (Vulkan/DX12 SSBO) ray-tracing.

### Direct-buffer conversion, reusable scratch & `ConvertBatch`

`Tree64FullConverter` and `Tree64ShellConverter` (6- or 26-connected AVX2
bitwise shell culling) stream directly from `Octree`/`OctreeSpan` (v1 or v2) or
any of the eight `DenseVoxelLayout` dense orders into caller-owned `Span<uint>`
or `Span<byte>` buffers (such as mapped GPU staging buffers) with zero
intermediate copies:

```csharp
using var scratch = new Tree64ConverterScratch<uint>();
var options = new Tree64BuildOptions
{
    MaxDegreeOfParallelism = 1,          // Single-threaded per chunk when outer-parallelizing
    FormatVersion = Tree64FormatVersion.V2 // Opt-in cache-line-aligned v2 (V1 is default)
};

// Zero-allocation steady-state conversion directly into a mapped GPU word buffer:
Span<uint> gpuWords = GetMappedStagingBuffer();
bool ok = Tree64ShellConverter.TryConvert(
    sourceOctree, gpuWords, out int wordsWritten,
    Tree64ShellConnectivity.SixConnected, scratch, options);

// Outer-parallel batch conversion across many chunks (1 chunk per physical core, no inner barriers):
Tree64<uint>[] chunks = Tree64FullConverter.ConvertBatch(octreeBatch, Tree64BuildOptions.FormatV2);

// Zero-allocation Tree64 -> Octree v2 conversion:
Span<byte> octreeBuf = new byte[Octree<uint>.GetMaximumSize(levels)];
tree64.TryToOctree(octreeBuf, out int octreeBytes);
```

### Parallel top-down builders, `ITree64FastSampler<T>` & `ITree64BatchSampler<T>`

For procedural terrain or signed-distance fields without materializing a dense
buffer, use `BuildTopDownParallel` (which copies value samplers per worker),
implement `ITree64FastSampler<T>` to prune uniform/empty subcubes in O(1) and
emit pre-compacted leaf values, or implement `ITree64BatchSampler<T>` to
evaluate full `4×4×4` leaf bricks in straight-line SIMD directly into the
codec's AVX2 leaf compressor with zero-BFS parallel Format v2 emission:

```csharp
var terrain = new Tree64<ushort>(levels: 6);
terrain.BuildTopDownFastParallel(new MyFastTerrainSampler());

var procedural = new Tree64(levels: 6);
procedural.BuildTopDownBatchParallel(new MySimdBatchSampler(), Tree64BuildOptions.FormatV2);
```

### Zero-dependency GLSL 4.60 GPU compute shaders (`Tree64GpuShaders`)

`Tree64GpuShaders` exports eight self-contained GLSL 4.60 `std430` compute
shaders (Vulkan / OpenGL / WebGPU) operating directly on Binary Format v2
`uint` `Tree64` storage buffers with 100% CPU parity (verified on RTX 4090):

- **Decode:** `DecodeV2ToDenseLinearGlsl` and `DecodeV2ToBrick4x4x4Glsl`
- **3-pass dense `64³` build:** `BuildV2Dense64Pass1BricksGlsl` → `BuildV2FromBricks64Pass2PackGlsl` → `BuildV2Dense64Pass3ScatterValuesGlsl`
- **3-pass procedural `64³` build (zero dense VRAM):** `BuildV2ProceduralSphere64Pass1Glsl` → `BuildV2FromBricks64Pass2PackGlsl` → `BuildV2ProceduralSphere64Pass3ScatterValuesGlsl`
- **Batched hierarchical DDA raycast:** `RaycastV2BatchGlsl` (32 B `Tree64GpuHit` outputs)
- **SSBO layout constants & helpers:** `FormatV2HeaderWordCount`, `Build64BrickMetaBytesPerChunk`, `Build64BrickValOffsetBytesPerChunk`, `RayRecordByteSize`, `RayHitRecordByteSize`, `GetEncodedByteLengthV2UInt32`, and `GetEncodedWordCountV2UInt32`.

See the [GPU Compute Shaders documentation](https://tedd.no/Tedd.Voxtree/docs.html#gpu-shaders) for bindings, push constants, and dispatch dimensions.

### Batched queries, trusted wrappers & `Brick4x4x4`

```csharp
// O(1) header-only trusted wrappers for engine-owned / pre-validated GPU buffers:
var trustedSpan = Tree64Span.CreateTrusted(gpuWords[..wordsWritten]);
var ownedZeroCopy = Tree64.FromTrustedBuffer(encodedBytes); // Or FromTrustedMemory(readOnlyMemory)

// Coherent/interleaved batch point queries & AABB-pruned sparse sub-box extraction:
trustedSpan.GetBatch(xs, ys, zs, outValues);
trustedSpan.CopyRegion(minX: 16, minY: 8, minZ: 16, sizeX: 16, sizeY: 16, sizeZ: 16, subBox);

// 8-wide AVX2 AABB-culled parallel batch raycasting (AoS Vector3 or SoA float spans):
int hitsFound = trustedSpan.RaycastBatch(origins, directions, maxDistance: 256f, hits, hitMask);

// Zero-transpose AVX2 decode/build using native 4x4x4 brick layout:
var brickBuf = new uint[trustedSpan.Count];
trustedSpan.CopyTo(brickBuf, DenseVoxelLayout.Brick4x4x4);
```

### Incremental edits (`WithVoxel`, `WithBrick4x4x4`, `MutableTree64<T>`, `TryFlushInPlace`)

- **Immutable surgical edits:** `tree.WithVoxel(x, y, z, value)` and
  `tree.WithBrick4x4x4(bx, by, bz, brick64)` update only the root-to-leaf path
  using direct single-copy splices across both Format v1 and Format v2 without
  rebuilding untouched subtrees.
- **Dirty-brick mutable staging & in-place GPU buffer patching:**
  `MutableTree64<T>` / `MutableTree64` keeps a `Brick4x4x4` grid with a
  `ulong[]` dirty-brick bitmap so `Set` / `SetBrick4x4x4` run in O(1),
  `TryFlush(...)` re-encodes only modified bricks with zero steady-state
  allocations across all TFMs (both Format v1 and Format v2), and
  `TryFlushInPlace(buffer, ref written, options)` patches only modified bricks
  directly inside an existing GPU staging buffer in ~774 ns (`0 B/op`) when the
  brick value layout is unchanged (falling back seamlessly to full `TryFlush` on
  structural splits/collapses):

```csharp
using var editable = new MutableTree64(sourceTree);
int wordsWritten = 0;

// Initial flush populates the caller-owned GPU staging buffer (Format v2):
editable.TryFlushInPlace(gpuWords, ref wordsWritten, Tree64BuildOptions.FormatV2);

// Subsequent value-only edits patch modified bricks in place (~774 ns, 0 B/op):
editable[12, 24, 36] = 7u;
editable.SetBrick4x4x4(bx: 1, by: 2, bz: 3, brick64);
editable.TryFlushInPlace(gpuWords, ref wordsWritten, Tree64BuildOptions.FormatV2);
```

### Binary Format v2 (`Tree64FormatVersion.V2`)

Format v1 (24-byte unified nodes) remains the default for 100% compatibility.
Selecting `Tree64BuildOptions.FormatV2` emits a 32-byte header, 32-byte
cache-line-aligned internal nodes (2 per 64 B line, zero splits), 16-byte
cache-line-aligned leaf nodes (4 per 64 B line, **~31% smaller node buffer**),
and 16-byte-aligned values. Every `Tree64` / `Tree64Span` query, validator,
converter, `WithVoxel`, and `MutableTree64` auto-dispatches transparently on
both v1 and v2 headers (`EncodingVersion`, `InternalNodeCount`,
`LeafNodeCount`) — and as of `3.5.0`, Format v2 is **faster than Format v1**
across `IsWellFormed` (**1.83×**), `CopyTo(LinearZYX)` (**1.38×**), `WithVoxel`
(**1.14×** and 14.8 KB smaller), `CopyTo(Morton)` (**1.06×**), `ToOctree`
(**1.05×**), and `TryFlushInPlace` (`774 ns` vs `806 ns`).

## Validation and errors

- Single-channel/chunk levels outside `0..9` throw `ArgumentOutOfRangeException`; world levels range from the configured chunk depth through `20`.
- A dense source length other than `(1 << levels)^3` throws `ArgumentException`; partial volumes are not accepted.
- `Get` and the indexer require each coordinate to be in `[0, SideLength)`, otherwise they throw `ArgumentOutOfRangeException`. `TryGet` returns `false` for an out-of-range coordinate, and `Contains` reports whether the coordinate is in range.
- Calling `Get`, `CopyTo`, or `AsSpan` on an unbuilt owned `Octree` throws `InvalidOperationException`. Check `IsBuilt` when its state is uncertain.
- `TryBuild` returns `false` with `bytesWritten == 0` when the destination is too small. The throwing caller-buffer `Build` throws `ArgumentException`.
- `TryCopyTo` returns `false` when its destination contains fewer than `Count` values; `CopyTo` rejects insufficient capacity.
- `OctreeSpan.TryCreate` returns `false` for a malformed or unsupported header. The `OctreeSpan` constructor throws `FormatException` for the same header failure.
- Header validation alone does not traverse the encoded structure. Use `IsWellFormed()` before querying untrusted data; `Octree.FromEncoded` performs full structural and primitive-encoding validation and throws `FormatException` for malformed or unsupported input.

The `Try*` methods avoid exceptions only for their documented routine failure conditions. They do not suppress programmer errors such as invalid levels or an incorrectly sized dense source.

Source values and encoded build destinations must not overlap. Encoded input and dense decode destinations must likewise not overlap; `TryCopyTo` returns `false` and `CopyTo` throws `ArgumentException`. If `TryBuild` fails for insufficient capacity, bytes in the attempted destination are unspecified even though `bytesWritten` is zero.

## Memory and format characteristics

- The representation is one contiguous byte sequence rather than a graph of heap-allocated node objects.
- Homogeneous regions collapse into value leaves. The encoded size therefore depends on the spatial distribution of values, not only the voxel count.
- If the tree form would not beat direct storage, the encoder selects a dense payload. Consequently, `GetMaximumSize(levels)` is `2 + (4 * Count)` bytes and the encoded representation never exceeds that bound.
- Offsets are stored inside the encoding; there are no process-local pointers. Encoded data may be copied or persisted as bytes.
- Dense payloads are persisted in little-endian `UInt32` order; access remains portable across machine endianness.
- The encoding carries a format version independent of the package version. `Octree.FormatVersion` is 1 and `Octree<T>.FormatVersion` is 2.
- Consumers must treat `Data` and external backing storage as immutable while a tree is being read. Mutating encoded bytes invalidates the view and can corrupt subsequent lookups.

The package 2.0 encoding contract is not compatible with the archived package
1.x encoding. Generic format 2 and the current non-generic `UInt32` format 1
are also intentionally distinct. Validate persisted data before use and rebuild
incompatible data from its dense source.

## Concurrency and L3-aware adaptive parallelism

`OctreeWorld` synchronizes reads using 64 cache-line-padded reader lock stripes
combined with optimistic lock-free SeqLock point reads, and serializes writes
with an exclusive write lock. Uncontended and multi-threaded reads avoid shared
cache-line bouncing across cores and CCDs while preserving consistent snapshots
and exact `LockRecursionException` semantics. Use batches for consistency across
several calls and to amortize synchronization:

```csharp
using (world.BeginReadBatch())
{
    uint material = world.Get(0, x, y, z);
    uint collision = world.Get(1, x, y, z);
    // Both values come from the same world state; other readers can proceed.
}

// Build immutable replacement chunks before entering the write batch.
using (world.BeginWriteBatch())
{
    world.LoadChunk(0, 0, 0, firstReplacement);
    world.LoadChunk(1, 0, 0, secondReplacement);
    // Reads are also permitted here. Other threads wait until disposal.
}
```

For one active chunk, `CommitHotChunk` performs Morton-to-octree encoding before
acquiring its write lock and then publishes only if the source snapshot is still
current. For atomic publication of several hot chunks, call `Commit()` on each
editor before entering a short write batch, then call `CommitHotChunk` inside it.
Readers continue seeing the previous immutable snapshots until publication.

Batches are synchronous, stack-only scopes. Dispose on the creating thread in
reverse acquisition order; do not copy them or hold them across `await`.
Compatible batches may nest. Writing from a read batch throws
`LockRecursionException`; begin a write batch for read-modify-write work.
Successful changes persist if a later operation fails: batches provide exclusion,
not rollback. `Revision` still advances per successful change. Keep batches short.
Dispose a world after all its workers and batches have finished.

`Octree` uses lock-free immutable publication: concurrent builds and reads are
safe when each build source is stable. The last build to publish wins. Capture
`AsSpan()` once for several reads of the same encoding. `OctreeChunk` keeps its
voxel encodings immutable, while its optional side-channel buffers are mutable and
exclusively owned. A chunk returned by `TryGetChunk` remains usable after replacement
or eviction. Borrowed bytes and caller-owned workspace must
retain their documented immutability and lifetime. Hot chunks, mutable dense
views, and neighborhood caches remain exclusive per-worker resources.

The [synchronization benchmark](src/Tedd.Voxtree.Benchmark/Results/2026-09-05-threading/README.md)
measured 26.1 ns per individual world read versus 19.9 ns in 1,024-operation read
batches on .NET 10 / Ryzen 9 5950X, with zero warm-path allocation. These are
uncontended measurements; batch size and writer latency remain workload-dependent.

`Octree.CreateLookup()` captures an immutable UInt32 point-lookup snapshot.
Compressed nodes use nine 32-bit words each (36 bytes) so reads can follow child
indexes directly. Compilation validates the source and allocates the index once;
dense snapshots share the source encoding and uniform snapshots retain one value.
Use `StorageBytes` to inspect retained payload size, excluding CLR object headers.
The snapshot supports concurrent reads and continues returning its captured values
after the source octree is rebuilt. For a chunk channel, use
`chunk.GetChannel(0).CreateLookup()`; this span API copies dense input so its
backing storage can be reused after compilation. Dense channel spans remain
suitable when contiguous scans or edits justify expanding every voxel.

For dirty-block coalescing and publication scheduling, see
[threading and deferred updates](docs/BULK_STREAMING.md#threading-and-deferred-updates).

### Hardware topology discovery and dynamic load adaptation

Bulk parallel operations (`Octree` `levels >= 6` build/decode, multi-channel
`OctreeChunk.FromDense`/`CopyBlockTo`, `DenseVoxel.Convert`, `OctreeWorld`
cross-chunk `CopyBlockTo`/`TryCountMatches`, `DeferredChunkStore.Repackage`,
and `WorldEntity.SaveAllChunks`) execute on a persistent zero-allocation worker
pool guided by runtime CPU topology discovery:

- `VoxelHardwareTopology.Current` discovers physical cores, SMT siblings, hybrid
  P/E-core efficiency classes, asymmetric L3 cache sizes (e.g. dual-CCD X3D),
  and last-level (L3) cache domains via Windows
  `GetLogicalProcessorInformationEx(RelationCache)` / `RelationProcessorCore`
  (intersected with `GetProcessAffinityMask` and supporting >64-CPU processor
  groups) or Linux `/sys/devices/system/cpu`.
- When `BitOperations.PopCount(lastL3Mask) >= shardCount`, shard workers are
  confined to the **last L3 cache domain**, avoiding Core 0 DPC/IRQ jitter and
  cross-CCD Infinity Fabric coherence bouncing. Larger jobs spill cleanly to
  earlier L3 domains (keeping Core 0 last).
- Under `VoxelThreadPlacementMode.Adaptive` (the default) with
  `VoxelParallelOptions.DynamicLoadAdaptation = true`, sustained contention or
  helper starvation on the confined L3 domain dynamically widens worker affinity
  across all available L3 domains (`VoxelParallelOptions.IsDynamicallyWidened`)
  and contracts back with hysteresis once external load subsides.
- Set `VoxelParallelOptions.MaxDegreeOfParallelism = 1` to force strictly
  single-threaded inline execution, or adjust `VoxelParallelOptions.PlacementMode`
  (`Adaptive`, `LastL3Confined`, `FirstL3Confined`, `Unpinned`).

```csharp
var topology = VoxelHardwareTopology.Current;
if (topology.TryGetLastL3Confinement(shardCount: 8, out ushort group, out ulong mask))
{
    // Confined to the last L3 domain (e.g. CCD1 0xFFFF0000 on a dual-CCD Ryzen 9 5950X).
}

VoxelParallelOptions.PlacementMode = VoxelThreadPlacementMode.Adaptive;
VoxelParallelOptions.DynamicLoadAdaptation = true;
```

## 3.5.0 Tree64 performance benchmarks

Measured with DotNetLab across **10 independent fresh-process randomized blocks**
on an AMD Ryzen 9 5950X (16 physical cores / 32 logical threads, 2× 32 MiB L3
CCDs, Windows x64, `.NET 11.0.1` Release, `affinity_mode: "none"`, independent
oracle validation on every scenario).

### Round 2 (`3.4.0 → 3.5.0`) `TryFlushInPlace`, Format v2 parity & SIMD/L3 gains (0 regressions)

| Workload | Baseline (`3.4.0` / `TryFlush`) | `3.5.0` (mean) | Speedup | Alloc Δ / op |
| --- | ---: | ---: | ---: | ---: |
| `MutableTree64.TryFlushInPlace` V2 vs V2 `TryFlush` (16 edits, `64³`) | 9.39 µs | **774.2 ns** | **12.13×** (**81×** vs V2 `TryBuild`, **126×** vs `3.4.0` V2 `TryBuild`) | **0 B** |
| `MutableTree64.TryFlushInPlace` V1 vs V1 `TryFlush` (16 edits, `64³`) | 9.40 µs | **806.3 ns** | **11.65×** (**>128×** vs `3.3.0` Dense build) | **0 B** |
| Format v2 `CopyTo(LinearZYX)` (`64³`, SSE2 4×4 transpose + parallel) | 249.9 µs | **38.5 µs** | **6.50×** (**1.38×** faster than Format v1) | 0 B |
| Format v2 `CopyTo(Morton)` (`64³`, AVX2 4×4×4 transpose + parallel) | 151.0 µs | **26.3 µs** | **5.74×** (**1.06×** faster than Format v1) | 0 B |
| Format v2 `ToOctree` (`64³`, direct `ITree64OctreeReader` + L3 fusion) | 554.5 µs | **97.9 µs** | **5.66×** (**1.05×** faster than Format v1) | 0 B |
| Format v2 `MutableTree64.TryFlush` (16 edits, `64³`, direct emitter) | 61.2 µs | **11.2 µs** | **5.46×** (**5.71×** vs V2 `TryBuild`) | **0 B** |
| Format v2 `WithVoxel` (`64³`, direct single-copy splice) | 142.9 µs | **49.8 µs** | **2.87×** (**1.14×** faster than Format v1) | **-491.8 KB** |
| `GetBatch` coherent (`64³`, 4-wide SIMD + `shift==2` parent cache) | 31.9 µs | **15.1 µs** | **2.12×** (**~3.2×** vs scalar `Get`) | 0 B |
| `Dense Morton → Tree64` Full `uint` (`64³`, Last-L3 CCD confinement) | 65.0 µs | **39.0 µs** | **1.66×** (**2.79×** vs `3.3.0`) | 0 B |
| `Dense ZYX → Tree64` Full `uint` (`64³`, Last-L3 CCD confinement) | 92.7 µs | **57.5 µs** | **1.61×** | 0 B |
| Format v2 `Tree64.Build` (`64³`, parallel Pass 3 value slab) | 97.7 µs | **68.4 µs** | **1.43×** | 0 B |
| `Octree v1 → Tree64` Full `uint` (`64³`, Last-L3 CCD confinement) | 79.2 µs | **57.0 µs** | **1.39×** (**2.11×** vs `3.3.0`) | 0 B |
| `GetBatch` random (`64³`, AVX2 bounds + unswitched 4-way MLP) | 34.0 µs | **27.5 µs** | **1.24×** (**1.65×** vs scalar `Get`) | 0 B |
| `RaycastBatch` SoA / AoS (512 rays, Dynamic PGO + `InlineArray(4)`) | 9.7–9.8 µs | **8.2–8.4 µs** | **1.17–1.18×** (**~4.5×** vs scalar `Raycast`) | 0 B |

### Cumulative core Tree64 GPU-tree & converter optimizations (`3.3.0` → `3.5.0`, 0 regressions)

| Workload | 3.3.0 (mean) | 3.5.0 (mean) | Speedup | Alloc Δ / op |
| --- | ---: | ---: | ---: | ---: |
| `Tree64.CopyTo` Dense (`64³`, ~121 GB/s) | 470.1 µs | **8.66 µs** | **54.28×** | 0 B |
| `Tree64.Build` coarse LOD (`64³`) | 1.350 ms | **49.9 µs** | **27.06×** | 0 B |
| `Tree64.CopyTo` `LinearZYX` / `Morton` / `Linear` (`64³`, AVX2/SSE2) | 658.8–779.1 µs | **36.0–40.1 µs** | **18.28–19.45×** | 0 B |
| `Tree64Span.IsWellFormed` (`64³`, iterative 64-bit bitset) | 247.7 µs | **16.9 µs** | **14.64×** | 0 B |
| `Tree64.ToOctree` (`64³`, direct v2 fusion + L3 parallel) | 894.6 µs | **131.1 µs** | **6.82×** (**8.39×** cycles) | 0 B |
| `Tree64.Raycast` Dense (`32³`, mirrored SSE + Dynamic PGO) | 5.54 µs | **1.94 µs** | **2.85×** | 0 B |
| `Dense Morton → Tree64` Full `uint` (`64³`) | 106.3 µs | **38.1 µs** | **2.79×** | 0 B |
| `Octree v1 → Tree64` Shell6 wide `uint` (`64³`) | 351.2 µs | **145.0 µs** | **2.42×** | 0 B |
| `Tree64.Raycast` Tree (`64³`, LZCNT LCA + `InlineArray(4)` + PGO) | 14.05 µs | **5.92 µs** | **2.37×** | 0 B |
| `Dense Linear → Tree64` Full `uint` (`64³`) | 103.5 µs | **48.8 µs** | **2.12×** | 0 B |
| `Octree v1 → Tree64` Full `uint` (`64³`) | 112.9 µs | **53.6 µs** | **2.11×** | 0 B |

### High-throughput Tree64 public APIs & Format v2 (`3.4.0`–`3.5.0`)

| API / Feature | Baseline API | `3.5.0` API | Speedup | Alloc Δ / op |
| --- | ---: | ---: | ---: | ---: |
| `Tree64.FromTrustedBuffer` vs `FromEncoded` (`64³`) | 88.8 µs | **288.3 ns** | **308.02×** | **-561.4 KB** |
| `MutableTree64.TryFlushInPlace` V2 vs `3.4.0` V2 `TryBuild` (`64³`) | 97.7 µs | **774.2 ns** | **126.2×** (**12.13×** vs V2 `TryFlush`) | **0 B** |
| `Tree64Span.CreateTrusted` + `Get` vs `new Tree64Span` (`64³`) | 13.0 µs | **195.6 ns** | **66.63×** | 0 B |
| `BuildTopDownFastParallel` / `BuildTopDownParallel` (`64³`) | 364.5–376.7 µs | **49.1–56.5 µs** | **6.66–7.42×** | 0 B |
| `CopyRegion` (`16³` sub-box in `64³`) vs full `CopyTo` | 42.1 µs | **7.0 µs** | **6.01×** | 0 B |
| `MutableTree64.TryFlush` V2 (16 edits, `64³`) vs V2 `TryBuild` | 62.9 µs | **11.0 µs** | **5.71×** | **0 B** |
| `Tree64.WithVoxel` (`64³`, direct-splice) vs decode+rebuild | 233.7 µs | **46.7–52.5 µs** | **4.45–5.00×** | **-139.7–154.5 KB** |
| `RaycastBatch` AoS / SoA (512 rays, AVX2 AABB cull + parallel + PGO) | 37.6–37.7 µs | **8.2–8.4 µs** | **~4.5×** | 0 B |
| `GetBatch` coherent (`64³`, SIMD4 + `shift==2` cache) vs scalar `Get` | 48.9 µs | **15.1 µs** | **~3.2×** | 0 B |
| `Tree64FullConverter.ConvertBatch` (16 × `64³`) | 3.162 ms | **1.151 ms** | **2.75×** | **-8.42 MB** |
| `Tree64ShellConverter.ConvertBatch` (16 × `64³`) | 1.713 ms | **820.6 µs** | **2.09×** | **-2.89 MB** |
| Format v2 `IsWellFormed` vs Format v1 (`64³`, ~31% smaller nodes) | 13.4 µs | **7.3 µs** | **1.83×** | 0 B |
| `GetBatch` random (`64³`, AVX2 bounds + unswitched) vs scalar `Get` | 44.0 µs | **26.7 µs** | **1.65×** | 0 B |
| `Tree64.CopyTo` `Brick4x4x4` vs `Linear` (`64³`) | 28.8 µs | **17.9 µs** | **1.61×** | 0 B |
| `Tree64.TryToOctree` vs `ToOctree` (`64³`) | 100.0 µs | **82.6 µs** | **1.21×** | **-194 KB → 0 B** |

Full confirmatory datasets: [`site/benchmarks/voxtree-3.5.0.csv`](site/benchmarks/voxtree-3.5.0.csv) ([3.4.0 archive](site/benchmarks/voxtree-3.4.0.csv)).

## 3.2.0 performance benchmarks

Measured with DotNetLab across **10 independent fresh-process randomized blocks**
comparing clean baseline `3.0.1` (`e353bd2`) against `3.2.0` on an
AMD Ryzen 9 5950X (16 physical cores / 32 logical threads, 2× 32 MiB L3 CCDs,
Windows x64, `.NET 11.0.1` Release, `affinity_mode: "none"`, independent oracle
validation on every scenario). All **26/26** scenarios improved with **zero
regressions** (`p ≤ 0.0037` across every workload):

| Workload | 3.0.1 (mean) | 3.2.0 (mean) | Speedup | Alloc Δ / op |
| --- | ---: | ---: | ---: | ---: |
| `DeferredChunkStore.Repackage` (64 dirty 32³ 4-ch chunks) | 101.436 ms | 1.299 ms | **78.09×** (117.3× quiet¹) | **-98.1%** (-3.21 MB) |
| `DeferredChunkStore.Repackage` (1 dirty 32³ 4-ch chunk) | 2.165 ms | 34.6 µs | **62.61×** | -152 B |
| `OctreeWorld.Get` 16-thread concurrent reads (32,768 reads) | 6.104 ms | 0.154 ms | **39.73×** (42.2× geom / ~65× quiet¹) | 0 B |
| `OctreeWorld.Get` 8-thread concurrent reads (32,768 reads) | 4.621 ms | 0.238 ms | **19.41×** | 0 B |
| `OctreeChunk.FromDense` 8 channels × 32³ | 4.609 ms | 0.253 ms | **18.25×** (22.2× geom / ~81× quiet¹) | **-87.2%** (-87.0 KB) |
| `DeferredChunkStore` 16-thread concurrent `Set` + `Get` | 1.775 ms | 0.102 ms | **17.46×** | 0 B |
| `DenseVoxel.Convert` 128³ Linear XYZ → Linear XZY | 3.302 ms | 0.198 ms | **16.64×** (84.5 GB/s; 187 GB/s L3¹) | 0 B |
| `OctreeChunk<byte>.FromDense` 8 channels × 32³ | 5.579 ms | 0.403 ms | **13.84×** | **-87.2%** (-84.9 KB) |
| `OctreeWorld.CopyBlockTo` 64³ × 4 channels (cross-chunk) | 9.927 ms | 0.794 ms | **12.51×** | 0 B |
| `DeferredChunkStore` 8-thread concurrent `Set` + `Get` | 1.524 ms | 0.126 ms | **12.06×** | 0 B |
| `OctreeChunk.CopyBlockTo` 8 channels × 32³ | 2.655 ms | 0.225 ms | **11.81×** (15.0× geom) | 0 B |
| `OctreeChunk.FromEncoded` 8 channels × 32³ (parallel SWAR validation) | 592.8 µs | 55.4 µs | **10.70×** (11.9× geom / 23.9× quiet¹) | **-28.2%** (-88 B) |
| `Octree<byte>.Build` 128³ Linear (`levels = 7`) | 11.211 ms | 1.155 ms | **9.71×** (10.3× geom / 14.4× cycles) | 0 B |
| `Octree` build 128³ Morton (`levels = 7`) | 6.482 ms | 0.688 ms | **9.42×** (10.0× geom / 2.16× vs 3.1²) | 0 B |
| `Octree` build 128³ Linear (`levels = 7`) | 19.543 ms | 2.296 ms | **8.51×** (10.8× geom / 1.39× vs 3.1²) | 0 B |
| `Octree.CopyTo` 128³ Linear (`levels = 7`) | 2.867 ms | 0.360 ms | **7.97×** | 0 B |
| `OctreeWorld` 14 readers + 2 writers concurrent mixed | 2.316 ms | 0.300 ms | **7.73×** (14.7× geom) | 0 B |
| `WorldEntity.SaveAllChunks` 16 dirty 32³ 4-ch chunks (Zstd) | 33.230 ms | 4.347 ms | **7.65×** | **-96.6%** (-1.94 MB) |
| `DenseVoxel.Convert` 128³ Linear XYZ → Morton | 1.371 ms | 0.181 ms | **7.56×** (92.5 GB/s) | 0 B |
| `Octree.CopyTo` 128³ Morton (`levels = 7`) | 3.813 ms | 0.558 ms | **6.84×** | 0 B |
| `Octree<byte>.CopyTo` 128³ Morton (`levels = 7`, trusted 64-way) | 3.552 ms | 0.523 ms | **6.79×** (7.2× geom / ~20× quiet¹) | 0 B |
| `WorldEntity.Get` 4,096 lookups across 12 chunks | 165.3 µs | 46.1 µs | **3.59×** | 0 B |
| `Octree.CountMatches` 128³ masked filter | 534.6 µs | 209.7 µs | **2.55×** (3.57× geom / ~14.6× quiet¹) | 0 B |
| `OctreeWorld.TryCountMatches` 128³ (64 chunks) | 1.540 ms | 0.611 ms | **2.52×** (1.71× vs 3.1²) | 0 B |
| `Octree.Get` 8,192 random point reads (32³ tree) | 576.0 µs | 336.4 µs | **1.71×** | 0 B |
| `OctreeLookup.Get` 8,192 random reads (32³ lookup) | 133.7 µs | 105.2 µs | **1.27×** (`p = 1.27e-05`) | 0 B |

¹ *Host-load context:* The 10-block confirmatory batches ran while external background processes held ~20–50% host CPU (`host_quietness_score: 40–55/100`), throttling multi-core candidate runs more than single-threaded `3.0.1` baselines. On quieter DotNetLab runs of the same optimizations, `DeferredChunkStore.Repackage(64)` reached **117.3×** (`715.3 µs`), `OctreeChunk.FromDense` reached `52.4 µs` (**~81×**), `OctreeWorld.Get` 16T reached `97.8 µs` (**~65×**), `Octree` 128³ Linear build reached `366.2 µs` (**~50×**), `Octree` 128³ Morton build reached `219.0 µs` (**~30×**), `OctreeChunk.FromEncoded` reached `24.8 µs` (**23.9×**), `Octree<byte>.CopyTo` reached `175.8 µs` (**~20.2×**), and `Octree.CountMatches` 128³ masked reached `33.6 µs` (**~14.6×**).
² *Head-to-head `3.1.0` vs `3.2.0`:* In matched DotNetLab comparisons against `3.1.0` under identical host conditions, `3.2.0` improved `OctreeChunk.FromEncoded` by **13.50×** (`624 µs → 46.3 µs`, `p = 1.66e-10`), `Octree<byte>.CopyTo` by **5.62×–12.52×**, `Octree<byte>.Build` by **4.05×–12.65×**, `Octree` 128³ Morton build by **2.16×** (`478 µs → 221 µs`, `p = 0.00036`), `OctreeWorld.TryCountMatches` by **1.71×**, `Octree` 128³ Linear build by **1.39×**, `DeferredChunkStore` 16T by **>10×**, and `DeferredChunkStore.Repackage` by **~1.8×–3.9×**. Full CSV datasets: [`site/benchmarks/voxtree-3.2.0.csv`](site/benchmarks/voxtree-3.2.0.csv) ([3.1.0 archive](site/benchmarks/voxtree-3.1.0.csv)).

**L3 placement, tail latency, and dynamic load adaptation (Ryzen 9 5950X, 2× 32 MiB L3):**
- **8-shard `OctreeChunk.FromDense` tail latency (`N = 150`):** `LastL3Confined` (CCD1 `0xFFFF0000`) achieved mean `343.0 µs` (**-21.1%** vs `Unpinned` `434.6 µs`), p95 `422.4 µs` (**-28.3%** vs `589.2 µs`), and p99 `936.9 µs` (**-29.5%** vs `1,329.7 µs`). `Adaptive` (default) achieved p50 `316.5 µs` and **p95 `353.1 µs` (-40.1% vs `Unpinned`, -22.0% vs `FirstL3Confined`/Core 0 `452.6 µs`)**.
- **Single-L3 vs cross-CCD bandwidth (`DenseVoxel.Convert` XZY 128³, 16 MiB working set, `N = 60`):** Confining up to `PopCount(lastL3Mask)` (16) threads inside CCD1 reached `p50 = 97.9 µs` (**171.4 GB/s**), scaling to `89.8 µs` (**186.8 GB/s**) on 32T spillover (`Adaptive`: `107.1 µs` / `156.7 GB/s` at 16T, `106.0 µs` / `158.3 GB/s` at 32T).
- **Loaded-host dynamic widening:** Under 16 `AboveNormal` co-tenant threads saturating CCD1, `Adaptive` automatically triggered `IsDynamicallyWidened = true` (spreading across both CCDs) and contracted back to CCD1 (`IsDynamicallyWidened = false`) after load subsided.

## Fluid snapshot performance

Reading and publishing a seven-chunk batch took **30.7% less time** on a
Ryzen 9 5950X running .NET 11.0.1 on Windows x64. Each 32³ chunk contains
nine byte channels. The benchmark reads all nine into a reusable Morton buffer,
changes one cell in two channels and publishes both with `WithDenseChannel`.
The other seven encodings remain shared. The timing covers snapshot I/O and
the two edits per chunk. It excludes the fluid solver.

| Per seven-chunk batch | [052dc2a](https://github.com/tedd/Tedd.Voxtree/commit/052dc2a) | [d88ad7c](https://github.com/tedd/Tedd.Voxtree/commit/d88ad7c) |
| --- | ---: | ---: |
| Geometric mean elapsed time | 1.361 ms | 0.943 ms |
| Managed allocation after warmup | 66.5 KiB | 66.5 KiB |

DotNetLab ran 12 randomized pairs of fresh Release processes. Each process
ran four warmup batches and timed 60 operations. The paired 98.75% confidence
interval for the time reduction was 26.7–34.5%. The
[BenchmarkDotNet workload](src/Tedd.Voxtree.Benchmark/Tests/FluidChannelBatch.cs)
uses the same sloped liquid surface, gas layers and seven empty channels.

## Performance hypotheses

The benchmark suite is intended to test these hypotheses rather than presuppose them:

1. The caller-buffer builder and span-backed lookup path allocate zero managed bytes per operation.
2. The owned builder allocates one final array and avoids a temporary node graph.
3. The v2 post-order/backward-offset tree layout and direct dense fallback improve lookup latency relative to v1's forward-offset encoding for relevant data distributions.
4. Homogeneous and spatially clustered inputs compress substantially below dense `UInt32[]` storage.
5. Highly heterogeneous inputs select the dense fallback, trading two header bytes for direct indexing rather than tree traversal.

Results vary with data distribution, level count, JIT, runtime, CPU, and access pattern. Compare results for the same workload, source revisions and environment. Historical reports directly under `src/Tedd.Voxtree.Benchmark/Results` predate v2. The `2026-09-05` reports cover spatial and channel queries, and `2026-09-05-bulk` covers dense blocks and worlds.

The recorded .NET 8 reference screening run confirmed 0 B caller-span builds and
lookups. Random level-5 lookup measured approximately 7.5 times faster than v1,
while compressed-tree lookup ranged from near parity to slower than v1. See
[`BENCHMARKS.md`](https://github.com/tedd/Tedd.Voxtree/blob/v2.0.0/src/Tedd.Voxtree.Benchmark/BENCHMARKS.md)
for the environment, method, and qualified results.

## Build, test, and benchmark

Run the test suite:

```shell
dotnet test src/Tedd.Voxtree.sln -c Release
```

Run all BenchmarkDotNet cases:

```shell
dotnet run -c Release -f net10.0 --project src/Tedd.Voxtree.Benchmark -- --filter '*'
```

The benchmark project retains the version 1 implementation as the internal `Tedd.Voxtree.Benchmark.Archive.V1.OctreeV1` baseline. It is test infrastructure, not supported public API. Benchmark names and categories label that implementation as `V1` so current, archived, span-backed, and dense-array results remain distinguishable.

Use a Release build, close competing workloads, and compare allocation columns as well as elapsed time. Commit benchmark artifacts only with their runtime, operating system, CPU, and BenchmarkDotNet metadata intact.

Use `-f net11.0` for preview-runtime measurements or `-f net8.0` to exercise the
portable .NET Standard asset. The test project runs on all three hosts. Spatial
benchmarks can be selected with `--filter '*Spatial*'`. BenchmarkDotNet
`0.16.0-preview.1` supplies .NET 11 support.

## Upgrading from 2.x

The default XYZ order, Morton order and serialized formats are unchanged.
Existing buffers and saved trees need no conversion. If you enumerate
`DenseVoxelLayout`, use `Enum.GetValues<DenseVoxelLayout>().Distinct()` for
eight distinct orders (`LinearXYZ` aliases `Linear`; `Brick4x4x4` was added in
3.4.0). Update switches that assume every layout other than `Linear` is Morton.

## Migrating from version 1

Version 2 is a major release because it replaces the public construction/storage contract and the encoded representation. Recompile consumers, rebuild persisted trees from dense voxel data, and choose explicitly between owned `Octree` and borrowed `OctreeSpan` lifetimes. The v1 implementation remains archived only in the benchmark project for controlled comparisons.

See [CHANGELOG.md](CHANGELOG.md) for the release summary.

## License

Tedd.Voxtree is licensed under the Apache License 2.0. See [LICENSE](LICENSE).
