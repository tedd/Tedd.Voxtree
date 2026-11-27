# Reproducing the November 2026 hot-path measurements

The experiment uses Windows x64, .NET SDK 11.0.100, runtime 10.0.15, and Tedd.DotNetLab 1.1.0. It requires Python 3.12 or newer, Git, and the `dotnet` and `dotnetlab` commands on PATH. Run the driver from this checkout. Choose an empty scratch directory with room for builds, temporary chunk files, and catalog data.

```powershell
$d = 'src/Tedd.Voxtree.Benchmark/Results/2026-11-27-hotpaths'
$main = Join-Path $env:TEMP 'voxtree-main-replay'
$integration = Join-Path $env:TEMP 'voxtree-integration-replay'

python "$d/Measure.py" $main prepare baseline
python "$d/Measure.py" $main prepare candidate
python "$d/Measure.py" $integration prepare baseline --integration
python "$d/Measure.py" $integration prepare candidate --integration

python "$d/Measure.py" $main measure baseline A1 712
python "$d/Measure.py" $main measure candidate B1 712
python "$d/Measure.py" $main measure candidate B2 1401
python "$d/Measure.py" $main measure baseline A2 1401
python "$d/Measure.py" $main measure baseline A3 1127
python "$d/Measure.py" $main measure candidate B3 1127
python "$d/Summarize.py" $main A1,B1 A2,B2 A3,B3

python "$d/Measure.py" $integration measure baseline I1 51
python "$d/Measure.py" $integration measure candidate J1 51
python "$d/Measure.py" $integration measure candidate J2 123
python "$d/Measure.py" $integration measure baseline I2 123
python "$d/Measure.py" $integration measure baseline I3 257
python "$d/Measure.py" $integration measure candidate J3 257
python "$d/Summarize.py" $integration I1,J1 I2,J2 I3,J3 --prefix integration-
```

`prepare baseline` extracts revision `13fc53b2dea7b3407587eef9d5a23dce0c79424f`. `prepare candidate` snapshots the current library source, including new source files. Both use a scaffolded Release harness targeting .NET 10. Each snapshot manifest includes per-file SHA-256 digests, compiled library and harness digests, and the DotNetLab version. If offline restore requires a custom package cache, set `NUGET_PACKAGES` before preparation.

Every `measure` starts a fresh process and obtains an execution grant for that process through the DotNetLab CLI. It dispatches registered scenarios through the public in-process `ScenarioRunner.BenchmarkAsync` and summarizes through `LiveBenchmarkStatistics.Summarize`. This executes DotNetLab's pilot, warmup, overhead and validation stages. The runner uses the public in-process interface because the current-user named-pipe transport denied access in this environment.

On Windows the fixture pins itself to logical CPU 2 when that CPU is available. Before calibration, each scenario repeatedly calls its timed operation for at least 500 ms and checks the result. Calibration aims for 12 ms per batch. Warmup uses 6 to 22 batches, followed by 15 measured batches. A seeded shuffle varies scenario order by pair. Only one timed process runs at a time. The driver retains every raw batch, including allocation and completed-operation counts.

The time in each summary row is the median of fresh-process medians of batch means. Speedup is the median of the paired baseline/candidate time ratios. The minimum and maximum pair ratios expose disagreement across runs. The thread-cycle speedup uses the same aggregation on Windows thread cycles per completed operation as a secondary metric. These are descriptive measurements on one machine. DotNetLab quality flags, including drift and failure to reach target iteration duration, are retained in the session CSVs. The raw archives include the target process identities and source manifests. Their `*.json` files contain the full calibrated iteration series.

The main fixture measures the named public calls in `Hotpaths.cs.txt`. The independent integration fixture uses the repository's original `SimulationWorkload`, resetting and running eight steps per operation. Water uses a linear 32² sheet and heat uses random traversal of a 32³ volume. A separate 64-query nearest-neighbor batch has varying centers, a radius of six and a deterministic 1/64-density target. An exhaustive scan checks the checksum of returned indices. The remaining builder controls exercise a random 30-bit volume and a compressed volume with one noisy row followed by zeros.

## Dense query guard study

The primary study recorded lower median throughput for some dense query controls. The follow-up repeats the same four operations on the same compiled baseline and candidate artifacts. It uses four additional fresh-process pairs, balanced execution order and normal tiered compilation. The summaries remain separate from the original experiment.

```powershell
$guards = 'any-absent-v1,any-absent-v2,count-masked-v1,count-masked-v2'
python "$d/Measure.py" $main measure baseline G1 1901 $guards
python "$d/Measure.py" $main measure candidate H1 1901 $guards
python "$d/Measure.py" $main measure candidate H2 1977 $guards
python "$d/Measure.py" $main measure baseline G2 1977 $guards
python "$d/Measure.py" $main measure baseline G3 2017 $guards
python "$d/Measure.py" $main measure candidate H3 2017 $guards
python "$d/Measure.py" $main measure candidate H4 2033 $guards
python "$d/Measure.py" $main measure baseline G4 2033 $guards
python "$d/Summarize.py" $main G1,H1 G2,H2 G3,H3 G4,H4 --prefix guards-
```

The recorded execution interleaved the two studies to keep the host serial. Session order was A1, I1, J1, B1, J2, I2, B2, A2, I3, J3, A3 and B3. The CLI commands above reproduce the per-study variants, seeds and scenario order. The additional eight guard processes ran after the primary matrix. Preliminary runs and scratch prototypes are excluded from these summaries.

Across the qualified output files, 216 main scenario sessions, 42 integration scenario sessions and 32 follow-up guard sessions returned correct and quiescent. DotNetLab flagged 180, 39 and 29 respectively for conditions such as measurement drift, high variability or short iterations. Read each estimate alongside its range and warning flags. The four additional guard pairs gave median speedups of 1.159× and 1.006× for V1 and V2 Any-miss, and 1.517× and 1.071× for their masked counts. Every guard range included 1×. Both archived studies and the guard study use the same library source snapshot for the candidate; the separate harness builds have their own recorded binary hashes.
