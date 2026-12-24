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
}
