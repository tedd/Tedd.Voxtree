using System;

namespace Tedd.Voxtree;

internal static class DenseNearestSearch
{
    internal static bool TryFind<T>(ReadOnlySpan<T> values, int side, VoxelBox box,
        int x, int y, int z, long radiusSquared, VoxelFilter<T> filter, out VoxelHit<T> hit)
        where T : unmanaged
    {
        hit = default;
        var found = false;
        var maxOffset = side - 1;
        var best = (int)Math.Min(radiusSquared, 3 * maxOffset * maxOffset);
        var maxX = Math.Max(x - box.MinX, box.MaxX - 1 - x);
        var maxY = Math.Max(y - box.MinY, box.MaxY - 1 - y);

        // Visit planes and rows from the center out. A closer match also bounds
        // all remaining planes and rows; equality stays eligible for tie breaking.
        for (var dx = 0; Math.Abs(dx) <= maxX && dx * dx <= best; dx = NextOffset(dx))
        {
            var xx = x + dx;
            if (xx < box.MinX || xx >= box.MaxX) continue;
            for (var dy = 0; Math.Abs(dy) <= maxY; dy = NextOffset(dy))
            {
                var rowDistance = dx * dx + dy * dy;
                if (rowDistance > best) break;
                var yy = y + dy;
                if (yy < box.MinY || yy >= box.MaxY) continue;
                var maxZ = (int)Math.Sqrt(best - rowDistance);
                var start = Math.Max(box.MinZ, z - maxZ);
                var end = Math.Min(box.MaxZ, z + maxZ + 1);
                var row = values.Slice((xx * side + yy) * side + start, end - start);
                if (row.Length >= 16 && !filter.AnyIn(row)) continue;

                var center = z - start;
                var limit = Math.Max(center, row.Length - center - 1);
                for (var dz = 0; Math.Abs(dz) <= limit; dz = NextOffset(dz))
                {
                    var index = center + dz;
                    if ((uint)index >= (uint)row.Length || !filter.Matches(row[index])) continue;
                    var distance = rowDistance + dz * dz;
                    var zz = z + dz;
                    if (!found || distance < best || xx < hit.X ||
                        (xx == hit.X && (yy < hit.Y || (yy == hit.Y && zz < hit.Z))))
                    {
                        best = distance;
                        hit = new VoxelHit<T>(xx, yy, zz, row[index]);
                        found = true;
                    }
                    // The first match minimizes Z distance, with lower Z first.
                    break;
                }
            }
        }
        return found;
    }

    // Offsets in nondecreasing distance, with the lower coordinate first at each distance.
    private static int NextOffset(int offset) => offset < 0 ? -offset : -offset - 1;
}
