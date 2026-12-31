using System;

namespace ExpertNormCAD.Engines;

/// <summary>Two explicit CPU profiles. Safe is the default; Balanced is opt-in.</summary>
public static class Hce600LaptopComputePolicy
{
    public const int MaxColmapWorkerThreads = 6;
    public const int MaxBalancedColmapWorkerThreads = 8;
    public const int MaxOpenMvsWorkerThreads = 2;
    public const int MaxBalancedOpenMvsWorkerThreads = 8;

    public static string GetProfileName(bool balancedMode)
        => balancedMode ? "Balanced" : "Laptop Safe";

    public static string DescribeAdaptiveLimits(int logicalProcessors, bool highLoad, bool balancedMode)
    {
        int allowed = GetAllowedLogicalProcessors(logicalProcessors, balancedMode ? false : highLoad, balancedMode);
        string priority = balancedMode ? "Normal" : highLoad ? "Idle" : "BelowNormal";
        int jobLimit = GetJobCpuRateLimit(logicalProcessors, balancedMode);
        string adaptation = balancedMode
            ? "адаптивное понижение не применяется"
            : highLoad
                ? "высокая нагрузка: affinity снижена до 3 CPU и Idle priority"
                : "штатный режим: до 6 CPU и BelowNormal priority";
        return $"{GetProfileName(balancedMode)}: максимум {allowed} логических CPU; {priority} priority; " +
            $"Job Object {jobLimit / 100}%; {adaptation}";
    }

    public static int ClampColmapThreads(int requested, bool balancedMode = false)
        => Math.Clamp(requested, 1, balancedMode ? MaxBalancedColmapWorkerThreads : MaxColmapWorkerThreads);

    public static int GetAllowedLogicalProcessors(int logicalProcessors, bool highLoad,
        bool balancedMode = false)
    {
        int logical = Math.Max(1, logicalProcessors);
        int target = balancedMode ? (highLoad ? 6 : MaxBalancedColmapWorkerThreads)
            : (highLoad ? 3 : MaxColmapWorkerThreads);
        return Math.Min(logical, target);
    }

    public static long GetAffinityMask(int logicalProcessors, bool highLoad, bool balancedMode = false)
    {
        int allowed = GetAllowedLogicalProcessors(logicalProcessors, highLoad, balancedMode);
        return allowed >= 63 ? long.MaxValue : (1L << allowed) - 1L;
    }

    /// <summary>Job Object CPU rate uses 1/100th of one percent of total machine capacity.</summary>
    public static int GetJobCpuRateLimit(int logicalProcessors, bool balancedMode = false)
    {
        _ = Math.Max(1, logicalProcessors);
        return balancedMode ? 6000 : 5500;
    }
}
