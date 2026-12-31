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
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    public static class PhotogrammetryWatchdogPolicy
    {
        public static readonly TimeSpan OutputAndFileIdleLimit = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan ZeroCpuLimit = TimeSpan.FromMinutes(3);
        public static readonly TimeSpan DefaultStageTimeout = TimeSpan.FromHours(8);
        public static readonly TimeSpan MatchesImporterTimeout = TimeSpan.FromHours(2);
        public const double NearZeroCpuPercentAllCores = 0.1;
        public const double OpenMvsActiveCpuPercentAllCores = 1.0;

        public static bool IsOpenMvsWorkActive(double cpuPercentAllCores,
            bool ioWriteIncreased, bool monitoredFilesChanged) =>
            cpuPercentAllCores > OpenMvsActiveCpuPercentAllCores || ioWriteIncreased || monitoredFilesChanged;

        public static bool ShouldMonitorOpenMvsActivityFile(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return false;
            string normalized = relativePath.Replace('\\', '/').TrimStart('/');
            string firstSegment = normalized.Split('/')[0];
            // The application writes its own periodic samples under logs/. Those are not
            // evidence that the external OpenMVS process is doing work. Native OpenMVS
            // DensifyPointCloud-*.log files are in the working-directory root and remain monitored.
            return !firstSegment.Equals("logs", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldTerminate(TimeSpan outputAndFileIdle, TimeSpan zeroCpu,
            bool cpuIsNearZero, TimeSpan elapsed, TimeSpan totalTimeout,
            bool activeWorkDetected = false) =>
            elapsed >= totalTimeout ||
            (cpuIsNearZero && zeroCpu >= ZeroCpuLimit && !activeWorkDetected) ||
            (outputAndFileIdle >= OutputAndFileIdleLimit && !activeWorkDetected);

        public static bool ShouldFailBalancedJobObject(bool rootAssignedToJobObject, bool rootExitedSuccessfully) =>
            !rootAssignedToJobObject && !rootExitedSuccessfully;
    }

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
            Action<string>? progress = null,
            string? activityFilePath = null,
            TimeSpan? overallTimeout = null)
        {
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardInput = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.CreateNoWindow = true;
            startInfo.Environment["CUDA_VISIBLE_DEVICES"] = "-1";
            startInfo.Environment["OPENCV_OPENCL_RUNTIME"] = "disabled";
            startInfo.Environment["QT_QPA_PLATFORM"] = "offscreen";
            // Keep nested native math runtimes from silently creating wider worker pools.
            int nativeThreadLimit = Hce600LaptopComputePolicy.ClampColmapThreads(
                Environment.ProcessorCount, AppSettingsManager.Current.Hce600BalancedModeEnabled);
            if (engine.Equals("OpenMVS", StringComparison.OrdinalIgnoreCase) &&
                TryGetArgumentValue(startInfo, "--max-threads", out int openMvsThreads))
                nativeThreadLimit = Math.Clamp(openMvsThreads, 1, 8);
            startInfo.Environment["OMP_NUM_THREADS"] = nativeThreadLimit.ToString(CultureInfo.InvariantCulture);
            startInfo.Environment["OMP_THREAD_LIMIT"] = nativeThreadLimit.ToString(CultureInfo.InvariantCulture);
            startInfo.Environment["OPENBLAS_NUM_THREADS"] = "1";
            startInfo.Environment["MKL_NUM_THREADS"] = "1";
            Directory.CreateDirectory(Path.GetDirectoryName(logPath) ?? AppDomain.CurrentDomain.BaseDirectory);
            string arguments = startInfo.ArgumentList.Count > 0
                ? string.Join(" ", startInfo.ArgumentList.Select(QuoteArgument))
                : startInfo.Arguments;
            string command = startInfo.FileName + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments);
            TimeSpan effectiveOverallTimeout = overallTimeout ?? PhotogrammetryWatchdogPolicy.DefaultStageTimeout;
            if (effectiveOverallTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(overallTimeout), "Общий таймаут этапа должен быть положительным.");
            bool isOpenMvsLongStage = engine.Equals("OpenMVS", StringComparison.OrdinalIgnoreCase) &&
                (stage.Contains("DensifyPointCloud", StringComparison.OrdinalIgnoreCase) ||
                 stage.Contains("ReconstructMesh", StringComparison.OrdinalIgnoreCase) ||
                 stage.Contains("TextureMesh", StringComparison.OrdinalIgnoreCase));
            var tail = new Queue<string>();
            var outputTail = new Queue<string>();
            var sync = new object();
            DateTime lastExternalActivityUtc = DateTime.UtcNow;
            string lastActivityFileSignature = GetActivityFileSignature(activityFilePath, excludeSupervisorLogs: isOpenMvsLongStage);
            ulong previousIoWriteBytes = 0;
            bool hasPreviousIoSample = false;
            DateTime? zeroCpuSinceUtc = null;
            long stdoutLines = 0, stderrLines = 0;
            var cpuWatch = Stopwatch.StartNew();
            var previousProcessCpu = new Dictionary<int, TimeSpan>();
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
                    if (stream == "stdout" || stream == "stderr")
                    {
                        lastExternalActivityUtc = DateTime.UtcNow;
                        if (outputTail.Count >= 50) outputTail.Dequeue();
                        outputTail.Enqueue("[" + stream + "] " + value);
                    }
                    if (stream == "stdout") stdoutLines++; else if (stream == "stderr") stderrLines++;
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

            IDisposable? cpuJobLimiter = null;
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Process.Start вернул false: " + command);
                // Assign immediately after Start: all subsequently spawned descendants inherit the Job Object.
                cpuJobLimiter = PhotogrammetryJobCpuLimiter.TryAssign(process, out string cpuBudgetStatus);
                WriteLine("resource-policy", cpuBudgetStatus);
                bool rootExitedSuccessfully = false;
                try { rootExitedSuccessfully = process.HasExited && process.ExitCode == 0; } catch { }
                bool rootAssignedToJobObject = cpuJobLimiter is PhotogrammetryJobCpuLimiter;
                if (cpuJobLimiter is PhotogrammetryJobCpuLimiter descendantLimiter &&
                    descendantLimiter.FailedDescendantAssignments > 0)
                {
                    string warning = $"Job Object root process is attached; {descendantLimiter.FailedDescendantAssignments} short-lived descendant assignment(s) were missed during the process snapshot. The root cap remains active and future descendants inherit it; continuing.";
                    WriteLine("resource-policy-warning", warning);
                    SessionBlackBoxLogger.Log("Фотограмметрия / CPU budget warning", warning,
                        new Dictionary<string, string> {
                            ["PID"] = process.Id.ToString(CultureInfo.InvariantCulture),
                            ["Назначено_дочерних"] = descendantLimiter.AssignedDescendants.ToString(CultureInfo.InvariantCulture),
                            ["Не_назначено_дочерних"] = descendantLimiter.FailedDescendantAssignments.ToString(CultureInfo.InvariantCulture),
                            ["Корневой_процесс_в_Job_Object"] = "true"
                        });
                }
                if (AppSettingsManager.Current.Hce600BalancedModeEnabled &&
                    PhotogrammetryWatchdogPolicy.ShouldFailBalancedJobObject(rootAssignedToJobObject, rootExitedSuccessfully))
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                    throw new InvalidOperationException(
                        "Balanced mode requires the root Windows Job Object CPU cap (60%). " +
                        "The root process could not be attached and did not already exit successfully; the operation was stopped. " +
                        cpuBudgetStatus);
                }
                SessionBlackBoxLogger.Log("Фотограмметрия / CPU budget", cpuBudgetStatus,
                    new Dictionary<string, string> {
                        ["PID"] = process.Id.ToString(CultureInfo.InvariantCulture),
                        ["Логических_CPU"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
                        ["Job_Object_Hard_Cap"] = cpuJobLimiter is PhotogrammetryJobCpuLimiter limiter
                            ? (limiter.FailedDescendantAssignments == 0 ? "ACTIVE_COMPLETE_TREE" : "ACTIVE_ROOT_WITH_TRANSIENT_DESCENDANT_WARNINGS")
                            : rootExitedSuccessfully ? "ROOT_EXITED_SUCCESSFULLY" : "FALLBACK_AFFINITY_AND_THREADS",
                        ["Job_Object_Assigned_Descendants"] = cpuJobLimiter is PhotogrammetryJobCpuLimiter assignedLimiter
                            ? assignedLimiter.AssignedDescendants.ToString(CultureInfo.InvariantCulture) : "0",
                        ["Job_Object_Failed_Descendants"] = cpuJobLimiter is PhotogrammetryJobCpuLimiter failedLimiter
                            ? failedLimiter.FailedDescendantAssignments.ToString(CultureInfo.InvariantCulture) : "0"
                    });
                process.StandardInput.Close();
            }
            catch (Exception ex)
            {
                cpuJobLimiter?.Dispose();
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
                        string currentFileSignature = GetActivityFileSignature(activityFilePath, excludeSupervisorLogs: isOpenMvsLongStage);
                        bool monitoredFilesChanged = !string.Equals(
                            currentFileSignature, lastActivityFileSignature, StringComparison.Ordinal);
                        if (monitoredFilesChanged)
                        {
                            lastActivityFileSignature = currentFileSignature;
                            lock (sync) lastExternalActivityUtc = DateTime.UtcNow;
                        }
                        process.Refresh();
                        var tree = ReadProcessTreeMetrics(process, previousProcessCpu);
                        DateTime nowUtc = DateTime.UtcNow;
                        double cpuPct = Math.Clamp(tree.CpuDelta.TotalMilliseconds /
                            (3000.0 * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0, 100);
                        bool ioWriteIncreased = tree.IoAvailable && hasPreviousIoSample &&
                            tree.WriteBytes > previousIoWriteBytes;
                        if (tree.IoAvailable)
                        {
                            previousIoWriteBytes = tree.WriteBytes;
                            hasPreviousIoSample = true;
                        }
                        bool activeWorkDetected = isOpenMvsLongStage &&
                            PhotogrammetryWatchdogPolicy.IsOpenMvsWorkActive(cpuPct, ioWriteIncreased, monitoredFilesChanged);
                        if (activeWorkDetected)
                            lock (sync) lastExternalActivityUtc = nowUtc;
                        bool cpuIsNearZero = cpuPct <= PhotogrammetryWatchdogPolicy.NearZeroCpuPercentAllCores;
                        if (activeWorkDetected || !cpuIsNearZero) zeroCpuSinceUtc = null;
                        else zeroCpuSinceUtc ??= nowUtc;
                        TimeSpan zeroCpuDuration = zeroCpuSinceUtc.HasValue ? nowUtc - zeroCpuSinceUtc.Value : TimeSpan.Zero;
                        TimeSpan externalIdle;
                        string outputTailText;
                        lock (sync)
                        {
                            externalIdle = nowUtc - lastExternalActivityUtc;
                            outputTailText = string.Join(Environment.NewLine, outputTail);
                        }
                        bool totalTimeoutExceeded = stopwatch.Elapsed >= effectiveOverallTimeout;
                        if (PhotogrammetryWatchdogPolicy.ShouldTerminate(externalIdle, zeroCpuDuration,
                            cpuIsNearZero, stopwatch.Elapsed, effectiveOverallTimeout, activeWorkDetected))
                        {
                            string reason = totalTimeoutExceeded
                                ? $"превышен общий таймаут этапа {effectiveOverallTimeout};"
                                : cpuIsNearZero && zeroCpuDuration >= PhotogrammetryWatchdogPolicy.ZeroCpuLimit
                                    ? $"CPU дерева <= {PhotogrammetryWatchdogPolicy.NearZeroCpuPercentAllCores:F1}% в течение {zeroCpuDuration};"
                                    : $"нет новых строк stdout/stderr и изменений контролируемых файлов {externalIdle}, активность CPU/IO/файлов отсутствует;";
                            string watchdogReport =
                                $"WATCHDOG: {reason} Engine={engine}; Stage={stage}; PID={pid}; Command={command}; " +
                                $"ActivityFile={activityFilePath ?? "<не задан>"}; FileSignature={lastActivityFileSignature}; " +
                                $"CPU_total={tree.CpuTotal.TotalSeconds:F2}s; CPU_delta={tree.CpuDelta.TotalSeconds:F4}s; CPU_pct_all_cores={cpuPct:F3}%; " +
                                $"RAM_working_set={tree.WorkingSetMb:F1}MB; RAM_private={tree.PrivateMb:F1}MB; RAM_peak={tree.PeakWorkingSetMb:F1}MB; " +
                                $"Elapsed={stopwatch.Elapsed}; TotalTimeout={effectiveOverallTimeout}; Last 50 stdout/stderr lines:{Environment.NewLine}{outputTailText}";
                            WriteLine("watchdog", watchdogReport);
                            SessionBlackBoxLogger.LogError("Фотограмметрия / watchdog",
                                $"{engine}/{stage}: watchdog завершает зависший или превысивший таймаут процесс.",
                                new TimeoutException(watchdogReport),
                                new Dictionary<string, string> {
                                    ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Команда"] = command,
                                    ["Причина"] = reason, ["ActivityFile"] = activityFilePath ?? "",
                                    ["Последние_50_строк"] = outputTailText, ["CPU_процент_всех_ядер"] = cpuPct.ToString("F3", CultureInfo.InvariantCulture),
                                    ["RAM_WorkingSet_МБ"] = tree.WorkingSetMb.ToString("F1", CultureInfo.InvariantCulture),
                                    ["RAM_Private_МБ"] = tree.PrivateMb.ToString("F1", CultureInfo.InvariantCulture),
                                    ["Контекст"] = context, ["Журнал"] = logPath, ["Общий_таймаут"] = effectiveOverallTimeout.ToString()
                                });
                            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                            catch (Exception ex) { WriteLine("watchdog-kill-error", ex.ToString()); }
                            try
                            {
                                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                                process.WaitForExit();
                            }
                            catch (Exception waitEx)
                            {
                                WriteLine("watchdog-wait-error", waitEx.ToString());
                                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                            }
                            int watchdogExitCode = -1;
                            try { if (process.HasExited) watchdogExitCode = process.ExitCode; } catch { }
                            WriteLine("watchdog", $"WATCHDOG_TERMINATED; ExitCode={watchdogExitCode}; Command={command}");
                            throw new TimeoutException($"{engine}/{stage}: watchdog остановил процесс. {reason} ExitCode={watchdogExitCode}. Command={command}. Log={logPath}");
                        }
                        long affinity = 0;
                        try { affinity = process.ProcessorAffinity.ToInt64(); } catch { }
                        string sample = $"elapsed_s={stopwatch.Elapsed.TotalSeconds:F1}; process_tree_count={tree.ProcessCount}; cpu_pct_all_cores={cpuPct:F2}; cpu_total_s={tree.CpuTotal.TotalSeconds:F2}; working_set_mb={tree.WorkingSetMb:F1}; peak_working_set_mb={tree.PeakWorkingSetMb:F1}; private_mb={tree.PrivateMb:F1}; virtual_mb={tree.VirtualMb:F1}; threads={tree.ThreadCount}; handles={tree.HandleCount}; affinity_mask={affinity}; io_read_bytes={(tree.IoAvailable ? tree.ReadBytes : 0)}; io_write_bytes={(tree.IoAvailable ? tree.WriteBytes : 0)}";
                        WriteLine("sample", sample);
                        try { progress?.Invoke($"{engine}/{stage}: выполняется {stopwatch.Elapsed:mm\\:ss}; процесс активен."); } catch { }
                        SessionBlackBoxLogger.Log("Фотограмметрия / метрики дочернего процесса",
                            $"{engine}/{stage}: замер работающего процесса.",
                            new Dictionary<string, string> {
                                ["PID"] = pid.ToString(CultureInfo.InvariantCulture), ["Контекст"] = context,
                                ["Процессов_в_дереве"] = tree.ProcessCount.ToString(CultureInfo.InvariantCulture),
                                ["CPU_процент_всех_ядер"] = cpuPct.ToString("F2", CultureInfo.InvariantCulture),
                                ["CPU_всего_сек"] = tree.CpuTotal.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture),
                                ["Рабочий_набор_МБ"] = tree.WorkingSetMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Private_МБ"] = tree.PrivateMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Потоки"] = tree.ThreadCount.ToString(CultureInfo.InvariantCulture),
                                ["Дескрипторы"] = tree.HandleCount.ToString(CultureInfo.InvariantCulture),
                                ["Пик_WorkingSet_МБ"] = tree.PeakWorkingSetMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["Virtual_МБ"] = tree.VirtualMb.ToString("F1", CultureInfo.InvariantCulture),
                                ["CPU_affinity_mask"] = affinity.ToString(CultureInfo.InvariantCulture),
                                ["IO_read_bytes"] = tree.IoAvailable ? tree.ReadBytes.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_write_bytes"] = tree.IoAvailable ? tree.WriteBytes.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_read_ops"] = tree.IoAvailable ? tree.ReadOps.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["IO_write_ops"] = tree.IoAvailable ? tree.WriteOps.ToString(CultureInfo.InvariantCulture) : "н/д",
                                ["Время_сек"] = stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)
                            });
                    }
                    catch (Exception ex) { WriteLine("sample-error", ex.GetType().Name + ": " + ex.Message); }
                }

                await exitTask.ConfigureAwait(false);
                process.WaitForExit();
                stopwatch.Stop();
                int exitCode = process.ExitCode;
                string outputSummary;
                lock (sync) outputSummary = string.Join(" | ", tail);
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
                        ["Хвост_вывода"] = outputSummary.Length > 3500 ? outputSummary[^3500..] : outputSummary
                    });
                if (exitCode != 0)
                    throw new InvalidOperationException($"{engine}/{stage} завершился с ExitCode={exitCode}. {outputSummary}");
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
                cpuJobLimiter?.Dispose();
                ComputerPerformanceMonitor.UnregisterHeavyChild(process);
                GroundColmapProcessSupervisor.Unregister(process);
            }
        }


        private static bool TryGetArgumentValue(ProcessStartInfo startInfo, string name, out int value)
        {
            value = 0;
            for (int i = 0; i + 1 < startInfo.ArgumentList.Count; i++)
            {
                if (startInfo.ArgumentList[i].Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(startInfo.ArgumentList[i + 1], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out value))
                    return true;
            }
            return false;
        }

        private static string GetActivityFileSignature(string? path, bool excludeSupervisorLogs = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return "<none>";
            var parts = new List<string>();
            foreach (string candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    if (Directory.Exists(candidate))
                    {
                        var directory = new DirectoryInfo(candidate);
                        long newestWrite = directory.LastWriteTimeUtc.Ticks;
                        long totalLength = 0;
                        int fileCount = 0;
                        foreach (string childPath in Directory.EnumerateFiles(candidate, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                if (excludeSupervisorLogs &&
                                    !PhotogrammetryWatchdogPolicy.ShouldMonitorOpenMvsActivityFile(
                                        Path.GetRelativePath(candidate, childPath)))
                                    continue;
                                var child = new FileInfo(childPath);
                                newestWrite = Math.Max(newestWrite, child.LastWriteTimeUtc.Ticks);
                                totalLength += child.Length;
                                fileCount++;
                            }
                            catch { }
                        }
                        parts.Add($"{candidate}|directory|{newestWrite}|{fileCount}|{totalLength}");
                    }
                    else
                    {
                        var info = new FileInfo(candidate);
                        parts.Add(info.Exists ? $"{candidate}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : $"{candidate}|missing");
                    }
                }
                catch (Exception ex) { parts.Add($"{candidate}|error:{ex.GetType().Name}"); }
            }
            return string.Join(";", parts);
        }

        private sealed record ProcessTreeMetrics(
            int ProcessCount, TimeSpan CpuTotal, TimeSpan CpuDelta,
            double WorkingSetMb, double PeakWorkingSetMb, double PrivateMb, double VirtualMb,
            int ThreadCount, int HandleCount, bool IoAvailable,
            ulong ReadBytes, ulong WriteBytes, ulong ReadOps, ulong WriteOps);

        private static ProcessTreeMetrics ReadProcessTreeMetrics(Process root, Dictionary<int, TimeSpan> previousCpu)
        {
            var ids = GetProcessTreeIds(root.Id);
            var active = new HashSet<int>(ids);
            foreach (int stale in previousCpu.Keys.Where(id => !active.Contains(id)).ToArray())
                previousCpu.Remove(stale);

            TimeSpan cpuTotal = TimeSpan.Zero, cpuDelta = TimeSpan.Zero;
            double working = 0, peak = 0, privateBytes = 0, virtualBytes = 0;
            int threads = 0, handles = 0;
            ulong read = 0, write = 0, readOps = 0, writeOps = 0;
            bool ioAvailable = false;
            foreach (int id in ids)
            {
                Process? current = null;
                try
                {
                    current = id == root.Id ? root : Process.GetProcessById(id);
                    current.Refresh();
                    TimeSpan cpu = current.TotalProcessorTime;
                    cpuTotal += cpu;
                    if (previousCpu.TryGetValue(id, out TimeSpan prior) && cpu >= prior)
                        cpuDelta += cpu - prior;
                    previousCpu[id] = cpu;
                    working += current.WorkingSet64 / 1048576.0;
                    peak += current.PeakWorkingSet64 / 1048576.0;
                    privateBytes += current.PrivateMemorySize64 / 1048576.0;
                    virtualBytes += current.VirtualMemorySize64 / 1048576.0;
                    threads += current.Threads.Count;
                    handles += current.HandleCount;
                    if (TryGetIoCounters(current, out ulong r, out ulong w, out ulong ro, out ulong wo))
                    {
                        ioAvailable = true;
                        read += r; write += w; readOps += ro; writeOps += wo;
                    }
                }
                catch { }
                finally
                {
                    if (current != null && id != root.Id) current.Dispose();
                }
            }
            return new ProcessTreeMetrics(ids.Count, cpuTotal, cpuDelta, working, peak,
                privateBytes, virtualBytes, threads, handles, ioAvailable, read, write, readOps, writeOps);
        }

        private static List<int> GetProcessTreeIds(int rootPid)
        {
            var parents = new Dictionary<int, int>();
            IntPtr snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
            if (snapshot == new IntPtr(-1)) return new List<int> { rootPid };
            try
            {
                var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        parents[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                    }
                    while (Process32Next(snapshot, ref entry));
                }
            }
            finally { CloseHandle(snapshot); }

            var result = new HashSet<int> { rootPid };
            bool changed;
            do
            {
                changed = false;
                foreach (var pair in parents)
                    if (!result.Contains(pair.Key) && result.Contains(pair.Value))
                        changed |= result.Add(pair.Key);
            } while (changed);
            return result.ToList();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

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
