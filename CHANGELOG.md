# Changelog

All notable changes to Tedd.Voxtree are documented here.

## 3.0.1

### Performance

- Faster validation and expansion of `uint` octree leaves with values from
  0 through 127. `Octree.CopyTo` writes these leaves directly in all six linear
  layouts. The serialized format is unchanged.

## 3.0.0

### Added

- All six linear axis orders for dense voxel buffers, conversions, builds and
  block copies. `LinearXYZ` aliases the existing `Linear` default.
- Typed indexing through `DenseVoxel.GetIndex<TLayout>` and `IVoxelLayout`.
- Dense constructors accept an explicit layout. Omitting the layout on
  construction, indexing or output selects XYZ, with Z fastest.

### Compatibility

- Existing XYZ and Morton buffers and serialized trees remain compatible.
  Code that enumerates layouts should account for the `LinearXYZ` alias
  and the five new values.

## 2026-12-12

### Performance

- Owned Morton builds for 8³, 16³ and 32³ one-byte channels encode nonuniform
  data in one traversal using pooled scratch space. The serialized format
  and caller-buffer API are unchanged.
- Masked `CountMatches` queries over dense 32-bit voxels now accumulate
  matches in pairs of 256-bit vectors on .NET 10 and later. The optimization
  applies to contiguous spans of at least 128 values on supported hardware.

## 2026-11-27

### Performance

- Dense nearest and collection queries skip rows that cannot contribute results.
- The encoder can select dense storage early for eligible four-byte voxel values.
- Small edits to uniform chunks rebuild only the affected octree branches.
- Linear and Morton layout conversion, hot chunk access, direct chunk I/O, and
  in-budget world trimming perform less work.

## 2026-10-21

### Maintenance

- Revalidated the existing implementation and package across the supported targets.
- Runtime behavior, public APIs, and serialized formats are unchanged.

## 2026-10-20

### Performance

- Faster generic uniform size calculation and encoding on .NET 10 and later.
- Compressed count and existence queries avoid redundant spatial calculations
  for covered subtrees and batch eligible byte tokens.
- Fully expanded compiled lookups use a compact dense snapshot for faster point
  reads and lower payload memory while preserving stored leaf LOD levels.
- Checked dense voxel access and deferred chunk writes perform fewer redundant
  bounds and layout calculations.

Public APIs and serialized formats remain compatible.

## 2026-10-06

### Added

- Point getters return a voxel value and its compressed leaf LOD level through
  `Get(..., out lodLevel)`, `GetLod(..., out value)`, and
  `TryGet(..., out value, out lodLevel)`. Supported APIs include owned trees,
  spans, compiled lookups, and channel-aware worlds, including generic variants.
- Unit coverage for collapsed leaves, independent channels, dense storage,
  malformed data, snapshot consistency, and allocation-free queries.

## 2026-10-05

### Performance

- Deferred chunk point writes replace an unshared single-voxel tree leaf directly
  when the new value has the same encoded width. Repeated writes use a private
  channel encoding and avoid sparse edits and dense decode/rebuild work.
- Published chunk snapshots remain unchanged. Writes to shared regions or values
  requiring a different encoded width continue through sparse edits.

## 2026-09-29

### Added

- Allocation-free `OctreeChunkSpan` and `OctreeChunkSpan<T>` views over
  caller-owned reusable packet memory, with separate envelope parsing and full
  structural validation.
- `GetMaximumSerializedLength`, `TryCopyEncodedTo`, and
  `TryGetSerializedData` APIs for reusable packet buffers and zero-copy access
  to retained contiguous packets.
- `TryCreateValidated` for single-pass packet and voxel-tree validation, plus
  allocation-free `EnumerateChannelData` traversal.
- Persistent chunk side channels with owned mutable payloads, zero-copy packet
  views, typed access, and disk-backed storage limits.

### Performance

- Chunk snapshots cache their immutable serialized length. Loaded packets up to
  64 KiB use one contiguous copy; larger retained packets use one overlap check
  before rebuilding the envelope.
- Empty-state derivation uses validated storage metadata instead of issuing a
  second spatial query over each channel.

### Changed

- Sparse edit buffers retain fixed pooled capacity after geometric growth was
  rejected by matched benchmarks for regressing 32–64-write sessions.
- Sparse overflow materializes affected channels independently. Untouched
  channels remain encoded until explicit `MakeHot()`, their own overflow, or a
  requested publication; repackaging still encodes only changed channels.
- Shared `ArrayPool<T>` storage remains the default. Exact owned arrays and a
  caller-provided persistent workspace were rejected by measured acquisition
  cost and ownership complexity.

Serialized formats remain compatible with version 2.0.0.

## 2026-09-20

### Added

- Pooled sparse point-edit owners through `DeferredOctreeChunk` and
  `DeferredOctreeChunk<T>`, with shared position keys across channels, immediate
  read-your-writes behavior, dense promotion, and changed-channel repackaging.
- Synchronized `DeferredChunkStore` and `DeferredChunkStore<T>` collections with
  deduplicated pending-address snapshots and bounded repackaging batches.
- `deferredWritesEnabled` constructor options on deferred owners and stores.
  Sparse writes are enabled by default; disabling them promotes on the first
  write while retaining lazy construction and the same repackaging API.

### Performance

- Deferred 1–20 point-write sessions avoid dense chunk expansion until required.
  Benchmark hypotheses, raw results, rejected SIMD candidates, and confirmation
  runs are archived under `src/Tedd.Voxtree.Benchmark/Results/2026-09-20-*`.
- The default-enabled option path remained within the preregistered 5% noise
  threshold in every measured 1-, 5-, and 20-write workload.

Serialized formats remain compatible with version 2.0.0.

## 2026-09-17

### Added

- Immutable `OctreeLookup` snapshots through `Octree.CreateLookup()` and `OctreeSpan.CreateLookup()`, with predecoded 32-bit child indexes for repeated UInt32 point reads.
- Snapshot lookup metadata, checked `Get`/`TryGet` access, and ownership independent of subsequent source rebuilds or borrowed-buffer reuse.

### Performance

- SIMD masked counting and matching for 1-, 2-, 4-, and 8-byte generic values on .NET 10/11, with portable fallbacks and exact raw-bit semantics.
- Specialized dense count/any paths that scan contiguous slabs or rows and preserve early matches.
- Local node spans in generic and UInt32 world traversal, preserving checked indexing and existing locks.
- BenchmarkDotNet access-pattern and bounds-check experiments, including archived results and rejected candidates.

Serialized formats remain compatible with version 2.0.0.

## [2.0.0] - 2026-09-05

### Breaking changes

- Replaced the version 1 construction contract and byte format with a versioned, span-oriented representation.
- Sealed the owned `Octree` wrapper and introduced the stack-bound `readonly ref struct OctreeSpan` for zero-copy access to caller-owned bytes.
- Standardized dense source ordering as `(x * side * side) + (y * side) + z`.
- Constrained levels to the inclusive range `0..9`; level `0` represents one voxel.
- Changed persisted encoding. Version 1 encoded data must be rebuilt from its dense source and is not accepted as version 2 data.
- Defined explicit validation for source lengths, coordinates, build state, destination capacity, and malformed encodings.

### Added

- Effectively unbounded `WorldEntity`/`WorldEntity<T>` coordinate layers backed by
  chunk dictionaries, signed 64-bit coordinates, bit-shift routing for mandatory
  power-of-two chunk sides, and hash-indexed ten-entry recent-chunk caches.
- Morton-backed `HotOctreeChunk`/`HotOctreeChunk<T>` editors with chunk/world
  promotion, repeated mutable edits, and one-step octree commit or unmarking.
- Disk-backed `WorldEntity`/`WorldEntity<T>` chunk persistence with atomic checked
  files, coordinate sharding, direct/Brotli/Deflate/GZip/ZLib/Zstandard formats,
  native .NET 11 Zstandard by default, and format-independent loading.
- Per-chunk last-access sequences, dirty state, estimated resident-byte accounting,
  dynamically configurable soft targets, and save-before-evict LRU trimming.
- Automatic disk-backed reads with clean implicit-zero chunks for absent files,
  dirty-only save-all, and dirty flushes before explicit unload or clear.
- Caller-generated LOD chunk layers with power-of-two coverage, bit-shift global
  addressing, independent residency namespaces, and versioned disk persistence.
- Exact-width generic voxel APIs for arbitrary `IBinaryInteger<TSelf>` values and
  unmanaged custom structs of 1, 2, 4, 8, or 16 bytes, including chunks,
  neighborhoods, spatial queries, dense layouts, and sparse worlds.
- Linear and Tedd.MortonEncoding-ordered dense import/export, unaligned lower-level block extraction, and mutable multi-channel dense span views.
- Immutable multi-channel chunk snapshots with selective channel rebuilds and versioned, validated chunk packets for save/load.
- Sparse fixed-capacity outer octrees through depth 20, independently configurable chunk depths, explicit unloaded/known-air states, recyclable branches/payload slots, and zero-allocation streaming operations.
- Cross-chunk area queries/counts and dense extraction, plus region manifests and translated lower-world imports into larger worlds.
- Bulk-editing, persistence, ownership, capacity, and streaming examples covering all added APIs.
- Targets for .NET 11 preview, .NET 10, and .NET Standard 2.1 with equivalent APIs and encoding; cross-target tests run on .NET 11, .NET 10, and .NET 8.
- Pruned box occupancy/counting, bounded voxel collection, regional decoding, and nearest matching voxel searches.
- Delegate-free exact, nonzero, and masked value filters.
- Persistent and caller-span sliding neighborhood caches with ring indexing, slab refreshes, source-identity/revision invalidation, and explicit regional invalidation.
- Voxel-world guidance covering channels, support checks, chunk boundaries, mutable simulation data, and independent moving-entity indexes.
- Benchmarks for spatial queries, cache movement/invalidation, and packed versus independent attribute channels.
- `Octree.GetRequiredSize(ReadOnlySpan<uint>, int)` for exact destination sizing.
- `Octree.GetMaximumSize(int)` for reusable value-independent destination sizing.
- Allocation-free caller-buffer `Octree.Build` and `Octree.TryBuild` overloads.
- Owned construction from dense data and `Octree.FromEncoded(ReadOnlySpan<byte>)` for validated copying.
- `OctreeSpan(ReadOnlySpan<byte>)`, `OctreeSpan.TryCreate`, `IsValid`, and `IsWellFormed()` for span-backed encoded data.
- `Get`, `TryGet`, `Contains`, and `[x, y, z]` lookup APIs on owned and span-backed trees.
- `CopyTo`, `TryCopyTo`, `AsSpan`, and encoded-data metadata.
- `Levels`, `SideLength`, `Count`, `EncodedLength`, `MaxLevels`, and `FormatVersion` metadata.
- Expanded tests for boundary levels, dense indexing order, homogeneous and heterogeneous volumes, malformed input, undersized destinations, copy behavior, and owned/span parity.
- BenchmarkDotNet coverage for building, lookup, and managed allocations across representative data distributions.

### Performance design

- Morton reconstruction reuses scanned uniform prefixes across tree depths; full and aligned-subtree Morton decoding writes contiguous output intervals without per-voxel coordinate conversion.
- Hot chunks retain dense Morton storage across repeated edits and defer octree reconstruction until commit.
- Added explicit dense-layout overloads for `CopyTo` and `TryCopyTo`; linear/Morton permutation reuses axis encodings from Tedd.MortonEncoding.
- Archived the pre-optimization conversion code with paired BenchmarkDotNet cases for repeatable regression comparisons.
- Native Morton builds avoid a conversion scratch buffer; uniform blocks and aligned homogeneous Morton octants use contiguous fills during extraction.
- Streaming branches and resident slots use fixed-capacity recyclable arenas; known-empty outer regions collapse without retaining dense buffers or per-chunk payloads.
- .NET 10/11 use SIMD-enabled span searches and counting, early uniform-region detection, and uninitialized result-array allocation; .NET Standard retains portable fallbacks.
- Small occupancy footprints use a measured point-query fast path; larger queries prune octants and process homogeneous regions in bulk.
- Caller-buffer building and span-backed lookup perform zero managed heap allocations.
- Owned building allocates one final encoded `byte[]` and does not retain a temporary object graph.
- Owned building reuses the sizing pass's terminal storage decision, avoiding a second source traversal for uniform and dense encodings.
- Encodings automatically fall back to a direct little-endian dense payload when the tree form would not be smaller, capping capacity at `2 + (4 * Count)` bytes.
- Owned lookup dispatches directly to the validated encoding, keeping the successful hot path allocation-free and avoiding repeated view construction.
- The benchmark project archives the version 1 implementation as `Tedd.Voxtree.Benchmark.Archive.V1.OctreeV1` and uses it as the labeled `V1` baseline.
- Throughput, latency, locality, and compression advantages remain benchmark hypotheses until supported by current results for a specified runtime and machine.

### Concurrency

- World reads use shared locks; mutations use exclusive locks. Complete queries/copies and mutable metadata are synchronized.
- Added allocation-free `BeginReadBatch()` / `BeginWriteBatch()` scopes after lock warmup, with compatible nesting, thread affinity, and exception-safe release. Batches provide exclusion without rollback; read-to-write upgrades are rejected.
- Worlds implement `IDisposable` to release synchronization resources after all workers have stopped.
- Owned `Octree` rebuilds atomically publish immutable encodings; concurrent rebuild/read and rebuild/rebuild operations are supported with stable input buffers. Captured spans retain their original encoding.
- Immutable chunks remain usable after world replacement/eviction; borrowed backing-memory lifetime remains the caller's responsibility. Mutable dense views and neighborhood caches require worker-exclusive storage.
- Hot-chunk publication uses the world write lock and source-identity validation;
  stale editors cannot overwrite newer snapshots, and failed publication retains
  mutable edits for retry.
- Added concurrency stress tests, batching benchmarks, and dirty-channel coalescing/publication guidance.

### License

- Distribution remains under the repository's GNU Lesser General Public License version 2.1.
