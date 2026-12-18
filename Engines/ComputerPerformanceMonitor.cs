using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Samples whole-machine and ExpertNormCAD process load during long-running photogrammetry.
    /// Uses Windows kernel counters and GlobalMemoryStatusEx; sampling is lightweight and never
    /// changes process priority or the user's power plan.
    /// </summary>
    internal sealed class ComputerPerformanceMonitor : IDisposable
    {
        private readonly string _operation;
        private readonly Process _process;
        private readonly Timer _timer;
        private readonly object _sync = new();
        private ulong _lastIdle, _lastKernel, _lastUser;
        private TimeSpan _lastProcessCpu;
        private long _lastSampleTicks;
        private bool _disposed;

        private ComputerPerformanceMonitor(string operation)
        {
            _operation = operation;
            _process = Process.GetCurrentProcess();
            CaptureCounters();
            _timer = new Timer(Sample, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
            SessionBlackBoxLogger.Log("Ресурсы компьютера",
                $"Мониторинг нагрузки запущен: {_operation}.",
                new System.Collections.Generic.Dictionary<string, string>
                {
                    ["Логических_процессоров"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                    ["Интервал_сэмплирования_сек"] = "3"
                });
        }

        public static ComputerPerformanceMonitor Start(string operation)
            => new ComputerPerformanceMonitor(operation);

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
                    if (GetSystemTimes(out var idle, out var kernel, out var user))
                    {
                        ulong idleNow = ToUInt64(idle), kernelNow = ToUInt64(kernel), userNow = ToUInt64(user);
                        ulong idleDelta = idleNow >= _lastIdle ? idleNow - _lastIdle : 0;
                        ulong kernelDelta = kernelNow >= _lastKernel ? kernelNow - _lastKernel : 0;
                        ulong userDelta = userNow >= _lastUser ? userNow - _lastUser : 0;
                        ulong totalDelta = kernelDelta + userDelta;
                        if (totalDelta > 0)
                            systemCpu = Math.Clamp((1.0 - (double)idleDelta / totalDelta) * 100.0, 0.0, 100.0)
                                .ToString("F1", CultureInfo.InvariantCulture) + "%";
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
                            ["Логических_процессоров"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)
                        });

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
