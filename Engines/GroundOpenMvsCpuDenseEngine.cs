using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Независимый CPU MVS runner для наземного GoPro/Insta360 контура.
    /// COLMAP остаётся SfM frontend; OpenMVS выполняет плотную реконструкцию.
    /// Этот класс не зависит от UAV/BPLA pipeline и не меняет исходные фотографии.
    /// </summary>
    public static class GroundOpenMvsCpuDenseEngine
    {
        public enum DenseAlgorithm
        {
            CpuPatchMatch,
            CpuSemiGlobalMatching
        }

        public sealed record Result(
            bool Success,
            string Message,
            string ScenePath,
            string DensePlyPath,
            long VertexCount,
            bool HasRgb,
            string LogDirectory,
            string Backend);

        /// <summary>
        /// Принимает workspace, созданный COLMAP image_undistorter с output_type=COLMAP,
        /// импортирует его через InterfaceCOLMAP и строит настоящее dense point cloud
        /// средствами OpenMVS на CPU.
        /// </summary>
        public static Result BuildFromColmapWorkspace(
            string openMvsBinDirectory,
            string colmapDenseWorkspace,
            string outputDirectory,
            DenseAlgorithm algorithm = DenseAlgorithm.CpuPatchMatch,
            Action<string>? onProgress = null,
            CancellationToken cancellationToken = default)
        {
            string scenePath = Path.Combine(outputDirectory, "scene.mvs");
            string denseMvsPath = Path.Combine(outputDirectory, "scene_dense.mvs");
            string densePlyPath = Path.Combine(outputDirectory, "scene_dense.ply");
            string logDirectory = Path.Combine(outputDirectory, "logs");

            try
            {
                if (string.IsNullOrWhiteSpace(openMvsBinDirectory) || !Directory.Exists(openMvsBinDirectory))
                    return Fail("Не задан каталог OpenMVS runtime.", scenePath, densePlyPath, logDirectory);

                if (string.IsNullOrWhiteSpace(colmapDenseWorkspace) || !Directory.Exists(colmapDenseWorkspace))
                    return Fail("Не найден COLMAP dense workspace.", scenePath, densePlyPath, logDirectory);

                string imagesDirectory = Path.Combine(colmapDenseWorkspace, "images");
                if (!Directory.Exists(imagesDirectory) || !Directory.EnumerateFiles(imagesDirectory).Any())
                    return Fail("В COLMAP workspace отсутствуют undistorted images.", scenePath, densePlyPath, logDirectory);

                string interfaceExe = Path.Combine(openMvsBinDirectory, "InterfaceCOLMAP.exe");
                string densifyExe = Path.Combine(openMvsBinDirectory, "DensifyPointCloud.exe");
                if (!File.Exists(interfaceExe) || !File.Exists(densifyExe))
                    return Fail("OpenMVS runtime неполон: требуются InterfaceCOLMAP.exe и DensifyPointCloud.exe.",
                        scenePath, densePlyPath, logDirectory);

                Directory.CreateDirectory(outputDirectory);
                Directory.CreateDirectory(logDirectory);
                cancellationToken.ThrowIfCancellationRequested();

                onProgress?.Invoke("OpenMVS CPU 1/2: импорт камер и sparse-модели COLMAP...");
                var import = RunStage(
                    interfaceExe,
                    new[]
                    {
                        "-i", colmapDenseWorkspace,
                        "-o", scenePath,
                        "--image-folder", imagesDirectory
                    },
                    outputDirectory,
                    Path.Combine(logDirectory, "interface-colmap.log"),
                    cancellationToken);

                if (!import.Success)
                    return Fail("InterfaceCOLMAP не смог импортировать COLMAP workspace: " + import.Message,
                        scenePath, densePlyPath, logDirectory);

                if (!File.Exists(scenePath) || new FileInfo(scenePath).Length < 256)
                    return Fail("InterfaceCOLMAP завершился без корректного scene.mvs.",
                        scenePath, densePlyPath, logDirectory);

                cancellationToken.ThrowIfCancellationRequested();
                onProgress?.Invoke(algorithm == DenseAlgorithm.CpuPatchMatch
                    ? "OpenMVS CPU 2/2: PatchMatch — расчёт плотных карт глубины и объединение..."
                    : "OpenMVS CPU 2/2: Semi-Global Matching — CPU расчёт и объединение карт глубины...");

                // Keep dense reconstruction deliberately quiet on the owner laptop; the shared
                // monitor also applies BelowNormal priority and adaptive CPU affinity.
                int cpuThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
                SessionBlackBoxLogger.Log("GoPro",
                    $"OpenMVS CPU: ограничение плотной реконструкции до {cpuThreads} поток(а/ов) из {Environment.ProcessorCount} логических процессоров.");
                var densifyArgs = new List<string> { scenePath, "--cuda-device", "-2", "--max-threads", cpuThreads.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                if (algorithm == DenseAlgorithm.CpuSemiGlobalMatching)
                {
                    densifyArgs.Add("--fusion-mode");
                    densifyArgs.Add("-2");
                }

                var densify = RunStage(
                    densifyExe,
                    densifyArgs,
                    outputDirectory,
                    Path.Combine(logDirectory, "densify-point-cloud.log"),
                    cancellationToken);

                if (!densify.Success)
                    return Fail("DensifyPointCloud не завершил CPU dense reconstruction: " + densify.Message,
                        scenePath, densePlyPath, logDirectory);

                if (!File.Exists(denseMvsPath))
                    return Fail("OpenMVS не создал scene_dense.mvs.", scenePath, densePlyPath, logDirectory);

                if (!TryReadPlyHeader(densePlyPath, out long vertexCount, out bool hasRgb, out string plyError))
                    return Fail("OpenMVS не создал валидное плотное облако: " + plyError,
                        scenePath, densePlyPath, logDirectory);

                string backend = algorithm == DenseAlgorithm.CpuPatchMatch
                    ? "OpenMVS CPU PatchMatch"
                    : "OpenMVS CPU Semi-Global Matching";

                return new Result(
                    true,
                    $"Построено плотное облако OpenMVS: {vertexCount:N0} вершин. Backend: {backend}.",
                    scenePath,
                    densePlyPath,
                    vertexCount,
                    hasRgb,
                    logDirectory,
                    backend);
            }
            catch (OperationCanceledException)
            {
                return Fail("Плотная реконструкция отменена пользователем. Промежуточные файлы сохранены.",
                    scenePath, densePlyPath, logDirectory);
            }
            catch (Exception ex)
            {
                return Fail("Ошибка CPU MVS: " + ex.Message, scenePath, densePlyPath, logDirectory);
            }
        }

        private static (bool Success, string Message) RunStage(
            string executable,
            IEnumerable<string> arguments,
            string workingDirectory,
            string logPath,
            CancellationToken cancellationToken)
        {
            string[] argumentList = arguments.ToArray();
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (string argument in argumentList)
                psi.ArgumentList.Add(argument);

            var output = new StringBuilder();
            object outputLock = new object();

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (outputLock) output.AppendLine(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (outputLock) output.AppendLine("[stderr] " + e.Data);
            };

            if (!process.Start())
                return (false, "Не удалось запустить " + Path.GetFileName(executable));

            GroundColmapProcessSupervisor.Register(process);
            ComputerPerformanceMonitor.RegisterHeavyChild(process);
            var stopwatch = Stopwatch.StartNew();
            SessionBlackBoxLogger.Log("GoPro",
                $"OpenMVS процесс запущен: {Path.GetFileName(executable)}; PID={process.Id}; " +
                $"аргументы={string.Join(" ", argumentList)}; рабочая папка={workingDirectory}; журнал={logPath}.");
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                while (!process.WaitForExit(250))
                {
                    if (!cancellationToken.IsCancellationRequested) continue;
                    try { process.Kill(entireProcessTree: true); } catch { }
                    process.WaitForExit();
                    string cancelledLog;
                    lock (outputLock)
                    {
                        cancelledLog = output.ToString();
                        File.WriteAllText(logPath, cancelledLog, Encoding.UTF8);
                    }
                    stopwatch.Stop();
                    SessionBlackBoxLogger.Log("GoPro",
                        $"OpenMVS процесс отменён: {Path.GetFileName(executable)}; PID={process.Id}; " +
                        $"время={stopwatch.Elapsed}; журнал={logPath}; вывод={TailForDiagnostics(cancelledLog)}.");
                    throw new OperationCanceledException(cancellationToken);
                }

                process.WaitForExit();
                string log;
                lock (outputLock)
                {
                    log = output.ToString();
                    File.WriteAllText(logPath, log, Encoding.UTF8);
                }

                stopwatch.Stop();
                string tail = log.Length > 1200 ? log.Substring(log.Length - 1200) : log;
                SessionBlackBoxLogger.Log("GoPro",
                    $"OpenMVS процесс завершён: {Path.GetFileName(executable)}; PID={process.Id}; " +
                    $"ExitCode={process.ExitCode}; время={stopwatch.Elapsed}; журнал={logPath}; " +
                    $"аргументы={string.Join(" ", argumentList)}; вывод={TailForDiagnostics(log)}.");
                return process.ExitCode == 0
                    ? (true, tail)
                    : (false, $"ExitCode={process.ExitCode}. {tail}");
            }
            finally
            {
                ComputerPerformanceMonitor.UnregisterHeavyChild(process);
                GroundColmapProcessSupervisor.Unregister(process);
            }
        }

        private static bool TryReadPlyHeader(
            string plyPath,
            out long vertexCount,
            out bool hasRgb,
            out string error)
        {
            vertexCount = 0;
            hasRgb = false;
            error = string.Empty;

            try
            {
                var info = new FileInfo(plyPath);
                if (!info.Exists || info.Length < 128)
                    throw new InvalidDataException("Файл отсутствует или слишком мал.");

                string? format = null;
                bool inVertex = false;
                bool hasX = false, hasY = false, hasZ = false;
                bool hasRed = false, hasGreen = false, hasBlue = false;
                using var stream = File.OpenRead(plyPath);
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

                string? line;
                bool headerEnded = false;
                while ((line = reader.ReadLine()) != null)
                {
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;

                    if (parts[0] == "format" && parts.Length >= 2)
                        format = parts[1];
                    else if (parts[0] == "element" && parts.Length >= 3)
                    {
                        inVertex = parts[1] == "vertex";
                        if (inVertex && !long.TryParse(parts[2], out vertexCount))
                            throw new InvalidDataException("Некорректное число вершин.");
                    }
                    else if (parts[0] == "property" && inVertex && parts.Length >= 3)
                    {
                        hasX |= parts[^1] == "x";
                        hasY |= parts[^1] == "y";
                        hasZ |= parts[^1] == "z";
                        hasRed |= parts[^1] is "red" or "r";
                        hasGreen |= parts[^1] is "green" or "g";
                        hasBlue |= parts[^1] is "blue" or "b";
                    }
                    else if (parts[0] == "end_header")
                    {
                        headerEnded = true;
                        break;
                    }
                }

                if (!headerEnded) throw new InvalidDataException("Не найден end_header.");
                if (format is not ("ascii" or "binary_little_endian" or "binary_big_endian"))
                    throw new InvalidDataException("Неподдерживаемый формат: " + (format ?? "не указан"));
                if (vertexCount < 1) throw new InvalidDataException("В облаке нет вершин.");
                if (!hasX || !hasY || !hasZ) throw new InvalidDataException("Вершины не содержат x/y/z.");
                hasRgb = hasRed && hasGreen && hasBlue;
                if (info.Length <= 128) throw new InvalidDataException("После заголовка нет данных вершин.");

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string TailForDiagnostics(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "<stdout/stderr пусты>";
            const int limit = 5000;
            return value.Length <= limit ? value : value.Substring(value.Length - limit);
        }

        private static Result Fail(string message, string scenePath, string densePlyPath, string logDirectory) =>
            new Result(false, message, scenePath, densePlyPath, 0, false, logDirectory, "OpenMVS CPU");
    }
}
