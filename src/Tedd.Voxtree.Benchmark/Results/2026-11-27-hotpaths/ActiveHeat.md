# Single-source heat simulation

Eight steps from a centered source on a 32³ grid visit 2,240 cells, down from 262,144. A six-neighbor stencil can extend the nonzero region by one Manhattan step per update. Heat keeps two linear buffers and writes each successive region in full, which preserves zero values outside the region in both buffers. The boundary checks and integer flux calculation match the full-volume reference.

DotNetLab measured a median paired speedup of **95.03×** across three fresh-process pairs on .NET 10.0.15. The separate time medians were **7.88 ms** before and **97.6 µs** after. Pair ratios ranged from **77.32× to 304.66×**. Reset, eight actual time steps and checksum are all timed. The unrelated water control varied widely. These changes apply to the repository's single-source simulation workload, shared by benchmarks and tests.

```powershell
$d = 'src/Tedd.Voxtree.Benchmark/Results/2026-11-27-hotpaths'
$scratch = Join-Path $env:TEMP 'voxtree-heat-replay'
python "$d/Measure.py" $scratch prepare before --integration --simulation-revision 13fc53b2dea7b3407587eef9d5a23dce0c79424f
python "$d/Measure.py" $scratch prepare after --integration
$cases = 'heat-eight-steps,water-eight-steps'
python "$d/Measure.py" $scratch measure before A1 51 $cases
python "$d/Measure.py" $scratch measure after B1 51 $cases
python "$d/Measure.py" $scratch measure after B2 123 $cases
python "$d/Measure.py" $scratch measure before A2 123 $cases
python "$d/Measure.py" $scratch measure before A3 257 $cases
python "$d/Measure.py" $scratch measure after B3 257 $cases
python "$d/Summarize.py" $scratch A1,B1 A2,B2 A3,B3 --prefix heat-next-
```

[Measurements](heat-next-measurements.csv) · [Sessions](heat-next-sessions.csv) · [Raw samples](heat-next-samples.zip)
