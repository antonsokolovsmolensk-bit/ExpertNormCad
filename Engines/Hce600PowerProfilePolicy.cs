using System;
using System.Diagnostics;
using System.Globalization;

namespace ExpertNormCAD.Engines;

/// <summary>Resolves the HCE600 equipment power profile and its CPU limits.</summary>
public static class Hce600PowerProfilePolicy
{
    public const string Auto = "Auto";
    public const string LaptopSafe = "LaptopSafe";
    public const string WorkstationMaximum = "WorkstationMaximum";

    public sealed record HardwareInfo(int LogicalProcessors, int PhysicalCores, int DedicatedGpuMemoryMb)
    {
        public bool HasWorkstationGpu => DedicatedGpuMemoryMb >= 6144;
        public bool MeetsWorkstationThreshold => LogicalProcessors >= 16 && PhysicalCores >= 8 && HasWorkstationGpu;
    }

    public sealed record EffectiveProfile(string Key, string Name, int CpuLimitPercent,
        int WorkerThreads, int AllowedLogicalProcessors, string Priority, HardwareInfo Hardware);

    private static readonly Lazy<HardwareInfo> Hardware = new(DetectHardware);

    public static EffectiveProfile Resolve(string? configuredProfile, int? logicalProcessorOverride = null,
        int? physicalCoreOverride = null, int? vramMbOverride = null)
    {
        HardwareInfo detected = logicalProcessorOverride.HasValue && physicalCoreOverride.HasValue && vramMbOverride.HasValue
            ? new HardwareInfo(logicalProcessorOverride.Value, physicalCoreOverride.Value, vramMbOverride.Value)
            : Hardware.Value;
        int logical = Math.Max(1, logicalProcessorOverride ?? detected.LogicalProcessors);
        int physical = Math.Max(1, physicalCoreOverride ?? detected.PhysicalCores);
        int vram = Math.Max(0, vramMbOverride ?? detected.DedicatedGpuMemoryMb);
        var actual = new HardwareInfo(logical, physical, vram);
        string selected = string.IsNullOrWhiteSpace(configuredProfile) ? Auto : configuredProfile.Trim();
        if (selected == Auto)
            selected = actual.MeetsWorkstationThreshold ? WorkstationMaximum : LaptopSafe;
        if (selected != LaptopSafe && selected != WorkstationMaximum)
            selected = actual.MeetsWorkstationThreshold ? WorkstationMaximum : LaptopSafe;

        bool workstation = selected == WorkstationMaximum;
        int threads = workstation ? Math.Max(1, logical - 2) : Math.Min(8, logical);
        int allowed = workstation ? logical : Math.Min(8, logical);
        return new EffectiveProfile(selected,
            workstation ? "Рабочая станция / Максимальный" : "Ноутбук / Щадящий",
            workstation ? 90 : 60, threads, allowed, "Normal", actual);
    }

    public static string Describe(EffectiveProfile profile)
        => $"{profile.Name}: CPU ≤{profile.CpuLimitPercent}%, {profile.WorkerThreads} потоков, " +
           $"{profile.Priority}; GPU VRAM {profile.Hardware.DedicatedGpuMemoryMb / 1024.0:F1} ГБ; " +
           $"{profile.Hardware.PhysicalCores} физических ядер / {profile.Hardware.LogicalProcessors} логических потоков";

    private static HardwareInfo DetectHardware()
    {
        int logical = Math.Max(1, Environment.ProcessorCount);
        int physical = Math.Max(1, logical / 2);
        int vramMb = 0;
        if (!OperatingSystem.IsWindows())
            return new HardwareInfo(logical, physical, vramMb);

        try
        {
            string script = "(Get-CimInstance Win32_Processor | Measure-Object -Property NumberOfCores -Sum).Sum";
            string? coreText = RunHidden("powershell.exe", "-NoProfile -NonInteractive -Command \"" + script + "\"");
            if (int.TryParse(coreText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cores) && cores > 0)
                physical = cores;
        }
        catch { }

        try
        {
            string? gpuText = RunHidden("nvidia-smi.exe", "--query-gpu=memory.total --format=csv,noheader,nounits");
            if (!string.IsNullOrWhiteSpace(gpuText))
            {
                foreach (string line in gpuText.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                        vramMb = Math.Max(vramMb, value);
            }
        }
        catch { }

        // AMD/other Windows display drivers may not provide nvidia-smi. Read the
        // adapter's reported dedicated-memory registry value as a fallback.
        if (vramMb == 0)
        {
            try
            {
                const string script = "$v=Get-ChildItem 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Video' -Recurse -ErrorAction SilentlyContinue | ForEach-Object { (Get-ItemProperty $_.PSPath -Name 'HardwareInformation.qwMemorySize' -ErrorAction SilentlyContinue).'HardwareInformation.qwMemorySize' } | Where-Object { $_ -gt 0 }; if ($v) { [math]::Floor(($v | Measure-Object -Maximum).Maximum / 1MB) }";
                string? memoryText = RunHidden("powershell.exe", "-NoProfile -NonInteractive -Command \"" + script + "\"");
                if (int.TryParse(memoryText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int registryVram))
                    vramMb = Math.Max(vramMb, registryVram);
            }
            catch { }
        }

        return new HardwareInfo(logical, physical, vramMb);
    }

    private static string? RunHidden(string fileName, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        if (!process.Start()) return null;
        if (!process.WaitForExit(2500))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        return process.ExitCode == 0 ? process.StandardOutput.ReadToEnd() : null;
    }
}
