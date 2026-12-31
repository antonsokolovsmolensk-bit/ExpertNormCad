using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ExpertNormCAD.Core;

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
            CancellationToken cancellationToken = default,
            string diagnosticContext = "standalone",
            int resolutionLevel = 1)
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
                int undistortedImageCount = CountUndistortedImages(colmapDenseWorkspace);
                if (undistortedImageCount == 0)
                    return Fail("В COLMAP workspace отсутствуют undistorted images (проверены все вложенные каталоги images).",
                        scenePath, densePlyPath, logDirectory);

                string interfaceExe = Path.Combine(openMvsBinDirectory, "InterfaceCOLMAP.exe");
                string densifyExe = Path.Combine(openMvsBinDirectory, "DensifyPointCloud.exe");
                if (!File.Exists(interfaceExe) || !File.Exists(densifyExe))
                    return Fail("OpenMVS runtime неполон: требуются InterfaceCOLMAP.exe и DensifyPointCloud.exe.",
                        scenePath, densePlyPath, logDirectory);

                Directory.CreateDirectory(outputDirectory);
                Directory.CreateDirectory(logDirectory);
                cancellationToken.ThrowIfCancellationRequested();

                // Resume dense stage from an already imported OpenMVS scene when present.
                // Keep the existing scene and its COLMAP workspace; do not re-import over it.
                bool reuseScene = File.Exists(scenePath) && new FileInfo(scenePath).Length >= 256;
                if (reuseScene)
                {
                    onProgress?.Invoke("OpenMVS CPU 1/2: найден сохранённый scene.mvs — импорт COLMAP пропущен.");
                    SessionBlackBoxLogger.Log("HCE600 / OpenMVS resume", "Повторно используется существующий scene.mvs; InterfaceCOLMAP пропущен.",
                        new System.Collections.Generic.Dictionary<string, string> {
                            ["Scene"] = scenePath, ["Context"] = diagnosticContext
                        });
                }
                else
                {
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
                        cancellationToken,
                        diagnosticContext + "; stage=InterfaceCOLMAP",
                    activityFilePath: scenePath);

                    if (!import.Success)
                        return Fail("InterfaceCOLMAP не смог импортировать COLMAP workspace: " + import.Message,
                            scenePath, densePlyPath, logDirectory);

                    if (!File.Exists(scenePath) || new FileInfo(scenePath).Length < 256)
                        return Fail("InterfaceCOLMAP завершился без корректного scene.mvs.",
                            scenePath, densePlyPath, logDirectory);
                }

                cancellationToken.ThrowIfCancellationRequested();
                onProgress?.Invoke(algorithm == DenseAlgorithm.CpuPatchMatch
                    ? "OpenMVS CPU 2/2: PatchMatch — расчёт плотных карт глубины и объединение..."
                    : "OpenMVS CPU 2/2: Semi-Global Matching — CPU расчёт и объединение карт глубины...");

                // Balanced mode keeps the Windows Job Object hard cap at 60%, while allowing
                // OpenMVS enough workers to use that budget. On 12 logical CPUs this selects 6;
                // on 16+ it selects at most 8. Non-balanced mode retains the conservative 1-2 cap.
                var powerProfile = Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile);
                bool laptopSafeMode = powerProfile.Key == Hce600PowerProfilePolicy.LaptopSafe;
                int cpuThreads = Math.Clamp(powerProfile.WorkerThreads, 1, 16);
                int existingDepthMaps = CountOpenMvsDepthMaps(outputDirectory);
                SessionBlackBoxLogger.Log("GoPro",
                    $"OpenMVS CPU: DensifyPointCloud --max-threads {cpuThreads}; profile={powerProfile.Name}; Job Object cap={powerProfile.CpuLimitPercent}%; logical CPUs={Environment.ProcessorCount}; existing depth*.dmap={existingDepthMaps}; existing scene.mvs reused={reuseScene}.",
                    new System.Collections.Generic.Dictionary<string, string> {
                        ["OpenMVS_Workspace"] = outputDirectory,
                        ["DepthMaps_Preserved"] = existingDepthMaps.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["MaxThreads"] = cpuThreads.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["PowerProfile"] = powerProfile.Name,
                        ["JobObjectCpuLimitPercent"] = powerProfile.CpuLimitPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    });
                if (existingDepthMaps > 0)
                    onProgress?.Invoke($"OpenMVS Resume: сохранено {existingDepthMaps} готовых/частичных depth*.dmap; повторный запуск не очищает openmvs_local.");

                int effectiveResolutionLevel = ResolveDensifyResolutionLevel(resolutionLevel, laptopSafeMode);
                var densifyArgs = BuildCpuDensifyArguments(scenePath, cpuThreads, algorithm, effectiveResolutionLevel);
                if (laptopSafeMode && effectiveResolutionLevel == 2)
                    onProgress?.Invoke("Ноутбук / Щадящий: DensifyPointCloud --resolution-level 2 (quarter resolution), CPU-only.");

                int densifyAttempt = 0;
                var densify = RunDensifyWithSingleSafeRetry(densifyArgs, scenePath, arguments =>
                {
                    densifyAttempt++;
                    bool safeRetry = densifyAttempt == 2;
                    if (safeRetry)
                        onProgress?.Invoke("DensifyPointCloud завершился с ошибкой. Одна безопасная попытка: 1 поток, 4 views / 3 fuse; готовые depth*.dmap сохраняются.");
                    return RunStage(densifyExe, arguments, outputDirectory,
                        Path.Combine(logDirectory, safeRetry ? "densify-point-cloud-safe-retry.log" : "densify-point-cloud.log"),
                        cancellationToken,
                        diagnosticContext + "; stage=DensifyPointCloud; attempt=" + densifyAttempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        activityFilePath: outputDirectory);
                });

                if (!densify.Success)
                    return Fail("DensifyPointCloud не завершил CPU dense reconstruction после одной безопасной повторной попытки: " + densify.Message,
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
                // Cancellation is control flow, not a dense-stage failure. Propagate it so
                // the block queue can persist Interrupted and stop without running cleanup.
                throw;
            }
            catch (Exception ex)
            {
                return Fail("Ошибка CPU MVS: " + ex.Message, scenePath, densePlyPath, logDirectory);
            }
        }

        /// <summary>
        /// Balanced mode selects up to half of the logical processors, capped at eight.
        /// The Job Object independently enforces the 60% aggregate CPU budget.
        /// </summary>
        public static int ResolveDensifyThreadCount(int logicalProcessors, bool balancedMode)
        {
            if (logicalProcessors < 1)
                throw new ArgumentOutOfRangeException(nameof(logicalProcessors));
            return balancedMode
                ? Math.Clamp(logicalProcessors / 2, 1, Hce600LaptopComputePolicy.MaxBalancedOpenMvsWorkerThreads)
                : Math.Max(1, Math.Min(Hce600LaptopComputePolicy.MaxOpenMvsWorkerThreads, logicalProcessors / 4));
        }


        public sealed record DensifyRetryResult(bool Success, string Message, bool Retried);

        /// <summary>One conservative retry for OpenMVS internal crashes such as 0xC0000409; existing depth*.dmap files are preserved.</summary>
        public static IReadOnlyList<string> BuildSafeDensifyRetryArguments(string scenePath) =>
            new[] { scenePath, "--max-threads", "1", "--resolution-level", "2",
                "--number-views", "4", "--number-views-fuse", "3", "--filter-point-cloud", "1" };

        public static DensifyRetryResult RunDensifyWithSingleSafeRetry(
            IReadOnlyList<string> initialArguments, string scenePath,
            Func<IReadOnlyList<string>, (bool Success, string Message)> execute)
        {
            ArgumentNullException.ThrowIfNull(initialArguments);
            ArgumentNullException.ThrowIfNull(execute);
            var first = execute(initialArguments);
            if (first.Success) return new DensifyRetryResult(true, first.Message, false);
            var retry = execute(BuildSafeDensifyRetryArguments(scenePath));
            return new DensifyRetryResult(retry.Success,
                "Первый запуск: " + first.Message + Environment.NewLine +
                "Безопасная повторная попытка: " + retry.Message, true);
        }

        public static int CountOpenMvsDepthMaps(string openMvsWorkspace)
        {
            if (string.IsNullOrWhiteSpace(openMvsWorkspace) || !Directory.Exists(openMvsWorkspace))
                return 0;
            try
            {
                return Directory.EnumerateFiles(openMvsWorkspace, "depth*.dmap", SearchOption.AllDirectories).Count();
            }
            catch { return 0; }
        }

        /// <summary>
        /// Builds arguments for CPU-only OpenMVS runtimes. Never pass --cuda-device:
        /// CPU builds (including the project's v2.4.0 runtime) reject that option.
        /// </summary>
        public static int ResolveDensifyResolutionLevel(int requestedLevel, bool balancedMode)
        {
            if (requestedLevel is < 0 or > 2)
                throw new ArgumentOutOfRangeException(nameof(requestedLevel), "HCE600 supports resolution levels 0, 1 and 2.");
            return balancedMode ? 2 : requestedLevel;
        }

        public static IReadOnlyList<string> BuildCpuDensifyArguments(
            string scenePath, int cpuThreads, DenseAlgorithm algorithm = DenseAlgorithm.CpuPatchMatch,
            int resolutionLevel = 1)
        {
            if (string.IsNullOrWhiteSpace(scenePath))
                throw new ArgumentException("Scene path must be non-empty.", nameof(scenePath));
            if (cpuThreads < 1 || cpuThreads > 16)
                throw new ArgumentOutOfRangeException(nameof(cpuThreads), "HCE600 CPU densification is limited to 1-16 threads; the selected hardware profile and RAM guard must enforce the machine budget.");
            if (resolutionLevel is < 0 or > 2)
                throw new ArgumentOutOfRangeException(nameof(resolutionLevel), "HCE600 supports verified CPU resolution levels 0, 1 and 2.");
            var args = new List<string>
            {
                scenePath, "--max-threads",
                cpuThreads.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--resolution-level",
                resolutionLevel.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--number-views-fuse", "3",
                "--filter-point-cloud", "1"
            };
            if (algorithm == DenseAlgorithm.CpuSemiGlobalMatching)
            {
                args.Add("--fusion-mode");
                args.Add("-2");
            }
            return args;
        }

        private static (bool Success, string Message) RunStage(
            string executable,
            IEnumerable<string> arguments,
            string workingDirectory,
            string logPath,
            CancellationToken cancellationToken,
            string diagnosticContext,
            string? activityFilePath = null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in arguments)
                psi.ArgumentList.Add(argument);

            try
            {
                PhotogrammetryProcessDiagnostics.RunAsync(
                    psi, "OpenMVS", Path.GetFileName(executable), logPath,
                    diagnosticContext, cancellationToken, activityFilePath: activityFilePath).GetAwaiter().GetResult();
                return (true, "Процесс завершился с ExitCode=0; полный stdout/stderr и метрики сохранены: " + logPath);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string stderrPath = PersistFullStderr(logPath);
                return (false, ex.Message + Environment.NewLine +
                    "Полный stdout/stderr: " + logPath + Environment.NewLine +
                    "Полный stderr: " + stderrPath);
            }
        }

        private static string PersistFullStderr(string logPath)
        {
            string stderrPath = logPath + ".stderr.txt";
            try
            {
                var stderr = new StringBuilder();
                if (File.Exists(logPath))
                    foreach (string line in File.ReadLines(logPath))
                    {
                        int marker = line.IndexOf("[stderr] ", StringComparison.Ordinal);
                        if (marker >= 0) stderr.AppendLine(line.Substring(marker + "[stderr] ".Length));
                    }
                File.WriteAllText(stderrPath,
                    stderr.Length == 0 ? "<stderr пуст или процесс не успел выдать stderr>" + Environment.NewLine : stderr.ToString(),
                    new UTF8Encoding(false));
            }
            catch (Exception ex) { return logPath + " (не удалось вынести stderr отдельно: " + ex.Message + ")"; }
            return stderrPath;
        }

        /// <summary>
        /// Counts actual image files recursively. COLMAP preserves relative image subfolders
        /// in image_undistorter output, so checking only the top-level images directory is incorrect.
        /// </summary>
        public static int CountUndistortedImages(string colmapDenseWorkspace)
        {
            if (string.IsNullOrWhiteSpace(colmapDenseWorkspace)) return 0;
            string imagesDirectory = Path.Combine(colmapDenseWorkspace, "images");
            if (!Directory.Exists(imagesDirectory)) return 0;
            string[] extensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
            return Directory.EnumerateFiles(imagesDirectory, "*", SearchOption.AllDirectories)
                .Count(path => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
        }

        public static bool TryReadPlyHeader(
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

        private static Result Fail(string message, string scenePath, string densePlyPath, string logDirectory)
        {
            var stderrFiles = new List<string>();
            try
            {
                if (Directory.Exists(logDirectory))
                    foreach (string logPath in Directory.GetFiles(logDirectory, "*.log", SearchOption.TopDirectoryOnly))
                        stderrFiles.Add(PersistFullStderr(logPath));
            }
            catch (Exception ex) { stderrFiles.Add("Не удалось перечислить журналы OpenMVS: " + ex.Message); }
            string diagnostics = "OpenMVS diagnostic directory: " + logDirectory +
                (stderrFiles.Count == 0 ? "" : Environment.NewLine + "Full stderr files: " + string.Join("; ", stderrFiles));
            return new Result(false, message + Environment.NewLine + diagnostics,
                scenePath, densePlyPath, 0, false, logDirectory, "OpenMVS CPU");
        }
    }
}
