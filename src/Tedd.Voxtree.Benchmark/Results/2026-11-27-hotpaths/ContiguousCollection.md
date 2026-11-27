# Exact collection across complete dense planes

Dense exact filters now search complete contiguous planes with the runtime's vectorized span search. Coordinate reconstruction occurs only for matches. Masked filters, 128-bit cells and clipped rows continue through the row-based search. Generic search compares raw storage values, including floating-point bit patterns.

Two fresh-process DotNetLab pairs on .NET 10.0.15 measured the existing 32³ fixture against the preceding hot-path implementation. Exact misses improved 3.10× for UInt32 and 3.59× for generic UInt32. A single rare hit improved 2.97× for UInt32. The generic rare-hit ratios ranged from 3.55× to 52.57×, with substantial baseline variability. Frequent masked-filter medians were 0.90× and 0.93×, with no allocation change. Both generic masked comparisons were slower in this small study, despite using the existing row scan. All six workloads used caller-owned hit buffers.

[Measurements](collect-next-measurements.csv) · [Sessions](collect-next-sessions.csv) · [Raw samples](collect-next-samples.zip)
