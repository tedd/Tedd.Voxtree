# Voxtree hot-path benchmarks

The comparison starts at commit `13fc53b2dea7b3407587eef9d5a23dce0c79424f`. It compares the same public calls and input data before and after the changes. The fixture checks storage kinds, returned values and output buffers. The accompanying driver builds each source snapshot separately and launches the installed DotNetLab scenario runner.

## Measured results

The synthetic mixed replay reached **39.64×** across three paired runs, with individual ratios of **27.34–48.74×**. Eighteen of the 36 primary cases reached a median of 10×, including 15 that reached 10× in every pair. The existing full simulation fixtures reached **1.38×** for water and **1.14×** for heat. Production speedup depends on how frequently the consuming application performs these operations.

| Operation | UInt32 API | Generic UInt32 API |
| --- | ---: | ---: |
| Build an owned tree from full-width random input | 17.39× | 19.26× |
| Measure required encoded size for the same input | 93.14× | 82.90× |
| Edit one voxel in a uniform chunk and repackage | 12.79× | 13.90× |
| Collect a single rare hit | 25.05× | 24.67× |
| Collect into an eight-hit buffer with a frequent filter | 2.38× | 1.60× |
| Find nearest when the requested material is absent | 20.34× | 21.26× |
| Find the only match one voxel away on the Z axis | 1,589× | 1,553× |
| Count with a filter that matches everything in a compressed tree | 5,249× | 5,849× |

At side 64, the six layout conversions measured **1.86–3.26×** across both directions for byte, UInt32 and UInt64. Direct disk load measured **2.94×** and direct save **1.38×**. Managed allocation per load fell from about 2 MiB to 1 MiB and per save from about 3 MiB to 1 MiB. The in-budget world trim fell from about 60 µs and 57,400 allocated bytes to about 5 ns and zero allocated bytes. This case measures a budget check with no eviction.

The chunk point-read control measured 0.99×. The full dense `Any` miss medians were 0.89× and 0.94× for UInt32 and generic UInt32. The masked count medians were 0.95× and 1.23×. Four additional paired runs on the same binaries measured 1.16× and 1.01× for `Any`, and 1.52× and 1.07× for masked count. All four cases crossed 1× in both studies. Their timings do not establish a consistent change. See the [primary matrix](measurements.csv) and [focused repeat](guards-measurements.csv).

Measurements used a Ryzen 9 5950X on Windows x64 with .NET 10.0.15, Release builds and DotNetLab 1.1.0. Each pair used the same scenario order for both revisions and a fresh process for each revision. Each process pinned itself to logical CPU 2, primed each scenario, and recorded 15 calibrated samples. Speedup is the median of paired ratios. The separately reported baseline and candidate time medians can yield a different ratio. DotNetLab flagged 180 of 216 primary sessions and 39 of 42 supplemental sessions as unstable. The reported ranges are the empirical minima and maxima across three comparisons. The driver, raw samples and reproduction commands accompany this report. [Reproduce the measurements](REPRODUCTION.md).

## Workloads

| Area | What one timed operation does |
| --- | --- |
| Dense nearest | Search a 32³ full-width UInt32 volume from its center with radius 32. The center misses. The requested material occurs one voxel away or is absent. |
| Dense collection | Search the same volume into an eight-hit buffer. The exact filters return one or zero hits. The frequent masked filter fills the buffer and reports truncation. |
| Deferred editing | Open an editor on a uniform 32³ chunk, change one voxel, repackage, read the value back, and dispose the editor. |
| Encoding | Measure the exact encoded length or build a new owned tree from 32³ values. The random fixture produces dense storage. The uniform control uses value 33. |
| Layout conversion | Convert one 64³ buffer between linear and Morton order. Source and destination buffers already exist. Both directions are checked against a coordinate-based reference. |
| World residency | Call `TrimToMemoryTarget` on a world with 1,024 resident chunks and sufficient budget. No eviction or file write is due. |
| Direct storage | Save or load a 64³ random UInt32 chunk through `WorldEntity` with direct storage. The encoded voxel payload is 1 MiB. Timings include the operating system file cache. |
| Unconditional count | Count every voxel in a structured 32³ compressed tree. The result is the volume of the validated query box. |
| Mixed replay | Perform 64 dense point reads, one nearest search with an adjacent match, one masked count, and one deferred uniform-chunk edit, repackage and readback. |

The mixed replay is synthetic. Its timings apply to that particular operation mix. The world budget and unconditional count cases measure the benefit of avoiding work when the answer is already known. Point reads, masked counts and absence checks exercise common paths alongside the targeted workloads.

## Implementation

- Dense nearest searches visit planes and rows from the query center outward, pruning them by squared distance. Equal-distance candidates remain eligible for lexicographic tie-breaking. Dense hit collection skips empty rows and writes matches directly into caller storage.
- A small deferred overlay on a uniform channel creates only the octree branches that contain changes. Multi-channel edits publish the rebuilt channels together in a single immutable snapshot.
- The encoder can prove that dense storage wins before measuring a tree. Two different adjacent UInt32 siblings require two separate terminal varints. Counting their guaranteed bytes across disjoint pairs supplies a lower bound on the tree payload. Reaching the dense payload size settles the choice for either input layout. The ordinary tree encoder handles inconclusive inputs.
- Linear and Morton conversion moves an aligned 2×2×2 group at a time. The eight values share one Morton base address. The one shared conversion kernel handles the supported voxel widths.
- Hot chunk indexers read and write the backing array directly after checking editor lifetime, channel and coordinates. Each editor stores two additional integers for its side and channel stride.
- Worlds compare their current byte count with the budget before collecting eviction candidates. Direct storage reuses available packet memory and computes the existing IEEE CRC32 eight bytes at a time.

## Simulation and input sensitivity

| Operation | Baseline | Candidate | Median paired speedup | Range across three pairs |
| --- | ---: | ---: | ---: | ---: |
| Water, eight steps on a 32² sheet | 566 µs | 413 µs | 1.38× | 1.37–1.59× |
| Heat, eight steps on a 32³ volume | 10.58 ms | 9.34 ms | 1.14× | 1.04–1.15× |
| 64 varied dense nearest queries, radius six | 405 µs | 52.1 µs | 7.74× | 5.07–8.11× |
| Owned UInt32 build, random 30-bit values | 787 µs | 62.3 µs | 12.70× | 12.62–61.44× |
| Required size, same 30-bit values | 688 µs | 9.01 µs | 75.89× | 74.66–83.07× |
| Owned build, one random row followed by zeros | 140 µs | 150 µs | 0.94× | 0.63–1.18× |
| Required size, same compressible input | 51.7 µs | 52.6 µs | 0.98× | 0.47–1.00× |

Water uses linear visitation. Heat uses seeded random visitation. Both time reset, eight steps of the existing simulation and its checksum. The varied nearest case places a target in about one in 64 voxels and checks its query batch against exhaustive search. Elapsed times for the compressible builder control vary substantially. Its paired thread-cycle ratios are 1.00× for both operations. Full results are in [integration-measurements.csv](integration-measurements.csv).

## Further architectural option

For sparse diffusion simulations, an active-tile schedule can skip cells outside the region that a value could have reached. In the repository's 32³ single-source heat fixture, eight six-neighbor steps visit 262,144 cells with full sweeps. The sum of the radius-one through radius-eight Manhattan neighborhoods is 2,240 cells. This is an upper bound on the cells that need updating for this input. Scheduling, buffer initialization and checksums still incur costs. Dense multi-source simulations need a full-sweep path. An application replay would establish the occupancy crossover and end-to-end benefit.

## Verification

The final Release build completed with zero warnings or errors. The official xUnit 2.9.3 console passed 413 tests on .NET 8.0.34, 414 on .NET 10.0.15 and 415 on .NET 11.0.0. All 1,242 executions passed, with zero skipped. The .NET 8 tests exercise the netstandard2.1 library asset. Coverage includes canonical packet bytes, bounds, leaf levels, raw floating-point bits, sparse edit collapse, hit ordering, nearest tie-breaking and stored IEEE CRC32 values. An exhaustive distance oracle checks nearest search.

## Additional encoding experiments

A separate DotNetLab study tried the sibling-pair size proof for other cell widths. A general scalar version accelerated high-entropy inputs, but the 16-byte noisy-prefix size check measured 0.39× and the uniform byte control measured 0.73×. A narrower UInt16/UInt64 experiment also accelerated random data. Its uniform UInt64 and noisy-prefix UInt16 controls measured 0.32× and 0.74× in a follow-up comparison. The final encoder uses the new proof only for four-byte cells. These experimental ratios come from a smaller [width study](WidthStudy.md).
