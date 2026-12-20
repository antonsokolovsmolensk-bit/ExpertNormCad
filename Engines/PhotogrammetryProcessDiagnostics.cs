using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Единый исполнитель внешних фотограмметрических процессов с полным журналом
    /// stdout/stderr, PID, параметров запуска, длительности, ExitCode и метрик процесса.
    /// </summary>
    internal static class PhotogrammetryProcessDiagnostics
    {
        public static async Task<int> RunAsync(
            ProcessStartInfo startInfo,
            string engine,
            string stage,
            string logPath,
            string context,
            CancellationToken cancellationToken,
            Action<string>? progress = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath) ?? AppDomain.CurrentDomain.BaseDirectory);
            string arguments = startInfo.ArgumentList.Count > 0
                ? string.Join(" ", startInfo.ArgumentList.Select(QuoteArgument))
                : startInfo.Arguments;
            string command = startInfo.FileName + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments);
            var tail = new Queue<string>();
            var sync = new object();
            long stdoutLines = 0, stderrLines = 0;
            var cpuWatch = Stopwatch.StartNew();
            TimeSpan lastCpu = TimeSpan.Zero;
            DateTime startedUtc = DateTime.UtcNow;
            string sessionLogDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs", "PhotogrammetryProcesses");
            Directory.CreateDirectory(sessionLogDirectory);
            string sessionLogPath = Path.Combine(sessionLogDirectory,
                $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{SafeName(engine)}_{SafeName(stage)}_{Guid.NewGuid():N}.log");
            using var writer = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(true));
            using var sessionWriter = new StreamWriter(new FileStream(sessionLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(true));
            void WriteLine(string stream, string? value)
            {
                if (value == null) return;
                lock (sync)
                {
                    string line = $"[{DateTime.Now:O}] [{stream}] {value}";
                    writer.WriteLine(line);
                    sessionWriter.WriteLine(line);
                    writer.Flush();
                    sessionWriter.Flush();
                    if (tail.Count >= 40) tail.Dequeue();
                    tail.Enqueue("[" + stream + "] " + value);
                    if (stream == "stdout") stdoutLines++; else stderrLines++;
                }

                if (progress != null && value.IndexOf("Processed file [", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    int marker = value.IndexOf("Processed file [", StringComparison.OrdinalIgnoreCase);
                    int start = marker + "Processed file [".Length;
                    int end = value.IndexOf(']', start);
                    if (end > start)
                    {
                        string[] pair = value.Substring(start, end - start).Split('/');
                        if (pair.Length == 2 &&
                            int.TryParse(pair[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int done) &&
                            int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int total) &&
                            total > 0 && done >= 0 && done <= total)
                        {
                            try { progress($"{engine}/{stage}: обработано {done}/{total} фото ({done * 100.0 / total:F0}%)."); } catch { }
                        }
                    }
                }
            }

            using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => WriteLine("stdout", e.Data);
            process.ErrorDataReceived += (_, e) => WriteLine("stderr", e.Data);
            writer.WriteLine("# ExpertNormCAD external process diagnostics");
            sessionWriter.WriteLine("# ExpertNormCAD external process diagnostics");
            writer.WriteLine("Engine=" + engine);
            sessionWriter.WriteLine("Engine=" + engine);
            writer.WriteLine("Stage=" + stage);
            sessionWriter.WriteLine("Stage=" + stage);
            writer.WriteLine("Context=" + context);
            sessionWriter.WriteLine("Context=" + context);
            writer.WriteLine("Command=" + command);
            sessionWriter.WriteLine("Command=" + command);
            writer.WriteLine("WorkingDirectory=" + startInfo.WorkingDirectory);
            sessionWriter.WriteLine("WorkingDirectory=" + startInfo.WorkingDirectory);
            writer.WriteLine("StartedLocal=" + DateTimeOffset.Now.ToString("O"));
            sessionWriter.WriteLine("StartedLocal=" + DateTimeOffset.Now.ToString("O"));
            writer.WriteLine("LogicalProcessors=" + Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture));
            sessionWriter.WriteLine("LogicalProcessors=" + Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture));
            writer.Flush();
            sessionWriter.Flush();
            SessionBlackBoxLogger.Log("Фотограмметрия / запуск процесса",
                $"{engine}/{stage}: подготовка запуска.",
                new Dictionary<string, string> {
                    ["Контекст"] = context, ["Команда"] = command, ["Рабочая_папка"] = startInfo.WorkingDirectory,
                    ["Журнал"] = logPath, ["CPU_логических"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)
                });

            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Process.Start вернул false: " + command);
            }
            catch (Exception ex)
            {
                WriteLine("launcher-error", ex.ToString());
                SessionBlackBoxLogger.LogError("Фотограмметрия / запуск процесса",
                    $"{engine}/{stage}: не удалось запустить внешний процесс.", ex,
                    new Dictionary<string, string> { ["Контекст"] = context, ["Команда"] = command, ["Журнал"] = logPath });
                throw;
            }

            int pid = process.Id;
            GroundColmapProcessSupervisor.Register(process);
            ComputerPerformanceMonitor.RegisterHeavyChild(process);
            var stopwatch = Stopwatch.StartNew();
            SessionBlackBoxLogger.Log("Фотограмметрия / процесс",
                $"{engine}/{stage}: процесс запущен.",
                new Dictionary<string, string> {
                    ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context,
                    ["Команда"] = command, ["Журнал"] = logPath, ["Приоритет"] = SafePriority(process)
                });
            WriteLine("process", $"PID={pid}; command={command}; context={context}");
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                Task exitTask = process.WaitForExitAsync();
                while (!exitTask.IsCompleted)
                {
                    Task delay = Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                    await Task.WhenAny(exitTask, delay).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        WriteLine("control", "Cancellation requested; killing process tree.");
                        try { process.Kill(entireProcessTree: true); } catch (Exception ex) { WriteLine("kill-error", ex.Message); }
                        await exitTask.ConfigureAwait(false);
                        throw new OperationCanceledException(cancellationToken);
                    }

                    if (exitTask.IsCompleted) break;
                    try
                    {
                        process.Refresh();
                        TimeSpan cpu = process.TotalProcessorTime;
                        double cpuPct = Math.Clamp((cpu - lastCpu).TotalMilliseconds /
                            (3000.0 * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0, 100);
                        lastCpu = cpu;
                        double workingMb = process.WorkingSet64 / 1048576.0;
                        double privateMb = process.PrivateMemorySize64 / 1048576.0;
                        int threadCount = process.Threads.Count;
                        int handles = process.HandleCount;
                        double peakWorkingMb = process.PeakWorkingSet64 / 1048576.0;
                        double virtualMb = process.VirtualMemorySize64 / 1048576.0;
                        ulong readBytes = 0, writeBytes = 0, readOps = 0, writeOps = 0;
                        bool ioAvailable = TryGetIoCounters(process, out readBytes, out writeBytes, out readOps, out writeOps);
                        long affinity = 0;
                        try { affinity = process.ProcessorAffinity.ToInt64(); } catch { }
                        string sample = $"elapsed_s={stopwatch.Elapsed.TotalSeconds:F1}; cpu_pct_all_cores={cpuPct:F2}; cpu_total_s={cpu.TotalSeconds:F2}; working_set_mb={workingMb:F1}; peak_working_set_mb={peakWorkingMb:F1}; private_mb={privateMb:F1}; virtual_mb={virtualMb:F1}; threads={threadCount}; handles={handles}; affinity_mask={affinity}; io_read_bytes={(ioAvailable ? readBytes : 0)}; io_write_bytes={(ioAvailable ? writeBytes : 0)}";
                        WriteLine("sample", sample);
                        try { progress?.Invoke($"{engine}/{stage}: выполняется {stopwatch.Elapsed:mm\\:ss}; процесс активен."); } catch { }
                        SessionBlackBoxLogger.Log("Фотограмметрия / метрики дочернего процесса",
                            $"{engine}/{stage}: замер работающего процесса.",
                            new Dictionary<string, string> {
                                ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context,
                                ["CPU_процент_всех_ядер"] = cpuPct.ToString("F2", CultureInfo.InvariantCulture),
                                ["CPU_всего_сек"] = cpu.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture),
                                ["Рабочий_набор_МБ"] = workingMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Private_МБ"] = privateMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Потоки"] = threadCount.ToString(CultureInfo.InvariantCulture),
                                ["Дескрипторы"] = handles.ToString(CultureInfo.InvariantCulture),
                                ["Пик_WorkingSet_МБ"] = peakWorkingMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Virtual_МБ"] = virtualMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["CPU_affinity_mask"] = affinity.ToString(CultureInfo.InvariantCulture),
                                ["IO_read_bytes"] = ioAvailable ? readBytes.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_write_bytes"] = ioAvailable ? writeBytes.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_read_ops"] = ioAvailable ? readOps.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_write_ops"] = ioAvailable ? writeOps.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["Время_сек"] = stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)
                            });
                    }
                    catch (Exception ex) { WriteLine("sample-error", ex.GetType().Name + ": " + ex.Message); }
                }

                await exitTask.ConfigureAwait(false);
                process.WaitForExit();
                stopwatch.Stop();
                int exitCode = process.ExitCode;
                string outputTail;
                lock (sync) outputTail = string.Join(" | ", tail);
                foreach (string footer in new[] {
                    "FinishedLocal=" + DateTimeOffset.Now.ToString("O"),
                    "DurationMs=" + stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
                    "ExitCode=" + exitCode.ToString(CultureInfo.InvariantCulture),
                    "StdoutLines=" + stdoutLines.ToString(CultureInfo.InvariantCulture),
                    "StderrLines=" + stderrLines.ToString(CultureInfo.InvariantCulture)
                }) { writer.WriteLine(footer); sessionWriter.WriteLine(footer); }
                writer.Flush();
                sessionWriter.Flush();
                var logInfo = new FileInfo(logPath);
                SessionBlackBoxLogger.Log(exitCode == 0 ? "Фотограмметрия / завершение процесса" : "Фотограмметрия / ошибка процесса",
                    $"{engine}/{stage}: процесс завершён.",
                    new Dictionary<string, string> {
                        ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context,
                        ["ExitCode"] = exitCode.ToString(CultureInfo.InvariantCulture),
                        ["Длительность_мс"] = stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
                        ["stdout_строк"] = stdoutLines.ToString(CultureInfo.InvariantCulture),
                        ["stderr_строк"] = stderrLines.ToString(CultureInfo.InvariantCulture),
                        ["Размер_журнала_байт"] = logInfo.Exists ? logInfo.Length.ToString(CultureInfo.InvariantCulture) : "0",
                        ["Хвост_вывода"] = outputTail.Length > 3500 ? outputTail[^3500..] : outputTail
                    });
                if (exitCode != 0)
                    throw new InvalidOperationException($"{engine}/{stage} завершился с ExitCode={exitCode}. {outputTail}");
                return exitCode;
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                WriteLine("process", "Cancelled after " + stopwatch.Elapsed);
                SessionBlackBoxLogger.LogWarning("Фотограмметрия / отмена процесса",
                    $"{engine}/{stage}: процесс отменён.",
                    new Dictionary<string, string> { ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context, ["Длительность_мс"] = stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture), ["Журнал"] = logPath });
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                SessionBlackBoxLogger.LogError("Фотограмметрия / ошибка процесса",
                    $"{engine}/{stage}: ошибка выполнения внешнего процесса.", ex,
                    new Dictionary<string, string> { ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context, ["Длительность_мс"] = stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture), ["Журнал"] = logPath });
                throw;
            }
            finally
            {
                ComputerPerformanceMonitor.UnregisterHeavyChild(process);
                GroundColmapProcessSupervisor.Unregister(process);
            }
        }

        private static bool TryGetIoCounters(Process process, out ulong readBytes, out ulong writeBytes, out ulong readOps, out ulong writeOps)
        {
            readBytes = writeBytes = readOps = writeOps = 0;
            try
            {
                if (!GetProcessIoCounters(process.Handle, out var counters)) return false;
                readBytes = counters.ReadTransferCount;
                writeBytes = counters.WriteTransferCount;
                readOps = counters.ReadOperationCount;
                writeOps = counters.WriteOperationCount;
                return true;
            }
            catch { return false; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessIoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr processHandle, out ProcessIoCounters ioCounters);

        private static string SafePriority(Process process)
        {
            try { return process.PriorityClass.ToString(); } catch { return "unknown"; }
        }

        private static string SafeName(string value)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return string.IsNullOrWhiteSpace(value) ? "process" : value;
        }

        private static string QuoteArgument(string value)
            => value.Any(char.IsWhiteSpace) ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
    }
}
