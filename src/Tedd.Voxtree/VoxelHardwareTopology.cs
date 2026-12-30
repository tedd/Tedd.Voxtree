using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tedd.Voxtree;

/// <summary>Describes one discovered last-level (L3) cache domain and its usable processor masks.</summary>
public readonly struct VoxelL3Domain
{
    /// <summary>Creates an L3 cache domain descriptor.</summary>
    public VoxelL3Domain(ushort processorGroup, ulong logicalMask, ulong physicalMask,
        ulong highEfficiencyMask, uint cacheSizeBytes)
    {
        ProcessorGroup = processorGroup;
        LogicalMask = logicalMask;
        PhysicalMask = physicalMask != 0 ? physicalMask : logicalMask;
        HighEfficiencyMask = highEfficiencyMask != 0 ? highEfficiencyMask : logicalMask;
        CacheSizeBytes = cacheSizeBytes;
        LogicalThreadCount = VoxelHardwareTopology.PopCount(logicalMask);
        PhysicalCoreCount = VoxelHardwareTopology.PopCount(PhysicalMask);
        HighEfficiencyThreadCount = VoxelHardwareTopology.PopCount(HighEfficiencyMask);
    }

    /// <summary>The OS processor group (0 on systems with &lt;= 64 logical processors).</summary>
    public ushort ProcessorGroup { get; }
    /// <summary>The process-allowed logical processor bitmask sharing this L3 cache.</summary>
    public ulong LogicalMask { get; }
    /// <summary>The process-allowed physical-core bitmask (one logical CPU per core) sharing this L3 cache.</summary>
    public ulong PhysicalMask { get; }
    /// <summary>The process-allowed highest-efficiency (P-core) logical bitmask within this L3 cache.</summary>
    public ulong HighEfficiencyMask { get; }
    /// <summary>The reported L3 cache size in bytes, or 0 when unavailable.</summary>
    public uint CacheSizeBytes { get; }
    /// <summary>The number of process-allowed logical threads in this L3 domain.</summary>
    public int LogicalThreadCount { get; }
    /// <summary>The number of process-allowed physical cores in this L3 domain.</summary>
    public int PhysicalCoreCount { get; }
    /// <summary>The number of process-allowed highest-efficiency logical threads in this L3 domain.</summary>
    public int HighEfficiencyThreadCount { get; }
}

/// <summary>Controls how Voxtree's adaptive multi-threaded worker pool places shard threads across L3 domains.</summary>
public enum VoxelThreadPlacementMode
{
    /// <summary>
    /// Confines shard threads to the last L3 domain when capacity fits, spills across additional L3 domains
    /// when load exceeds a single L3 domain, and widens affinity dynamically under external host contention.
    /// </summary>
    Adaptive = 0,
    /// <summary>Always confines shard threads to the last L3 domain when it has enough logical threads.</summary>
    LastL3Confined = 1,
    /// <summary>Prefers the first L3 domain (including Core 0), useful as a diagnostic contrast.</summary>
    FirstL3Confined = 2,
    /// <summary>Leaves worker threads unpinned to the OS scheduler.</summary>
    Unpinned = 3
}

/// <summary>
/// Discovers CPU physical cores, SMT siblings, hybrid P/E-core efficiency classes, and L3 cache (LLC) domains
/// via <c>GetLogicalProcessorInformationEx(RelationCache)</c> on Windows and sysfs on Linux.
/// </summary>
public sealed class VoxelHardwareTopology
{
    private static readonly Lazy<VoxelHardwareTopology> s_current = new(Discover);

    /// <summary>Gets the cached hardware topology discovered for the current process.</summary>
    public static VoxelHardwareTopology Current => s_current.Value;

    /// <summary>The discovered L3 cache domains intersected with the process affinity mask.</summary>
    public IReadOnlyList<VoxelL3Domain> L3Domains { get; }

    /// <summary>The total usable logical processors available to this process.</summary>
    public int LogicalProcessorCount { get; }

    /// <summary>The total usable physical cores available to this process.</summary>
    public int PhysicalCoreCount { get; }

    /// <summary>Whether simultaneous multithreading (SMT / Hyper-Threading) is active.</summary>
    public bool SmtEnabled { get; }

    /// <summary>Whether cores report heterogeneous efficiency classes (e.g. Intel hybrid P/E-cores).</summary>
    public bool IsHybrid { get; }

    /// <summary>Whether discovered L3 domains differ in cache capacity (e.g. dual-CCD X3D).</summary>
    public bool HasAsymmetricL3Cache { get; }

    /// <summary>The index of the last L3 domain (avoiding Core 0 DPCs), or -1 when no L3 domains were discovered.</summary>
    public int LastL3DomainIndex { get; }

    /// <summary>The index of the largest-capacity L3 domain, or -1 when no L3 domains were discovered.</summary>
    public int LargestL3DomainIndex { get; }

    /// <summary>The process affinity mask in processor group 0 (or 0 when unavailable).</summary>
    public ulong ProcessAffinityMask { get; }

    internal VoxelL3Domain[] DomainsArray { get; }

    private VoxelHardwareTopology(
        VoxelL3Domain[] domains,
        int logicalCount,
        int physicalCount,
        bool smtEnabled,
        bool isHybrid,
        ulong processAffinityMask)
    {
        DomainsArray = domains;
        L3Domains = domains;
        LogicalProcessorCount = Math.Max(1, logicalCount);
        PhysicalCoreCount = Math.Max(1, Math.Min(physicalCount, LogicalProcessorCount));
        SmtEnabled = smtEnabled;
        IsHybrid = isHybrid;
        ProcessAffinityMask = processAffinityMask;

        if (domains.Length == 0)
        {
            LastL3DomainIndex = -1;
            LargestL3DomainIndex = -1;
            HasAsymmetricL3Cache = false;
            return;
        }

        LastL3DomainIndex = domains.Length - 1;
        int largestIdx = LastL3DomainIndex;
        uint minSize = domains[0].CacheSizeBytes;
        uint maxSize = domains[0].CacheSizeBytes;
        for (int i = 0; i < domains.Length; i++)
        {
            uint sz = domains[i].CacheSizeBytes;
            if (sz < minSize) minSize = sz;
            if (sz > maxSize)
            {
                maxSize = sz;
                largestIdx = i;
            }
            else if (sz == maxSize && i > largestIdx)
            {
                // Break ties in favor of the highest-indexed (last) L3 domain to avoid Core 0 DPCs.
                largestIdx = i;
            }
        }
        LargestL3DomainIndex = largestIdx;
        HasAsymmetricL3Cache = domains.Length > 1 && minSize > 0 && maxSize != minSize;
    }

    /// <summary>
    /// Selects an L3 confinement mask for <paramref name="shardCount"/> communicating shard threads.
    /// Confines to the last L3 domain when <c>PopCount(mask) &gt;= shardCount</c>, avoiding Core 0 DPCs
    /// and cross-CCD Infinity Fabric coherence bouncing, while respecting hybrid P-cores and asymmetric X3D cache.
    /// </summary>
    public bool TryGetLastL3Confinement(int shardCount, out ushort processorGroup, out ulong mask,
        bool preferPhysicalCores = false, bool preferLargestCache = false)
    {
        processorGroup = 0;
        mask = 0;
        if (shardCount <= 0 || DomainsArray.Length == 0)
            return false;

        int domainIdx = preferLargestCache && HasAsymmetricL3Cache
            ? LargestL3DomainIndex
            : LastL3DomainIndex;
        ref readonly var domain = ref DomainsArray[domainIdx];

        ulong candidate = IsHybrid ? domain.HighEfficiencyMask : domain.LogicalMask;
        // On asymmetric X3D when choosing CCD0 (which hosts Core 0), strip CPU 0/1 if enough threads remain.
        if (preferLargestCache && domain.ProcessorGroup == 0 && (candidate & 1UL) != 0)
        {
            ulong noCore0 = candidate & ~3UL;
            if (PopCount(noCore0) >= shardCount)
                candidate = noCore0;
        }

        if (preferPhysicalCores)
        {
            ulong phys = candidate & domain.PhysicalMask;
            if (PopCount(phys) >= shardCount)
            {
                processorGroup = domain.ProcessorGroup;
                mask = phys;
                return true;
            }
        }

        if (PopCount(candidate) >= shardCount)
        {
            processorGroup = domain.ProcessorGroup;
            mask = candidate;
            return true;
        }

        // If hybrid P-core mask was too small, fall back to full logical mask of the last L3 domain.
        if (IsHybrid && PopCount(domain.LogicalMask) >= shardCount)
        {
            processorGroup = domain.ProcessorGroup;
            mask = domain.LogicalMask;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes the ordered per-worker processor group and affinity mask assignments, placing primary shard
    /// threads on the last L3 domain (physical cores first, then SMT siblings) and spillover workers on earlier
    /// L3 domains in reverse order (keeping Core 0 last to minimize DPC jitter).
    /// </summary>
    internal (ushort Group, ulong Mask)[] BuildWorkerAffinities(int maxWorkers, VoxelThreadPlacementMode mode)
    {
        var result = new (ushort Group, ulong Mask)[Math.Max(0, maxWorkers)];
        if (maxWorkers <= 0 || mode == VoxelThreadPlacementMode.Unpinned || DomainsArray.Length == 0)
            return result;

        if (mode == VoxelThreadPlacementMode.FirstL3Confined)
        {
            int assignedFirst = 0;
            for (int d = 0; d < DomainsArray.Length && assignedFirst < maxWorkers; d++)
            {
                ref readonly var dom = ref DomainsArray[d];
                int cap = Math.Max(1, dom.LogicalThreadCount);
                for (int k = 0; k < cap && assignedFirst < maxWorkers; k++)
                    result[assignedFirst++] = (dom.ProcessorGroup, dom.LogicalMask);
            }
            return result;
        }

        if (mode == VoxelThreadPlacementMode.LastL3Confined)
        {
            // Confine up to PopCount(lastL3Mask) workers strictly inside the last L3 domain before spilling.
            int assignedLast = 0;
            for (int d = DomainsArray.Length - 1; d >= 0 && assignedLast < maxWorkers; d--)
            {
                ref readonly var dom = ref DomainsArray[d];
                ulong mask = IsHybrid ? dom.HighEfficiencyMask : dom.LogicalMask;
                int cap = Math.Max(1, PopCount(mask));
                for (int k = 0; k < cap && assignedLast < maxWorkers; k++)
                    result[assignedLast++] = (dom.ProcessorGroup, mask);
            }
            return result;
        }

        // Rule: when last L3 domain has enough logical threads (PopCount(mask) >= shardCount),
        // confine all primary shard threads to the full last L3 domain mask so the OS scheduler
        // places workers on distinct physical cores first while still utilizing idle SMT siblings
        // inside the same L3 domain whenever the caller or OS interrupts occupy a physical core.
        if (TryGetLastL3Confinement(maxWorkers, out ushort lastGroup, out ulong lastMask))
        {
            for (int i = 0; i < maxWorkers; i++)
                result[i] = (lastGroup, lastMask);
            return result;
        }

        // Spillover across L3 domains from LAST L3 down to FIRST L3:
        // Confine workers 0 .. PopCount(lastL3Mask)-1 strictly inside the last L3 domain so any
        // concurrency <= PopCount(lastL3Mask) avoids Core 0 DPCs and cross-CCD Infinity Fabric bouncing.
        // Earlier L3 domains avoid CPU 0 until the final spillover slot.
        int assigned = 0;
        for (int d = DomainsArray.Length - 1; d >= 0 && assigned < maxWorkers; d--)
        {
            ref readonly var dom = ref DomainsArray[d];
            ulong domainMask = IsHybrid ? dom.HighEfficiencyMask : dom.LogicalMask;
            int totalCap = PopCount(domainMask);

            if (d == 0 && dom.ProcessorGroup == 0 && (domainMask & 1UL) != 0)
            {
                ulong logNoCpu0 = domainMask & ~1UL;
                int logNoCpu0Cap = PopCount(logNoCpu0);
                if (logNoCpu0Cap > 0)
                {
                    for (int k = 0; k < logNoCpu0Cap && assigned < maxWorkers; k++)
                        result[assigned++] = (dom.ProcessorGroup, logNoCpu0);
                    if (assigned < maxWorkers)
                        result[assigned++] = (dom.ProcessorGroup, domainMask);
                    continue;
                }
            }

            for (int k = 0; k < totalCap && assigned < maxWorkers; k++)
                result[assigned++] = (dom.ProcessorGroup, domainMask);
        }

        // Any remainder falls back to unpinned.
        while (assigned < maxWorkers)
            result[assigned++] = (0, 0UL);
        return result;
    }

    /// <summary>
    /// Builds per-L3-domain worker slice bounds matching <see cref="BuildWorkerAffinities"/> in Adaptive mode
    /// plus a flat logical-CPU-to-L3-domain lookup table so <see cref="VoxelWorkScheduler"/> can wake
    /// helpers sharing the caller thread's current L3 cache with zero cross-CCD Infinity Fabric hops (PAR-05b).
    /// </summary>
    internal bool TryBuildCallerLocalL3Maps(
        int maxWorkers,
        out byte[] cpuToDomain,
        out int[] domainWorkerStart,
        out int[] domainWorkerCount)
    {
        cpuToDomain = [];
        domainWorkerStart = [];
        domainWorkerCount = [];
        if (maxWorkers <= 0 || DomainsArray.Length <= 1 || TryGetLastL3Confinement(maxWorkers, out _, out _))
            return false;

        int domCount = DomainsArray.Length;
        domainWorkerStart = new int[domCount];
        domainWorkerCount = new int[domCount];

        int maxGroup = 0;
        for (int d = 0; d < domCount; d++)
        {
            if (DomainsArray[d].ProcessorGroup > maxGroup)
                maxGroup = DomainsArray[d].ProcessorGroup;
        }
        int cpuTableLen = Math.Min((maxGroup + 1) * 64, 1024);
        cpuToDomain = new byte[cpuTableLen];
        Array.Fill(cpuToDomain, (byte)0xFF);

        // Mirror BuildWorkerAffinities Adaptive spillover order exactly: d = DomainsArray.Length - 1 down to 0.
        int assigned = 0;
        for (int d = domCount - 1; d >= 0; d--)
        {
            ref readonly var dom = ref DomainsArray[d];
            ulong domainMask = IsHybrid ? dom.HighEfficiencyMask : dom.LogicalMask;
            int totalCap = PopCount(domainMask);
            int start = assigned;
            int take = Math.Min(totalCap, Math.Max(0, maxWorkers - assigned));
            domainWorkerStart[d] = start;
            domainWorkerCount[d] = take;
            assigned += take;

            int groupBase = dom.ProcessorGroup * 64;
            ulong bits = dom.LogicalMask;
            while (bits != 0UL)
            {
#if NET10_0_OR_GREATER
                int bit = BitOperations.TrailingZeroCount(bits);
#else
                int bit = Tree64BitOps.TrailingZeroCount(bits);
#endif
                int cpuIdx = groupBase + bit;
                if ((uint)cpuIdx < (uint)cpuTableLen)
                    cpuToDomain[cpuIdx] = (byte)d;
                bits &= bits - 1UL;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes the physical-cores-first wake order matching <see cref="BuildWorkerAffinities"/> in Adaptive mode:
    /// last-L3 physical workers first, then earlier-L3 non-CPU0 physical workers, then last-L3 SMT workers,
    /// then earlier-L3 SMT and Core 0 workers last.
    /// </summary>
    internal int[] BuildPhysicalFirstWorkerOrder(int maxWorkers)
    {
        var order = new int[Math.Max(0, maxWorkers)];
        if (maxWorkers <= 0) return order;
        if (DomainsArray.Length <= 1 || TryGetLastL3Confinement(maxWorkers, out _, out _))
        {
            for (int i = 0; i < maxWorkers; i++) order[i] = i;
            return order;
        }

        var isPhysical = new bool[maxWorkers];
        int assigned = 0;
        for (int d = DomainsArray.Length - 1; d >= 0 && assigned < maxWorkers; d--)
        {
            ref readonly var dom = ref DomainsArray[d];
            ulong domainMask = IsHybrid ? dom.HighEfficiencyMask : dom.LogicalMask;
            ulong physMask = domainMask & dom.PhysicalMask;
            if (physMask == 0) physMask = domainMask;

            if (d == 0 && dom.ProcessorGroup == 0 && (domainMask & 1UL) != 0)
            {
                int physNoCpu0Cap = PopCount(physMask & ~1UL);
                int totalCap = PopCount(domainMask);
                for (int k = 0; k < physNoCpu0Cap && assigned < maxWorkers; k++)
                    isPhysical[assigned++] = true;
                for (int k = physNoCpu0Cap; k < totalCap && assigned < maxWorkers; k++)
                    isPhysical[assigned++] = false;
                continue;
            }

            int domPhysCap = PopCount(physMask);
            int domTotalCap = PopCount(domainMask);
            for (int k = 0; k < domPhysCap && assigned < maxWorkers; k++)
                isPhysical[assigned++] = true;
            for (int k = domPhysCap; k < domTotalCap && assigned < maxWorkers; k++)
                isPhysical[assigned++] = false;
        }

        int pos = 0;
        for (int i = 0; i < maxWorkers; i++)
            if (isPhysical[i]) order[pos++] = i;
        for (int i = 0; i < maxWorkers; i++)
            if (!isPhysical[i]) order[pos++] = i;
        return order;
    }

    internal static bool TrySetCurrentThreadAffinity(ushort group, ulong mask, out GroupAffinity previous)
    {
        previous = default;
        if (mask == 0) return false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var desired = new GroupAffinity
            {
                Mask = new UIntPtr(mask),
                Group = group
            };
            return SetThreadGroupAffinity(GetCurrentThread(), ref desired, out previous);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && group == 0)
        {
            return TrySetLinuxThreadAffinity(mask);
        }

        return false;
    }

    internal static void TryRestoreCurrentThreadAffinity(in GroupAffinity previous)
    {
        if (previous.Mask == UIntPtr.Zero) return;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var restore = previous;
            SetThreadGroupAffinity(GetCurrentThread(), ref restore, out _);
        }
    }

    internal static bool TryClearCurrentThreadAffinity(ulong processMask)
    {
        if (processMask == 0) return false;
        return TrySetCurrentThreadAffinity(0, processMask, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PopCount(ulong value)
    {
#if NET10_0_OR_GREATER
        return BitOperations.PopCount(value);
#else
        value -= (value >> 1) & 0x5555555555555555UL;
        value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
        return (int)((((value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
#endif
    }

    private static VoxelHardwareTopology Discover()
    {
        int envProcs = Math.Max(1, Environment.ProcessorCount);
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return DiscoverWindows(envProcs);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return DiscoverLinux(envProcs);
        }
        catch
        {
            // Clean unpinned fallback on restricted/sandboxed hosts.
        }
        return CreateFallback(envProcs);
    }

    private static VoxelHardwareTopology CreateFallback(int envProcs)
    {
        ulong mask = envProcs >= 64 ? ulong.MaxValue : (1UL << envProcs) - 1UL;
        return new VoxelHardwareTopology([], envProcs, envProcs, smtEnabled: false, isHybrid: false, mask);
    }

    private static VoxelHardwareTopology DiscoverWindows(int envProcs)
    {
        ulong processMask = 0;
        if (GetProcessAffinityMask(GetCurrentProcess(), out UIntPtr procAff, out _))
            processMask = procAff.ToUInt64();
        if (processMask == 0)
            processMask = envProcs >= 64 ? ulong.MaxValue : (1UL << envProcs) - 1UL;

        // 1. Discover physical cores, SMT, and hybrid EfficiencyClass via RelationProcessorCore (0).
        var physicalMasksByGroup = new Dictionary<ushort, ulong>();
        var coreEntries = new List<(ushort Group, ulong Mask, byte Efficiency)>();
        bool smtDetected = false;
        byte minEff = byte.MaxValue;
        byte maxEff = 0;
        int totalPhysical = 0;
        int totalLogical = 0;

        if (TryQueryLogicalProcessorInfo(RelationProcessorCore, out byte[]? coreBuf) && coreBuf is not null)
        {
            int gaSize = IntPtr.Size == 8 ? 16 : 12;
            int offset = 0;
            while (offset + 32 <= coreBuf.Length)
            {
                int rel = BinaryPrimitives.ReadInt32LittleEndian(coreBuf.AsSpan(offset, 4));
                int size = BinaryPrimitives.ReadInt32LittleEndian(coreBuf.AsSpan(offset + 4, 4));
                if (size <= 0 || offset + size > coreBuf.Length) break;

                if (rel == RelationProcessorCore && size >= 32 + gaSize)
                {
                    byte flags = coreBuf[offset + 8];
                    byte eff = coreBuf[offset + 9];
                    ushort groupCount = BinaryPrimitives.ReadUInt16LittleEndian(coreBuf.AsSpan(offset + 30, 2));
                    if (groupCount == 0) groupCount = 1;
                    if ((flags & 1) != 0) smtDetected = true;

                    for (int g = 0; g < groupCount; g++)
                    {
                        int gaOff = offset + 32 + g * gaSize;
                        if (gaOff + gaSize > offset + size) break;
                        ulong rawMask = ReadUIntPtr(coreBuf, gaOff);
                        ushort group = BinaryPrimitives.ReadUInt16LittleEndian(coreBuf.AsSpan(gaOff + IntPtr.Size, 2));
                        ulong allowed = group == 0 ? (rawMask & processMask) : rawMask;
                        if (allowed == 0) continue;

                        if (eff < minEff) minEff = eff;
                        if (eff > maxEff) maxEff = eff;
                        int bits = PopCount(allowed);
                        if (bits > 1) smtDetected = true;
                        totalLogical += bits;
                        totalPhysical++;

                        ulong lowestBit = allowed & (0UL - allowed);
                        physicalMasksByGroup.TryGetValue(group, out ulong existingPhys);
                        physicalMasksByGroup[group] = existingPhys | lowestBit;
                        coreEntries.Add((group, allowed, eff));
                    }
                }
                offset += size;
            }
        }

        bool isHybrid = coreEntries.Count > 0 && maxEff > minEff;
        var highEffMasksByGroup = new Dictionary<ushort, ulong>();
        if (isHybrid)
        {
            foreach (var entry in coreEntries)
            {
                if (entry.Efficiency == maxEff)
                {
                    highEffMasksByGroup.TryGetValue(entry.Group, out ulong existing);
                    highEffMasksByGroup[entry.Group] = existing | entry.Mask;
                }
            }
        }

        // 2. Discover L3 cache domains via GetLogicalProcessorInformationEx(RelationCache = 2).
        var domains = new List<VoxelL3Domain>();
        var seen = new HashSet<(ushort Group, ulong Mask)>();

        if (TryQueryLogicalProcessorInfo(RelationCache, out byte[]? cacheBuf) && cacheBuf is not null)
        {
            int gaSize = IntPtr.Size == 8 ? 16 : 12;
            int offset = 0;
            while (offset + 40 <= cacheBuf.Length)
            {
                int rel = BinaryPrimitives.ReadInt32LittleEndian(cacheBuf.AsSpan(offset, 4));
                int size = BinaryPrimitives.ReadInt32LittleEndian(cacheBuf.AsSpan(offset + 4, 4));
                if (size <= 0 || offset + size > cacheBuf.Length) break;

                if (rel == RelationCache && size >= 40 + gaSize)
                {
                    byte level = cacheBuf[offset + 8];
                    uint cacheSize = BinaryPrimitives.ReadUInt32LittleEndian(cacheBuf.AsSpan(offset + 12, 4));
                    int cacheType = BinaryPrimitives.ReadInt32LittleEndian(cacheBuf.AsSpan(offset + 16, 4));

                    // Level 3 Unified (0) or Data (2) cache domain.
                    if (level == 3 && (cacheType == 0 || cacheType == 2))
                    {
                        ushort groupCount = BinaryPrimitives.ReadUInt16LittleEndian(cacheBuf.AsSpan(offset + 38, 2));
                        if (groupCount == 0) groupCount = 1;

                        for (int g = 0; g < groupCount; g++)
                        {
                            int gaOff = offset + 40 + g * gaSize;
                            if (gaOff + gaSize > offset + size) break;
                            ulong rawMask = ReadUIntPtr(cacheBuf, gaOff);
                            ushort group = BinaryPrimitives.ReadUInt16LittleEndian(cacheBuf.AsSpan(gaOff + IntPtr.Size, 2));
                            ulong allowed = group == 0 ? (rawMask & processMask) : rawMask;
                            if (allowed == 0 || !seen.Add((group, allowed))) continue;

                            physicalMasksByGroup.TryGetValue(group, out ulong groupPhys);
                            ulong domainPhys = allowed & groupPhys;
                            if (domainPhys == 0) domainPhys = allowed;

                            ulong domainHighEff = allowed;
                            if (isHybrid && highEffMasksByGroup.TryGetValue(group, out ulong groupHe))
                            {
                                ulong masked = allowed & groupHe;
                                if (masked != 0) domainHighEff = masked;
                            }

                            domains.Add(new VoxelL3Domain(group, allowed, domainPhys, domainHighEff, cacheSize));
                        }
                    }
                }
                offset += size;
            }
        }

        // Order domains deterministically by (ProcessorGroup, lowest CPU bit) so domains[^1] is always the last L3 domain.
        domains.Sort(static (a, b) =>
        {
            int cmp = a.ProcessorGroup.CompareTo(b.ProcessorGroup);
            return cmp != 0 ? cmp : a.LogicalMask.CompareTo(b.LogicalMask);
        });

        int logicalCount = totalLogical > 0 ? totalLogical : PopCount(processMask);
        if (logicalCount <= 0) logicalCount = envProcs;
        int physicalCount = totalPhysical > 0 ? totalPhysical : logicalCount;

        return new VoxelHardwareTopology(
            domains.ToArray(),
            logicalCount,
            physicalCount,
            smtDetected,
            isHybrid,
            processMask);
    }

    private static VoxelHardwareTopology DiscoverLinux(int envProcs)
    {
        const string cpuRoot = "/sys/devices/system/cpu";
        if (!Directory.Exists(cpuRoot))
            return CreateFallback(envProcs);

        ulong processMask = envProcs >= 64 ? ulong.MaxValue : (1UL << envProcs) - 1UL;
        var domains = new List<VoxelL3Domain>();
        var seenL3 = new HashSet<ulong>();
        ulong physMaskAll = 0;
        bool smt = false;

        for (int cpu = 0; cpu < Math.Min(envProcs, 64); cpu++)
        {
            string sibPath = $"{cpuRoot}/cpu{cpu}/topology/thread_siblings_list";
            if (File.Exists(sibPath))
            {
                ulong sibMask = ParseCpuList(File.ReadAllText(sibPath)) & processMask;
                if (sibMask != 0)
                {
                    if (PopCount(sibMask) > 1) smt = true;
                    physMaskAll |= sibMask & (0UL - sibMask);
                }
            }

            string l3Path = $"{cpuRoot}/cpu{cpu}/cache/index3/shared_cpu_list";
            if (File.Exists(l3Path))
            {
                ulong l3Mask = ParseCpuList(File.ReadAllText(l3Path)) & processMask;
                if (l3Mask != 0 && seenL3.Add(l3Mask))
                {
                    uint sizeBytes = 0;
                    string szPath = $"{cpuRoot}/cpu{cpu}/cache/index3/size";
                    if (File.Exists(szPath)) sizeBytes = ParseCacheSizeBytes(File.ReadAllText(szPath));
                    domains.Add(new VoxelL3Domain(0, l3Mask, l3Mask, l3Mask, sizeBytes));
                }
            }
        }

        if (physMaskAll != 0 && domains.Count > 0)
        {
            for (int i = 0; i < domains.Count; i++)
            {
                var d = domains[i];
                ulong phys = d.LogicalMask & physMaskAll;
                domains[i] = new VoxelL3Domain(0, d.LogicalMask, phys != 0 ? phys : d.LogicalMask, d.LogicalMask, d.CacheSizeBytes);
            }
        }

        domains.Sort(static (a, b) => a.LogicalMask.CompareTo(b.LogicalMask));
        int physCount = physMaskAll != 0 ? PopCount(physMaskAll) : envProcs;
        return new VoxelHardwareTopology(domains.ToArray(), envProcs, physCount, smt, isHybrid: false, processMask);
    }

    private static ulong ParseCpuList(string text)
    {
        ulong mask = 0;
        foreach (string part in text.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (int.TryParse(part, out int id) && (uint)id < 64)
                    mask |= 1UL << id;
            }
            else if (int.TryParse(part.Substring(0, dash), out int start) &&
                     int.TryParse(part.Substring(dash + 1), out int end))
            {
                for (int id = Math.Max(0, start); id <= Math.Min(63, end); id++)
                    mask |= 1UL << id;
            }
        }
        return mask;
    }

    private static uint ParseCacheSizeBytes(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return 0;
        uint mul = 1;
        char last = text[text.Length - 1];
        if (last is 'K' or 'k') { mul = 1024; text = text.Substring(0, text.Length - 1); }
        else if (last is 'M' or 'm') { mul = 1024 * 1024; text = text.Substring(0, text.Length - 1); }
        return uint.TryParse(text, out uint v) ? unchecked(v * mul) : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUIntPtr(byte[] buf, int offset) =>
        IntPtr.Size == 8
            ? BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset, 8))
            : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset, 4));

    private static bool TryQueryLogicalProcessorInfo(int relationship, out byte[]? buffer)
    {
        buffer = null;
        uint length = 0;
        GetLogicalProcessorInformationEx(relationship, null, ref length);
        if (length == 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            return false;

        var data = new byte[length];
        if (!GetLogicalProcessorInformationEx(relationship, data, ref length))
            return false;

        buffer = data;
        return true;
    }

    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;
    private const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GroupAffinity
    {
        public UIntPtr Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        [Out] byte[]? buffer,
        ref uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(
        IntPtr hProcess,
        out UIntPtr lpProcessAffinityMask,
        out UIntPtr lpSystemAffinityMask);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(
        IntPtr hThread,
        ref GroupAffinity groupAffinity,
        out GroupAffinity previousGroupAffinity);

    private static bool TrySetLinuxThreadAffinity(ulong mask)
    {
        try
        {
            ulong[] set = [mask];
            return LinuxSchedSetAffinity(0, (IntPtr)sizeof(ulong), set) == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "sched_setaffinity", SetLastError = true)]
    private static extern int LinuxSchedSetAffinity(int pid, IntPtr cpusetsize, ulong[] mask);
}
