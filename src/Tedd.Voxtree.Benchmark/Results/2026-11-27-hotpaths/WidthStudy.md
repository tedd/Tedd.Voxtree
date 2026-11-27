# Additional generic builder experiments

The retained four-byte fast path provided the baseline for two isolated experiments. Both counted the minimum serialized size of terminal siblings to select dense storage earlier. The broad prototype extended this calculation to 1-, 2-, 8- and 16-byte storage. The second prototype specialized the same calculation for 2 and 8 bytes. Neither prototype was adopted.

DotNetLab measured exact sizing and owned builds on deterministic random 32³ linear volumes. Controls measured exact sizing on an all-zero volume and a tree with one noisy row followed by zeros. Each case verified the expected encoding size. Fixture setup also verified dense storage and a bit-exact random round trip.

| Cell width | Broad random sizing | Broad random build | Narrow random sizing | Narrow random build |
|---|---:|---:|---:|---:|
| 1 byte | 6.66× | 7.97× | — | — |
| 2 bytes | 4.91× | 2.65× | 4.02× | 4.62× |
| 8 bytes | 9.94× | 6.41× | 13.18× | 4.67× |
| 16 bytes | 25.17× | 8.53× | — | — |

Two fresh-process pairs in ABBA order measured the broad variant. Its 16-byte noisy-prefix case slowed in both pairs, with speedups of 0.15× and 0.63×. The byte uniform control measured 0.99× and 0.46×. One fresh-process pair measured the narrow variant. Its uniform 8-byte control measured 0.32×, and its 2-byte noisy-prefix control measured 0.74×. Most sessions carried DotNetLab instability flags. The random-data results justified further investigation, while the controls and variability prevented a general adoption decision.

## Reproduction

Extract `width-study.zip` into an empty directory. Run the following in that directory. Set `$repo` to the checkout under test. The archive includes the fixture, both prototype patches, paired summaries, session summaries and compressed raw DotNetLab records.

```powershell
$repo = 'D:\SourceCode\Tedd.Voxtree'
$scratch = Join-Path $env:TEMP 'voxtree-width-replay'
$driver = Join-Path $repo 'src/Tedd.Voxtree.Benchmark/Results/2026-11-27-hotpaths/Measure.py'
python WidthStudy.py $repo $scratch current
python WidthStudy.py $repo $scratch broad
python WidthStudy.py $repo $scratch narrow
python $driver $scratch measure current A1 812
python $driver $scratch measure broad B1 812
python $driver $scratch measure broad B2 249
python $driver $scratch measure current A2 249
$selected = 'w1-uniform,w16-prefix,w2-size,w2-build,w2-prefix,w2-uniform,w8-size,w8-build,w8-prefix,w8-uniform'
python $driver $scratch measure current N1 1091 $selected
python $driver $scratch measure narrow N2 1091 $selected
```
