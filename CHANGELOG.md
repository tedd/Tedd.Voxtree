# Changelog

All notable changes to Tedd.Voxtree are documented here.

## 3.6.0

### Added

- **Zero-dependency GLSL 4.60 GPU compute shaders (`Tree64GpuShaders`, `717bbdd`):**
  Added `Tree64GpuShaders` exporting eight canonical GLSL 4.60 `std430` compute shader sources, SSBO layout constants, and packet-length helpers (`GetEncodedByteLengthV2UInt32`, `GetEncodedWordCountV2UInt32`) targeting Binary Format v2 `Tree64` (`uint` voxel) storage buffers on Vulkan, OpenGL, and WebGPU (verified 100% bit-for-bit CPU parity on RTX 4090):
  - **Decode:** `DecodeV2ToDenseLinearGlsl` and `DecodeV2ToBrick4x4x4Glsl` (256-byte coalesced workgroup writes).
  - **3-pass dense `64³` build:** `BuildV2Dense64Pass1BricksGlsl` (`GL_KHR_shader_subgroup_*` ballot/vote classification with scalar fallback), `BuildV2FromBricks64Pass2PackGlsl`, and `BuildV2Dense64Pass3ScatterValuesGlsl`.
  - **3-pass procedural `64³` build:** `BuildV2ProceduralSphere64Pass1Glsl` (zero dense VRAM, O(1) brick bounding-sphere pruning), `BuildV2FromBricks64Pass2PackGlsl`, and `BuildV2ProceduralSphere64Pass3ScatterValuesGlsl`.
  - **Hierarchical DDA raycast:** `RaycastV2BatchGlsl` with bit-mirrored CPU `Tree64.Raycast` parity and 32-byte `Tree64GpuHit` outputs (`RayRecordByteSize = 32`, `RayHitRecordByteSize = 32`).
- **SIMD-friendly batched procedural sampler (`ITree64BatchSampler<T>`, `3e60fe8`):**
  Added `ITree64BatchSampler<T>` (`TryClassifySubcube`, `ClassifyInternalNode`, `FillLeafBrick4x4x4`) along with `BuildTopDownBatch`, `BuildTopDownBatchParallel` (by-value copy and `Func<TSampler>` factory overloads), `TryBuildTopDownBatch`, and `TryBuildTopDownBatchParallel` (`Span<byte>` and `Span<uint>` overloads accepting `Tree64BuildOptions`) on both `Tree64<T>` and `Tree64`. Evaluates contiguous `4×4×4` leaf bricks directly into the codec's AVX2 leaf compressor with zero-BFS parallel Phase 2 Format v2 emission (**7.46×** sequential / **2.93×** parallel Format v2).

### Performance

- **Round 3 L3-cache locality scheduler & deep `Tree64` kernel optimizations (`1c9939f..dc6e27a`):**
  - Matched `VoxelWorkScheduler` L3 worker banks to the caller's CCD to eliminate cross-CCD bounces (**1.19×** dense, **1.13×** `ToOctree`) and confined `64³` `MutableTree64.TryFlush` to the caller's L3 domain (`1c9939f`, `dc6e27a`).
  - Added single-barrier `ExecuteTwoPhase` with per-worker L2-private packed slabs and `Phase2Gate` `PAUSE` backoff across parallel builders, `BuildTopDownParallel`, and `ToOctree` (**1.18×–1.39×**, `7532557`, `4c0f9ef`, `9afd637`, `aa6c663`), and eliminated `lvAddrExposed` spills, `localloc`, and scalar packing in `ToOctree` (`2137157`).
  - Added monotonic Tier-1 fast-path validation for Format v1 and Format v2 packets (**4.28×** V1, **2.36×** cycles V2, `a000baa`) and zero-BFS direct parallel Phase 2 Format v2 emission for `levels == 6` (`7abe848`).
  - Vectorized `CopyTo` across Morton, Linear, Brick4x4x4, and LinearZYX (Format v1 and v2) using branchless AVX2 `Expand8` and zero-stack `4×4×4` transposes (`5dbb5fa`, `d679825`).
  - Accelerated Octree-to-Tree64 Full and Shell conversion with `Vector128` LEB128 continuation-mask & branchless 1/2-byte decode (**1.48×** wide full, **1.25×** wide shell, `e0c0719`), 16- and 64-column odd-depth `128³` task decomposition (**1.75×–1.79×** `128³` shell, **1.36×** `octv1-full`, `0b72e68`, `aa6c663`, `1642cc5`, `521ea75`), Tier-1 SWAR `FillOccupancyFromOctree` / `FillOccupancyOctLevel2` (`1c0c7f6`), and caller occupancy bitmap reuse with AVX2 `brickSummary` pruning (`916fc59`).
  - Optimized top-down builders and region extraction with Tier 1 + AVX2 `BuildLeafTopDown` / `BuildSubtreeTopDown` (`774a9fd`) and AVX2 `CopyRegionLeaf4` with branchless clipped paths and compact `CopyRegionInternal` (`15dbfe7`).
- **`OctreeWorld` chunk lookup, insertion, and match-all acceleration (`8b6f968`):**
  Accelerated `OctreeWorld` and `OctreeWorld<T>` chunk lookup, chunk insertion, and `VoxelFilter.Any` match-all region counts.

### Compatibility

- 100% backward compatible with all existing `Octree`, `OctreeChunk`, `OctreeWorld`, `WorldEntity`, and `Tree64` Format v1/v2 APIs and serialized formats.
- Verified with **1,611 / 1,611** passing tests across `net11.0` (538), `net10.0` (537), and `net8.0` / `netstandard2.1` (536) with 0 warnings and 0 errors in `Tedd.Voxtree`.

## 3.5.0

### Added

- **Zero-copy in-place GPU staging buffer patching (`MutableTree64<T>.TryFlushInPlace`, `MutableTree64.TryFlushInPlace`):**
  Added `TryFlushInPlace(Span<byte> buffer, ref int bytesWritten, Tree64BuildOptions options = default)` and `TryFlushInPlace(Span<uint> bufferWords, ref int wordsWritten, Tree64BuildOptions options = default)` on both `MutableTree64<T>` and `MutableTree64`. Tracks the previously emitted brick layout lazily in pooled scratch arrays and patches only modified 4×4×4 bricks in place when their value count and topology are preserved (falling back seamlessly to full `TryFlush` on structural splits, collapses, or first flush). Delivers **12.13×** (`9.39 µs → 774 ns`, `p = 6.47e-11`, **0 B/op**) over direct Format v2 `TryFlush` (**81.2×** vs v3.5.0 V2 `TryBuild`, **126.2×** vs v3.4.0 V2 `TryBuild`) and **11.65×** (`9.40 µs → 806 ns`, `p = 2.85e-10`, **0 B/op**) over Format v1 `TryFlush`.

### Performance

- **Format v2 full parity across decode, `ToOctree`, `MutableTree64`, `WithVoxel`, and parallel build (`cb7c808`, `f23c776`, `197efa0`):**
  Unified Format v1 and v2 `ToOctree`/`TryToOctree` under a zero-cost `ITree64OctreeReader` generic struct policy with direct single-pass + parallel L3 fusion (eliminating a 1 MiB dense Morton array rent and scalar rebuild), added full SIMD/Morton/Strided (`ExpandLeaf4StridedUnitXUInt32` 4×4 SSE2 transpose) and parallel `CopyToFastV2`/`CopyToParallelV2`, parallelized Format v2 Pass 3 value-slab copy (`FinalizePass3V2ValuesWorker`), fixed `PAR-01` false sharing in `RaycastBatchAosTrustedV2`/`SoaTrustedV2` via 128 B padded `Tree64ParallelFlag*`, added a direct single-pass Format v2 emitter to `MutableTree64` (eliminating `EmitState` + BFS double-copy), and added direct single-copy splice fast paths (`ApplyLeafMixedDirectV2`, `ApplyCoarseSplitDirectV2`, and V1 `ApplyCoarseSplitToTreeV1`) eliminating 4× `V2 → V1 → patch → V1 → V2` transcodes. Across 10-block confirmatory benchmarks vs `3.4.0` (6/6 improved, `p ≤ 0.00023`):
  - Format v2 `CopyTo(LinearZYX)` (`64³`): **6.50×** (`249.9 → 38.5 µs`, 0 B — now **1.38× faster than Format v1**).
  - Format v2 `CopyTo(Morton)` (`64³`): **5.74×** (`151.0 → 26.3 µs`, 0 B — now **1.06× faster than Format v1**).
  - Format v2 `ToOctree` (`64³`): **5.66×** (`554.5 → 97.9 µs`, 0 B — now **1.05× faster than Format v1**).
  - Format v2 `MutableTree64.TryFlush` (16 edits, `64³`): **5.46×** (`61.2 → 11.2 µs`, 0 B; **5.71×** vs V2 `TryBuild`).
  - Format v2 `WithVoxel` / `WithBrick4x4x4` (`64³`): **2.87×** (`142.9 → 49.8 µs`, **-491.8 KB/op** — now **1.14× faster and 14.8 KB smaller than Format v1**).
  - Format v2 `Tree64.Build` (`64³`): **1.43×** (`97.7 → 68.4 µs`, 0 B).
- **Zero-spill 4-wide SIMD + `shift==2` parent-node cache `GetBatch` (`8cf666b`, `9ec04ba`, `f97ef9e`):**
  Added AVX2 overlapped-tail `ValidateCoordsBatch`, `ILodWritePolicy` unswitching, unified 24-bit brick keys with direct `ref T` cache pointers, 4-wide `Vector128<uint>` `Sse41.TestZ` coherent brick fast paths (`GetTreeBatchCoherentSimd4V1`/`V2`) with 16 B SIMD copies and branchless `WritePartialNibble4`, plus a `shift == 2` (`16³`) parent-node cache in `CoherentBrickMissState` (**2.12×** faster coherent `GetBatch` `31.9 → 15.1 µs`, `p = 5.17e-10`, `zero_overlap: true`, **0 B**; **1.24×** faster random `GetBatch` `34.0 → 27.5 µs`, `p = 2.00e-05`, **1.65×** faster than scalar `Get`).
- **Last-L3 CCD confinement on `64³` 2-pass parallel converters (`21925f5`):**
  Added `VoxelWorkProfile.LastL3` in `VoxelWorkScheduler` and confined `levels == 6` (`64³`, L3-resident) 2-pass slab converters in `Tree64Codec.Parallel` to the last L3 domain, eliminating cross-CCD Infinity Fabric bouncing (**1.66×** `Dense Morton → Tree64` `65.0 → 39.0 µs`, **1.61×** `Dense ZYX → Tree64` `92.7 → 57.5 µs`, **1.39×** `Octree v1 → Tree64` `79.2 → 57.0 µs` vs `3.4.0`; **2.11×–2.79×** cumulative vs `3.3.0`).
- **Dynamic PGO + `[InlineArray(4)]` stack in `RaycastTree` / `RaycastTreeV2` (`9d521f6`):**
  Removed `[AggressiveOptimization]` so Tier 1 Dynamic PGO optimizes hot DDA branches, replaced `stackalloc uint[6]` with `[InlineArray(4)] Tree64NodeStack4` (dropping GS stack cookies), eliminated 3 GPRs in the leaf loop, and outlined cold miss paths (**1.17×–1.18×** faster `RaycastBatch` AoS/SoA `9.7–9.8 → 8.2–8.4 µs` vs `3.4.0`; **2.37×–2.85×** cumulative single-ray vs `3.3.0`).
- **Cumulative `3.3.0 → 3.5.0` core `Tree64` gains (8/8 confirmatory improved, `p ≤ 0.00124`):**
  `Tree64.CopyTo` Dense **54.28×** (`470.1 → 8.66 µs`, ~121 GB/s), `Tree64.Build` coarse LOD **27.06×** (`1.350 ms → 49.9 µs`), `Tree64.ToOctree` **6.82×** wall / **8.39×** cycles (`894.6 → 131.1 µs`), `Raycast` Dense **2.85×**, `Dense Morton → Tree64` **2.79×**, `Raycast` Tree **2.37×**, `Dense Linear → Tree64` **2.12×**, and `Octree v1 → Tree64` **2.11×**.

### Compatibility

- 100% backward compatible with all existing `Octree`, `OctreeChunk`, `OctreeWorld`, `WorldEntity`, and `Tree64` Format v1/v2 APIs and serialized formats.
- Verified with **1,581 / 1,581** passing tests across `net11.0` (528), `net10.0` (527), and `net8.0` / `netstandard2.1` (526) with 0 warnings and 0 errors in `Tedd.Voxtree`.

## 3.4.0

### Added

- **Parallel top-down `Tree64` builders & fast-path sampler (`BuildTopDownParallel`, `ITree64FastSampler<T>`):**
  Added `BuildTopDownParallel` and `TryBuildTopDownParallel` (by-value sampler copies and `Func<TSampler>` factory overloads) plus `ITree64FastSampler<T>` (`TryClassifySubcube` O(1) subtree pruning + pre-compacted `ClassifyNodeCompact`) via `BuildTopDownFast*` and `TryBuildTopDownFast*` (**7.42×** / **6.66×** faster 64³ builds, 0 B/op).
- **Batched & coherent `Tree64` queries (`GetBatch`, `CopyRegion`, `RaycastBatch`):**
  Added `GetBatch` (adaptive same-brick leaf cache + 4-way interleaved traversal), AABB-pruned sparse `CopyRegion` (**6.01×** faster), and `RaycastBatch` in both AoS (`Vector3`) and SoA (`float` lanes) forms with 8-wide AVX2 ray-AABB slab pre-culling and parallel chunking (**3.86×** AoS / **2.88×** SoA, 0 B/op) across `Tree64`, `Tree64<T>`, `Tree64Span`, and `Tree64Span<T>`.
- **Execution options, reusable scratch, outer-parallel `ConvertBatch` & zero-alloc `TryToOctree`:**
  Added `Tree64BuildOptions` (`MaxDegreeOfParallelism`, `FormatVersion`), caller-owned `Tree64ConverterScratch<T>`, outer-parallel `Tree64FullConverter.ConvertBatch` / `Tree64ShellConverter.ConvertBatch` (**2.75×** / **2.09×** faster across 16×64³ chunks with **-8.42 MB/op** / **-2.89 MB/op** fewer allocations), and zero-allocation `TryToOctree` (**1.21×** faster, 194 KB → **0 B/op**).
- **Trusted & zero-copy buffer wrappers (`CreateTrusted`, `FromTrustedBuffer`, `FromTrustedMemory`):**
  Added O(1) header-only `Tree64Span<T>.CreateTrusted` / `TryCreateTrusted` (**66.63×** faster single-shot lookups) and zero-validation, zero-copy `Tree64<T>.FromTrustedBuffer(byte[])`, `FromTrustedMemory(ReadOnlyMemory<byte>)`, and `FromTrustedEncoded` (**308.02×** faster, 561.6 KB → 128 B/op) backed by dual `byte[]` / `ReadOnlyMemory<byte>` snapshots.
- **Brick-native dense layout (`DenseVoxelLayout.Brick4x4x4`, `Brick4x4x4Layout`):**
  Added `DenseVoxelLayout.Brick4x4x4 = 7` storing each 4×4×4 leaf contiguously in exact `Tree64Node` bit order (`((x & 3) << 4) | ((y & 3) << 2) | (z & 3)`), wired across `DenseVoxel`, `Octree`, `Octree<T>`, and zero-transpose AVX2 `Tree64` `Build` / `BuildShell` / `CopyTo` kernels (**1.61×** `CopyTo`, **1.19×** `Build`, 0 B/op).
- **Incremental `Tree64` updates (`WithVoxel`, `WithBrick4x4x4`, `MutableTree64<T>` / `MutableTree64`):**
  Added O(depth) surgical cloning `WithVoxel` and `WithBrick4x4x4` with a single-copy direct-splice fast path for in-place mixed-leaf edits (**3.90×** faster, -139.7 KB/op), plus `MutableTree64<T>` / `MutableTree64` maintaining a `Brick4x4x4` grid with a `ulong[]` dirty-brick bitmap and single-pass direct parallel `Flush()` / `TryFlush()` (**4.19×** faster than parallel `TryBuild` on 16 edits, **0 B/op** across all targets including `netstandard2.1`).
- **Opt-in Binary Format v2 (`Tree64FormatVersion.V2`):**
  Added cache-line-aligned Binary Format v2 with a 32-byte header, 32-byte `Tree64InternalNodeV2` (2 per 64 B cache line, zero splits), 16-byte `Tree64LeafNodeV2` (4 per 64 B cache line, ~31% smaller node buffer), 16-byte-aligned values, and a monotonic-cursor linear validator (**1.83×** faster `IsWellFormed`, 0 B/op). Format v1 remains the default; all readers, writers, converters, and `MutableTree64` auto-dispatch transparently on v1 and v2 headers (`EncodingVersion`, `InternalNodeCount`, `LeafNodeCount`).

### Performance

- **13-pass core `Tree64` & Octree/Dense converter optimizations (`dc17dc7..8b578ad`):**
  Cached `Tree64` snapshot metadata with cold `[DoesNotReturn]` throw helpers and BMI2 `BZHI` lookups; added positive-octant mirrored `Raycast` with `Vector128` `vdivps`, O(1) `LZCNT` LCA ascent, and incremental leaf/dense DDA (**3.02×** dense / **2.53×** tree); split `BuildLeafTopDown` with `[SkipLocalsInit]` and fast coarse-LOD builds (**19.99×**); replaced recursive `IsWellFormed` with an iterative O(1)-range 64-bit bitset validator (**14.64×**); added vectorized zero-clear layout-specialized parallel `CopyTo` with AVX2/SSE2 4×4×4 transposes (**44.53×** Dense at ~95 GB/s, **19.45×** ZYX, **18.41×** Morton, **18.28×** Linear); fused direct `Tree64 → Octree v2` with depth-2 last-L3 parallelism (**7.91×** wall / **9.60×** cycles); and expanded parallel Octree/Dense converters to 32-task even / 8-task odd partitioning with parallel Pass 3 finalization, fused rolling-plane 26-connected erosion, inlined SIMD-12 leaf compaction, and trusted LEB128 decoding (**1.27×–2.42×** additional speedup on top of 3.3.0; 29/29 scenarios faster, 0 regressions).
- **Zero-allocation `netstandard2.1` parallel dispatch:**
  Added cached stateful delegate dispatch on `VoxelWorkScheduler` for `netstandard2.1` (`net8.0`), eliminating per-flush closure allocations in `MutableTree64.TryFlush`.

### Compatibility

- 100% backward compatible with all existing `Octree`, `OctreeChunk`, `OctreeWorld`, `WorldEntity`, and `Tree64` Format v1 APIs and serialized formats. Note: `Enum.GetValues<DenseVoxelLayout>().Distinct()` now yields 8 distinct layouts (including `Brick4x4x4`).
- Verified with **1,575 / 1,575** passing tests across `net11.0` (526), `net10.0` (525), and `net8.0` / `netstandard2.1` (524) with 0 warnings and 0 errors in `Tedd.Voxtree`.

## 3.3.0

### Added

- **Word-aligned `Tree64` / `Tree64<T>` / `Tree64Span` / `Tree64Span<T>` 64-tree format & hierarchical DDA raycast:**
  Added a 32-bit word-aligned 64-tree (`4×4×4` branching factor per level with
  64-bit `ulong` child occupancy masks and packed leaf words) tailored for
  real-time CPU and GPU (Vulkan SSBO) voxel ray-tracing, complete with owned and
  zero-copy span views, validation, point lookups, and hierarchical 3D DDA
  raycasting (`Raycast`, `Tree64Hit`).
- **Full-density & shell-only direct-buffer converters (`Tree64FullConverter`, `Tree64ShellConverter`):**
  Added dedicated converters (and convenience methods `FromOctree`,
  `TryFromOctree`, `FromOctreeShell`, `TryFromOctreeShell`, `TryBuild`,
  `FromDenseShell`, `BuildShell`, `TryBuildShell`, `GetMaximumWordCount` on
  `Tree64` / `Tree64<T>`) supporting both `Octree` / `Octree<T>` / `OctreeSpan` /
  `OctreeSpan<T>` (v1 & v2) and dense inputs across all 7 `DenseVoxelLayout`
  axis orders and all 5 value widths (`1`, `2`, `4`, `8`, `16` bytes), with
  configurable `Tree64ShellConnectivity` (`SixConnected`, `TwentySixConnected`).
  All converters write directly into caller-owned `Span<uint>` or `Span<byte>`
  targets (such as mapped Vulkan buffers) with zero intermediate copies and
  atomic undersized-buffer rejection.

### Performance

- **DotNetLab-optimized SIMD, SWAR, bitwise shell erosion, and L3-parallel `Tree64` conversion:**
  Implemented direct SIMD `4×4×4` brick construction (`Vector128`/`Vector256`,
  `[SkipLocalsInit]`, contiguous Morton skip), flat 32 KiB L1D occupancy bitmaps
  with `Vector256<ulong>` 6- and 26-connected bitwise erosion (`Avx2.AndNot`)
  and empty-brick skipping, direct 2-level `Octree(v1/v2) → Tree64` fusion with
  register-only SWAR single-byte decoding and `Vector128` (`VPCMPEQB`+`VPMOVMSKB`)
  masks, and L3-aware `VoxelWorkScheduler` 16-column (4-column odd-depth)
  parallel conversion for `levels >= 6` with single-pass sequential write-only
  streaming into target buffers (**6.6×–151.0×** faster across 18/18 confirmatory
  scenarios, **50.2–98.5 µs** per `64³` chunk, **0 B/op** on direct-buffer calls).

### Compatibility

- All existing public APIs and serialized octree/chunk/disk formats remain 100%
  compatible. Verified with 485 (`net11.0`), 484 (`net10.0`), and 483 (`net8.0`)
  passing tests.

## 3.2.0

### Performance

- **Incremental `O(edits × levels)` sparse subtree patching & lock-free flat-table `DeferredChunkStore`:**
  Added direct post-order tree patching (`TryPatchSparse`/`TryPatchTree`) in
  `OctreeCodec` and `DeferredOctreeChunk` so small sparse edit batches patch
  only touched branches instead of decoding and rebuilding full dense channels,
  added `PopCount` channel selection in `SparseVoxelEdits`, and replaced the
  sharded dictionary lookup path in `DeferredChunkStore` / `DeferredChunkStore<T>`
  with a lock-free open-addressed flat table of 128-byte-padded per-chunk slots
  plus a `[ThreadStatic]` last-slot L0 cache (**78.09×** confirmatory / **117.3×**
  quiet-host faster 64-chunk `Repackage` with **-98.1%** fewer allocations;
  **62.61×** faster single-chunk `Repackage(1)`; **17.46×** faster 16-thread
  concurrent `Set`/`Get`, >10× faster than `3.1.0`).
- **Single-load SeqLock, direct-mapped `OctreeWorld` cache, zero-spill `GetTreeTrusted` & `Spread3` `OctreeLookup`:**
  Collapsed `ScalableWorldLock` optimistic reads to a single sequence load,
  added a constructor-allocated direct-mapped `_chunkCache` with inline
  `Channel0` byte-array storage on `OctreeWorld`/`OctreeWorld<T>`, extracted a
  standalone `[NoInlining]` zero-spill `OctreeCodec.GetTreeTrusted` with fast
  uniform-leaf and direct `child == 0` paths, and rewrote `OctreeLookup.Get`
  using `Spread3` bit-interleaving without a loop counter (`170 B` Tier 1 x64,
  0 stack spills, 0 bounds checks) (**39.73×** / **42.18×** geom confirmatory,
  **~65×** quiet-host 16-thread `OctreeWorld.Get`; **19.41×** 8-thread reads;
  **1.27×** `OctreeLookup.Get`, `p = 1.27e-05`, 0 B allocations).
- **L3-confined worker pool with zero-RMW padded `SlotState` & dynamic work stealing:**
  Upgraded `VoxelWorkScheduler` with 128-byte-padded monotonic `SlotState`
  worker completion flags, lock-free 128-byte-padded `NextIndex` dynamic work
  stealing with post-completion CAS-cancel of unstarted helpers, full last-L3
  domain masks (`0xFFFF0000` on CCD1) so Windows spreads across physical cores
  first while still allowing idle SMT siblings inside the same L3 domain, and a
  wider pure-`PAUSE` idle spin window (**-40.1%** p95 tail latency in `Adaptive`
  mode vs `Unpinned`, **171–187 GB/s** 128³ layout conversion, verified dynamic
  widening under CCD1 saturation and cool-down contraction).
- **64-way depth-2 parallel octree builds/counts, `[InlineArray(8)]` Tier-1 PGO, AVX2/SWAR leaf packing & lazy side channels:**
  Added 64-way depth-2 parallel `TryBuildOwnedParallel64` (64B-padded
  `ParallelSubOctantResult` + 1 MiB pooled slab) and `CountWholeParallel64`,
  eliminated `stackalloc` prolog zeroing via `[InlineArray(8)]` across recursive
  codecs/queries, added AVX2 Morton leaf packing, SWAR linear leaf packing, and
  SIMD `4³`/`8³` `IsUniformRegion`, made `SideChannelCollection` lazy on empty
  chunks, and eliminated shared atomic contention in `OctreeWorld.TryCountMatches`
  via 64B-strided per-task counters (**18.25×** / **22.22×** geom confirmatory,
  **~81×** quiet-host 8-channel `OctreeChunk.FromDense` with **-87.2%** fewer
  allocations; **12.51×** zero-allocation cross-chunk `OctreeWorld.CopyBlockTo`;
  **2.16×** faster 128³ Morton build and **1.71×** faster `OctreeWorld.TryCountMatches`
  head-to-head vs `3.1.0`).
- **Generic `Octree<T>` / `OctreeChunk<T>` full parity (64-way build, trusted parallel decode & 64-way queries):**
  Upgraded `GenericOctreeCodec<TStorage>` with 64-way depth-2 parallel
  `TryBuildOwnedParallel64` (64B-padded `GenericParallelSubOctantMeta` + pooled
  slab), `[InlineArray(8)]` + `[SkipLocalsInit]` Tier-1 Dynamic PGO, inline
  level-1 SWAR/SIMD leaf packing and decoding (including a 5-op self-inverse
  `PermuteMorton8Bytes` involution for 1-load/1-store byte Morton leaves and
  `Sse41`/`Avx2` widening for `ushort`/`uint`), SIMD `IsUniformRegion` and
  `FillRegion`, trusted `CopyTo` propagation from `OctreeSpan<T>` (eliminating
  redundant `IsWellFormed` scans on trusted views while keeping untrusted
  validation intact), cache-line-aligned 64/32/16-way parallel decode, and
  64-way `GenericOctreeQueries<T>.CountWholeParallel64` + parallel `CountDense`
  (**13.84×** faster 8-channel `OctreeChunk<byte>.FromDense` with **-87.2%**
  fewer allocations; **9.71×** faster `Octree<byte>.Build` 128³; **6.79×**
  confirmatory / **~20×** quiet-host faster `Octree<byte>.CopyTo` 128³ Morton,
  0 B allocations).
- **Tier-1 PGO SWAR `TryValidateNode` & parallel `OctreeChunk` / `OctreeChunk<T>` `FromEncoded`:**
  Eliminated `stackalloc` and GS stack cookies from `OctreeCodec.TryValidateNode`
  and `GenericOctreeCodec<TStorage>.TryValidateNode` (promoting to Tier-1 Dynamic
  PGO with 0 bounds checks and 8-byte SWAR validation for both uniform and mixed
  internal nodes), parallelized per-channel `IsWellFormed` + `IsEmpty` validation
  in `OctreeChunk` and `OctreeChunk<T>` (`FromEncoded`, `FromExtendedEncoded`,
  and channel-array constructors), and pooled `bool[]` in `WorldEntity<T>.SaveAllChunks`
  (**10.70×** confirmatory / **23.9×** quiet-host `24.8 µs` faster 8-channel
  `OctreeChunk.FromEncoded` vs `3.0.1`, **13.50×** faster head-to-head vs Round 2).
- **Hardware-accelerated `ChunkStorage`, static Morton LUT & L0 MRU `WorldEntity`:**
  Replaced dynamic Morton LUT allocation with a static 256-entry `s_mortonAxis2`
  table (`DenseVoxelLayout`), added a zero-write-barrier `_lastSlot` L0 MRU
  ahead of `RecentChunkMap` on `WorldEntity`/`WorldEntity<T>` (**3.59×** faster
  lookups, 0 B alloc), implemented 4-lane hardware `PCLMULQDQ` IEEE CRC-32
  (`ChunkStorage`), switched Zstandard/Brotli saves to one-shot pooled
  `ZstandardEncoder`/`BrotliEncoder` (`ChunkCompressionCodec`), and used
  `string.Create` exact-length chunk file paths (**7.65×** faster 16-chunk
  Zstandard saves with **-96.6%** fewer allocations).

### Compatibility

- All existing public APIs, lock recursion semantics, and serialized formats
  (v1/v2 octrees, chunk packets, and disk files) remain 100% compatible. Verified
  with 1,332/1,332 passing tests across `net11.0`, `net10.0`, and `net8.0`.

## 3.1.0

### Added

- `VoxelHardwareTopology` and `VoxelL3Domain` runtime CPU topology discovery via
  `GetLogicalProcessorInformationEx(RelationCache)` and `RelationProcessorCore`
  on Windows (with Intel hybrid `EfficiencyClass`, AMD X3D asymmetric L3 cache
  size, multi-group `GROUP_AFFINITY`, and `GetProcessAffinityMask` intersection)
  plus `/sys` discovery on Linux. `TryGetLastL3Confinement` confines shard
  threads to the last L3 cache domain whenever `BitOperations.PopCount(mask) >= shardCount`,
  avoiding Core 0 DPC jitter and cross-CCD interconnect coherence bouncing.
- `VoxelParallelOptions` and `VoxelThreadPlacementMode` (`Adaptive`,
  `LastL3Confined`, `FirstL3Confined`, `Unpinned`) controlling Voxtree's
  persistent zero-allocation L3-aware worker pool, `MaxDegreeOfParallelism`
  (set `1` for strictly single-threaded inline execution), and
  `DynamicLoadAdaptation` / `IsDynamicallyWidened` hysteresis widening under
  external host load.

### Performance

- **`OctreeWorld` / `OctreeWorld<T>` scalable concurrency:** Replaced
  `ReaderWriterLockSlim` with 64 cache-line-padded reader lock stripes plus
  optimistic lock-free SeqLock reads, cached backing channel arrays, and
  parallel cross-chunk `CopyBlockTo` and `TryCountMatches` (up to **33.4×**
  faster 16-thread concurrent reads, **13.0×** faster `CopyBlockTo`, **6.1×**
  faster mixed 14R/2W traffic, 0 B warm-path allocations).
- **`DeferredChunkStore` / `DeferredChunkStore<T>` sharding and repackaging:**
  Hardware-adapted 128-shard cache-line-padded `System.Threading.Lock` striping,
  per-shard chunk MRU cache, `SparseVoxelEdits` last-index MRU cache, and
  L3-aware parallel `Repackage` (up to **29.8×** faster 64-chunk repackage with
  **-92.1%** fewer allocations, **14.7×** faster 8-thread concurrent `Set`/`Get`).
- **Octree codec, builds, decode, and point queries:** 8-byte `ulong` prefix
  fast path and `Vector128.ExtractMostSignificantBits` + `BLSR`/`TZCNT` varint
  skipping (**1.8×** faster single-thread point reads), single-pass pooled
  `BuildOwned` with level-1 `ulong` leaf packing and parallel 8-octant /
  multi-channel builds (**19.1×** faster 128³ Linear build, **12.2×** faster
  Morton build), AVX2 `VPMOVZXBD`+`VPERMD` Morton decode and direct linear
  delegation (**15.4×** faster 8-channel `CopyBlockTo`, **7.7×** faster 128³
  `CopyTo`), 4-accumulator AVX2 `MaskedVoxelSearch<T>.Count` (**2.1×**), and
  bounds-free `nuint` `OctreeLookup` traversal.
- **`DenseVoxel.Convert`:** Cache-tiled 8×8 AVX2 in-register transpose for
  Linear↔Linear conversions, 4-cube (32-lane) AVX2 Morton interleave/deinterleave,
  and L3-confined parallel slicing (**20.5×** faster 128³ XYZ→XZY at ~100 GB/s,
  **8.6×** faster 128³ XYZ→Morton at ~102 GB/s, 0 B allocations).
- **`WorldEntity` & `ChunkStorage`:** Replaced the 10-entry LRU rebuilding
  cache in `RecentChunkMap` with an O(1) 64-slot 2-way set-associative cache
  (**3.2×–5.2×** faster lookups, 0 B allocations), and added pooled
  single-buffer `ChunkFile.Save` with atomic `File.Move(..., overwrite: true)`
  and parallel `SaveAllChunks` (**6.8×** faster 16-chunk Zstandard saves with
  **-94.1%** fewer allocations).

### Compatibility

- All existing public APIs, lock recursion semantics, and serialized formats
  (v1/v2 octrees, chunk packets, and disk files) remain 100% compatible.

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
