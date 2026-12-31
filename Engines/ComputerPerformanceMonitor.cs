using System;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Samples whole-machine and ExpertNormCAD process load during long-running photogrammetry.
    /// Uses Windows kernel counters and GlobalMemoryStatusEx; sampling is lightweight.
    /// Heavy registered process trees receive below-normal priority, or idle priority under high system load / low free RAM, plus adaptive CPU affinity;
    /// the user's power plan and sleep settings are never changed.
    /// </summary>
    internal sealed class ComputerPerformanceMonitor : IDisposable
    {
        private static readonly ConcurrentDictionary<int, Process> ChildProcesses = new();

        public static void RegisterHeavyChild(Process process)
        {
            if (process == null) return;
            try
            {
                if (process.HasExited) return;
                process.PriorityClass = ProcessPriorityClass.Normal;
                ChildProcesses[process.Id] = process;
                ApplyChildLimits(process, highLoad: false);
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogWarning("Ресурсы компьютера",
                    "Не удалось применить начальное ограничение дочернего процесса: " + ex.GetType().Name);
            }
        }

        public static void UnregisterHeavyChild(Process process)
        {
            if (process == null) return;
            try { ChildProcesses.TryRemove(process.Id, out _); } catch { }
        }

        private static void ApplyChildLimits(Process process, bool highLoad)
        {
            try
            {
                if (process.HasExited) { ChildProcesses.TryRemove(process.Id, out _); return; }
                var profile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
                int allowed = profile.AllowedLogicalProcessors;
                if (highLoad)
                    allowed = Math.Min(allowed, profile.Key == Hce600PowerProfilePolicy.LaptopSafe ? 3 : 8);
                long mask = allowed >= 63 ? long.MaxValue : (1L << allowed) - 1L;
                ProcessPriorityClass priority = ProcessPriorityClass.Normal;
                // The tracked process can be cmd.exe; COLMAP itself may be its descendant.
                // Re-apply limits to every current descendant, not only the launcher wrapper.
                int applied = ProcessTreeResourceLimiter.Apply(process, mask, priority);
                if (applied == 0)
                {
                    process.ProcessorAffinity = new IntPtr(mask);
                    process.PriorityClass = priority;
                }
            }
            catch { }
        }

        private static bool IsHighSystemLoad(double systemCpuPct, double availableRamGb)
            => systemCpuPct >= 82.0 ||
               (!double.IsNaN(availableRamGb) && availableRamGb < 3.0);

        private static void ApplyAdaptiveLimits(double systemCpuPct, double availableRamGb)
        {
            var profile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
            bool highLoad = profile.Key == Hce600PowerProfilePolicy.LaptopSafe
                ? IsHighSystemLoad(systemCpuPct, availableRamGb)
                : (!double.IsNaN(availableRamGb) && availableRamGb < 3.0);
            foreach (var pair in ChildProcesses.ToArray())
                ApplyChildLimits(pair.Value, highLoad);
        }
        private readonly string _operation;
        private readonly Action<string>? _snapshotCallback;
        private readonly Process _process;
        private readonly Timer _timer;
        private readonly object _sync = new();
        private ulong _lastIdle, _lastKernel, _lastUser;
        private TimeSpan _lastProcessCpu;
        private long _lastSampleTicks;
        private bool _disposed;

        private ComputerPerformanceMonitor(string operation, Action<string>? snapshotCallback)
        {
            _operation = operation;
            _snapshotCallback = snapshotCallback;
            _process = Process.GetCurrentProcess();
            CaptureCounters();
            _timer = new Timer(Sample, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
            var profile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
            SessionBlackBoxLogger.Log("Ресурсы компьютера",
                $"Мониторинг нагрузки запущен: {_operation}. Активный профиль: {profile.Name}; потолок CPU ≤{profile.CpuLimitPercent}%.",
                new System.Collections.Generic.Dictionary<string, string>
                {
                    ["Логических_процессоров"] = profile.Hardware.LogicalProcessors.ToString(CultureInfo.InvariantCulture),
                    ["Физических_ядер"] = profile.Hardware.PhysicalCores.ToString(CultureInfo.InvariantCulture),
                    ["GPU_VRAM_МБ"] = profile.Hardware.DedicatedGpuMemoryMb.ToString(CultureInfo.InvariantCulture),
                    ["Профиль_нагрузки"] = profile.Name,
                    ["COLMAP_потоки_максимум"] = profile.WorkerThreads.ToString(CultureInfo.InvariantCulture),
                    ["Job_Object_CPU_лимит_процент"] = profile.CpuLimitPercent.ToString(CultureInfo.InvariantCulture),
                    ["Интервал_сэмплирования_сек"] = "3"
                });
        }

        public static string GetPreflightSummary(string workingDirectory)
        {
            string ram = "RAM н/д";
            var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref memory))
                ram = $"RAM {memory.ullAvailPhys / 1073741824.0:F1}/{memory.ullTotalPhys / 1073741824.0:F1} ГБ свободно/всего";

            string disk = "свободное место н/д";
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(workingDirectory)) ?? string.Empty;
                var drive = DriveInfo.GetDrives().FirstOrDefault(d =>
                    d.IsReady && string.Equals(d.Name, root, StringComparison.OrdinalIgnoreCase));
                if (drive != null)
                    disk = $"на диске свободно {drive.AvailableFreeSpace / 1073741824.0:F1} ГБ";
            }
            catch { }

            var profile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
            return $"CPU {profile.Hardware.PhysicalCores} физических ядер / {profile.Hardware.LogicalProcessors} логических потоков; профиль {profile.Name}; потолок CPU ≤{profile.CpuLimitPercent}%; COLMAP/OpenMVS до {profile.WorkerThreads} потоков; выделенная память GPU {profile.Hardware.DedicatedGpuMemoryMb / 1024.0:F1} ГБ; {ram}; {disk}; GPU compute: CPU-only backend, CUDA отключён.";
        }

        public static ComputerPerformanceMonitor Start(string operation, Action<string>? snapshotCallback = null)
            => new ComputerPerformanceMonitor(operation, snapshotCallback);

        public static double GetAvailableMemoryGb()
        {
            var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref memory) ? memory.ullAvailPhys / 1073741824.0 : double.NaN;
        }

        private void CaptureCounters()
        {
            try
            {
                _process.Refresh();
                _lastProcessCpu = _process.TotalProcessorTime;
                _lastSampleTicks = Stopwatch.GetTimestamp();
                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    _lastIdle = ToUInt64(idle);
                    _lastKernel = ToUInt64(kernel);
                    _lastUser = ToUInt64(user);
                }
            }
            catch { }
        }

        private void Sample(object? state)
        {
            lock (_sync)
            {
                if (_disposed) return;
                try
                {
                    _process.Refresh();
                    long nowTicks = Stopwatch.GetTimestamp();
                    TimeSpan processCpu = _process.TotalProcessorTime;
                    double elapsedMs = Math.Max(1.0, (nowTicks - _lastSampleTicks) * 1000.0 / Stopwatch.Frequency);
                    double processCpuPct = Math.Clamp((processCpu - _lastProcessCpu).TotalMilliseconds /
                        (elapsedMs * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0.0, 100.0);

                    string systemCpu = "н/д";
                    double systemCpuPct = double.NaN;
                    if (GetSystemTimes(out var idle, out var kernel, out var user))
                    {
                        ulong idleNow = ToUInt64(idle), kernelNow = ToUInt64(kernel), userNow = ToUInt64(user);
                        ulong idleDelta = idleNow >= _lastIdle ? idleNow - _lastIdle : 0;
                        ulong kernelDelta = kernelNow >= _lastKernel ? kernelNow - _lastKernel : 0;
                        ulong userDelta = userNow >= _lastUser ? userNow - _lastUser : 0;
                        ulong totalDelta = kernelDelta + userDelta;
                        if (totalDelta > 0)
                        {
                            systemCpuPct = Math.Clamp((1.0 - (double)idleDelta / totalDelta) * 100.0, 0.0, 100.0);
                            systemCpu = systemCpuPct.ToString("F1", CultureInfo.InvariantCulture) + "%";
                        }
                        _lastIdle = idleNow; _lastKernel = kernelNow; _lastUser = userNow;
                    }

                    var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                    string ram = "н/д";
                    double availableRamGb = double.NaN, totalRamGb = double.NaN;
                    if (GlobalMemoryStatusEx(ref memory))
                    {
                        availableRamGb = memory.ullAvailPhys / 1073741824.0;
                        totalRamGb = memory.ullTotalPhys / 1073741824.0;
                        ram = $"{availableRamGb:F1}/{totalRamGb:F1} ГБ свободно/всего";
                    }

                    var profile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
                    bool highLoad = profile.Key == Hce600PowerProfilePolicy.LaptopSafe
                        ? (!double.IsNaN(systemCpuPct) && IsHighSystemLoad(systemCpuPct, availableRamGb))
                        : (!double.IsNaN(availableRamGb) && availableRamGb < 3.0);
                    if (!double.IsNaN(systemCpuPct))
                        ApplyAdaptiveLimits(systemCpuPct, availableRamGb);
                    int allowedChildCpus = profile.AllowedLogicalProcessors;
                    if (highLoad)
                        allowedChildCpus = Math.Min(allowedChildCpus,
                            profile.Key == Hce600PowerProfilePolicy.LaptopSafe ? 3 : 8);
                    long childAffinityMask = allowedChildCpus >= 63 ? long.MaxValue : (1L << allowedChildCpus) - 1L;
                    string childPriority = "Normal";

                    SessionBlackBoxLogger.Log("Ресурсы компьютера",
                        $"Снимок нагрузки: {_operation}.",
                        new System.Collections.Generic.Dictionary<string, string>
                        {
                            ["ЦП_вся_система"] = systemCpu,
                            ["ЦП_процесс_процент_от_всех_ядер"] = processCpuPct.ToString("F1", CultureInfo.InvariantCulture) + "%",
                            ["ОЗУ_системы_свободно_всего"] = ram,
                            ["ОЗУ_системы_свободно_ГБ"] = double.IsNaN(availableRamGb) ? "н/д" : availableRamGb.ToString("F2", CultureInfo.InvariantCulture),
                            ["ОЗУ_системы_всего_ГБ"] = double.IsNaN(totalRamGb) ? "н/д" : totalRamGb.ToString("F2", CultureInfo.InvariantCulture),
                            ["ОЗУ_процесса_рабочий_набор_МБ"] = (_process.WorkingSet64 / 1048576.0).ToString("F0", CultureInfo.InvariantCulture),
                            ["ОЗУ_процесса_private_МБ"] = (_process.PrivateMemorySize64 / 1048576.0).ToString("F0", CultureInfo.InvariantCulture),
                            ["Потоки_процесса"] = _process.Threads.Count.ToString(CultureInfo.InvariantCulture),
                            ["Логических_процессоров"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                            ["Профиль_нагрузки"] = profile.Name,
                            ["Профиль_ключ"] = profile.Key,
                            ["Потолок_CPU_процент"] = profile.CpuLimitPercent.ToString(CultureInfo.InvariantCulture),
                            ["COLMAP_OpenMVS_потоки_лимит"] = profile.WorkerThreads.ToString(CultureInfo.InvariantCulture),
                            ["Системная_нагрузка_высокая"] = highLoad.ToString(),
                            ["Дочерние_CPU_affinity_лимит"] = allowedChildCpus.ToString(CultureInfo.InvariantCulture),
                            ["Дочерние_CPU_affinity_mask"] = "0x" + childAffinityMask.ToString("X", CultureInfo.InvariantCulture),
                            ["Дочерние_процессы_priority"] = childPriority,
                            ["Job_Object_CPU_лимит_процент"] = profile.CpuLimitPercent.ToString(CultureInfo.InvariantCulture),
                            ["Адаптивное_ограничение_дочерних_процессов"] =
                                $"{profile.Name}: CPU ≤{profile.CpuLimitPercent}%, {profile.WorkerThreads} потоков; " +
                                (highLoad && profile.Key == Hce600PowerProfilePolicy.LaptopSafe ? "высокая нагрузка: affinity снижена до 3 CPU" : "адаптивное ограничение не требуется")
                        });

                    _snapshotCallback?.Invoke($"Профиль {profile.Name}, потолок CPU ≤{profile.CpuLimitPercent}%; CPU системы {systemCpu}; CPU ExpertNormCAD {processCpuPct:F1}%; RAM {ram}; память процесса {_process.WorkingSet64 / 1048576.0:F0} МБ; {profile.WorkerThreads} рабочих потоков; GPU compute CPU-only.");
                    _lastProcessCpu = processCpu;
                    _lastSampleTicks = nowTicks;
                }
                catch (Exception ex)
                {
                    SessionBlackBoxLogger.LogWarning("Ресурсы компьютера",
                        "Не удалось снять очередной системный замер: " + ex.Message);
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _timer.Dispose();
                SessionBlackBoxLogger.Log("Ресурсы компьютера", $"Мониторинг нагрузки завершён: {_operation}.");
                _process.Dispose();
            }
        }

        private static ulong ToUInt64(FILETIME value)
            => ((ulong)value.dwHighDateTime << 32) | value.dwLowDateTime;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile;
            public ulong ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    }
}
