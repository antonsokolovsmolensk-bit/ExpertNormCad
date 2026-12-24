using System;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Conservative CPU budget for the owner's 16 GB Ryzen laptop.
/// Limits worker concurrency without removing candidate edges, frames or geometry.
/// </summary>
public static class Hce600LaptopComputePolicy
{
    public const int MaxColmapWorkerThreads = 2;
    public const int MaxOpenMvsWorkerThreads = 2;

    public static int ClampColmapThreads(int requested)
        => Math.Clamp(requested, 1, MaxColmapWorkerThreads);

    public static int GetAllowedLogicalProcessors(int logicalProcessors, bool highLoad)
    {
        int logical = Math.Max(1, logicalProcessors);
        int target = highLoad ? 1 : MaxColmapWorkerThreads;
        return Math.Min(logical, target);
    }

    public static long GetAffinityMask(int logicalProcessors, bool highLoad)
    {
        int allowed = GetAllowedLogicalProcessors(logicalProcessors, highLoad);
        return allowed >= 63 ? long.MaxValue : (1L << allowed) - 1L;
    }

    /// <summary>
    /// Windows Job Object CPU rate uses 1/100th of one percent of total machine capacity.
    /// The hard cap is equivalent to the normal two-logical-CPU budget.
    /// Adaptive high-load mode further narrows affinity to one CPU for the whole process tree.
    /// </summary>
    public static int GetJobCpuRateLimit(int logicalProcessors)
    {
        int logical = Math.Max(1, logicalProcessors);
        int allowed = Math.Min(logical, MaxColmapWorkerThreads);
        return Math.Clamp((int)((long)allowed * 10000 / logical), 1, 10000);
    }
}
