using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Надёжный MVS-этап наземного COLMAP-конвейера.
    /// Исходный fused.ply сохраняется полностью; в оперативную память загружается
    /// ограниченная выборка для интерактивного просмотра, чтобы не исчерпать RAM.
    /// </summary>
    public static partial class GroundOrthophotoEngine
    {
        public static long LastDenseVertexCount { get; private set; }
        public static string LastDenseCloudPath { get; private set; } = string.Empty;

        private static (bool Ok, string Message) BuildDenseCloud(
            string exePath, string imgDir, string alignedSparseDir, string denseDir,
            bool mapCoordinatesTrusted, Action<string>? onProgress)
        {
            LastDense3DPoints.Clear();
            LastDenseVertexCount = 0;
            LastDenseCloudPath = string.Empty;

            if (!Directory.Exists(imgDir) || !Directory.Exists(alignedSparseDir))
                return (false, "Для MVS отсутствуют папка изображений или sparse-модель.");

            Directory.CreateDirectory(denseDir);
            var detection = GroundDenseBackendDiscovery.Detect();
            onProgress?.Invoke("Проверка аппаратных возможностей: " + detection.Diagnostic);

            onProgress?.Invoke("Подготовка общего COLMAP workspace (undistortion, CPU-safe)...");
            var undistort = RunProcessSync(exePath,
                $"image_undistorter --image_path \"{imgDir}\" --input_path \"{alignedSparseDir}\" --output_path \"{denseDir}\" --output_type COLMAP --max_image_size 1600");
            if (!undistort.Ok)
                return (false, "image_undistorter завершился с ошибкой: " + undistort.Log);

            string denseImages = Path.Combine(denseDir, "images");
            string stereoDir = Path.Combine(denseDir, "stereo");
            if (!Directory.Exists(denseImages) || !Directory.EnumerateFiles(denseImages).Any() ||
                !Directory.Exists(stereoDir))
                return (false, "image_undistorter завершился без обязательных каталогов images/stereo.");

            string? cudaFailure = null;

            // NVIDIA не определяется по названию CPU. Даже при найденной GPU CUDA путь
            // считается выбранным только после успешного запуска обоих COLMAP dense stages.
            if (detection.NvidiaCudaDeviceDetected)
            {
                onProgress?.Invoke("Обнаружена " + detection.NvidiaDeviceName + ". Проверка COLMAP CUDA PatchMatch...");
                var patchMatch = RunProcessSync(exePath,
                    $"patch_match_stereo --workspace_path \"{denseDir}\" --workspace_format COLMAP --PatchMatchStereo.geom_consistency true");
                if (patchMatch.Ok)
                {
                    string depthDir = Path.Combine(stereoDir, "depth_maps");
                    if (Directory.Exists(depthDir) && Directory.EnumerateFiles(depthDir).Any())
                    {
                        onProgress?.Invoke("COLMAP CUDA: Stereo Fusion — объединение карт глубины...");
                        string fusedPly = Path.Combine(denseDir, "fused.ply");
                        var fusion = RunProcessSync(exePath,
                            $"stereo_fusion --workspace_path \"{denseDir}\" --workspace_format COLMAP --input_type geometric --output_path \"{fusedPly}\"");
                        if (fusion.Ok && File.Exists(fusedPly) && new FileInfo(fusedPly).Length > 256)
                        {
                            if (!mapCoordinatesTrusted)
                            {
                                if (TryReadPlyVertexCount(fusedPly, out long localCount, out string countError))
                                {
                                    LastDenseCloudPath = fusedPly;
                                    LastDenseVertexCount = localCount;
                                    return (true, $"COLMAP CUDA создал плотное локальное облако: {localCount:N0} вершин. " +
                                        "Геопривязка не подтверждена; облако сохранено отдельно от МСК-25.");
                                }
                                cudaFailure = countError;
                            }
                            else if (TryLoadDensePlyForMap(fusedPly, out string parseMessage))
                            {
                                LastDenseCloudPath = fusedPly;
                                return (true, $"COLMAP CUDA: {parseMessage}");
                            }
                            else
                            {
                                cudaFailure = parseMessage;
                            }
                        }
                        else
                        {
                            cudaFailure = "COLMAP stereo_fusion: " + fusion.Log;
                        }
                    }
                    else
                    {
                        cudaFailure = "COLMAP PatchMatch не создал карты глубины.";
                    }
                }
                else
                {
                    cudaFailure = "COLMAP CUDA PatchMatch: " + patchMatch.Log;
                }
            }

            // CPU маршрут — самостоятельный MVS backend. COLMAP PatchMatch на CPU
            // здесь не вызывается: OpenMVS получает undistorted COLMAP scene и строит
            // плотные карты/облако собственным CPU алгоритмом.
            if (string.IsNullOrWhiteSpace(detection.OpenMvsBinDirectory))
            {
                string reason = detection.NvidiaCudaDeviceDetected
                    ? "COLMAP CUDA dense этап не прошёл, а OpenMVS runtime не найден."
                    : "NVIDIA CUDA не обнаружена, а OpenMVS CPU runtime не найден.";
                return (false, reason + " " + detection.Diagnostic +
                    " Укажите папку OpenMVS bin в Настройках. Разреженная модель не считается плотным облаком." +
                    (string.IsNullOrWhiteSpace(cudaFailure) ? string.Empty : " Причина отказа CUDA: " + cudaFailure));
            }

            if (_cancelRequested) return (false, "Плотная реконструкция отменена.");

            // Keep scene.mvs beside the undistorted images so OpenMVS relative image paths resolve reliably.
            string openMvsOutput = denseDir;
            Directory.CreateDirectory(openMvsOutput);
            onProgress?.Invoke("OpenMVS CPU PatchMatch: импорт COLMAP и плотная реконструкция...");

            var cpuResult = GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                detection.OpenMvsBinDirectory,
                denseDir,
                openMvsOutput,
                GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                message => onProgress?.Invoke(message),
                _denseCancellation.Token);

            if (!cpuResult.Success && !_cancelRequested)
            {
                // Отдельный, явный CPU fallback: SGM, а не повтор COLMAP dense или sparse.
                onProgress?.Invoke("CPU PatchMatch OpenMVS не завершился. Повтор отдельным CPU SGM алгоритмом...");
                string[] staleOutputs =
                {
                    Path.Combine(openMvsOutput, "scene_dense.mvs"),
                    Path.Combine(openMvsOutput, "scene_dense.ply")
                };
                foreach (string stale in staleOutputs)
                    try { if (File.Exists(stale)) File.Delete(stale); } catch { }
                foreach (string dmap in Directory.Exists(openMvsOutput)
                    ? Directory.GetFiles(openMvsOutput, "*.dmap", SearchOption.AllDirectories)
                    : Array.Empty<string>())
                    try { File.Delete(dmap); } catch { }

                cpuResult = GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                    detection.OpenMvsBinDirectory,
                    denseDir,
                    openMvsOutput,
                    GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuSemiGlobalMatching,
                    message => onProgress?.Invoke(message),
                    _denseCancellation.Token);
            }

            if (!cpuResult.Success)
                return (false, "CPU плотная реконструкция не завершилась. " + cpuResult.Message +
                    (string.IsNullOrWhiteSpace(cudaFailure) ? string.Empty : " COLMAP CUDA также не прошёл: " + cudaFailure));

            LastDenseCloudPath = cpuResult.DensePlyPath;
            LastDenseVertexCount = cpuResult.VertexCount;

            if (!mapCoordinatesTrusted)
            {
                return (true, $"{cpuResult.Backend}: создано плотное локальное облако {cpuResult.VertexCount:N0} вершин. " +
                    "Геопривязка не подтверждена; облако не показано в МСК-25.");
            }

            if (!TryLoadDensePlyForMap(cpuResult.DensePlyPath, out string openMvsParseMessage))
            {
                // Не теряем валидный исходный PLY, но и не проецируем сомнительные
                // координаты в МСК-25 на основании одного факта существования файла.
                LastDense3DPoints.Clear();
                return (true, $"{cpuResult.Backend}: PLY содержит {cpuResult.VertexCount:N0} вершин, " +
                    "но проверка координат для МСК-25 не пройдена. Исходный PLY сохранён. " + openMvsParseMessage);
            }

            return (true, $"{cpuResult.Backend}: {openMvsParseMessage} Полный PLY: {cpuResult.DensePlyPath}");
        }

        /// <summary>
        /// Читает ASCII и binary_little_endian PLY. Полный исходный PLY не переписывается.
        /// В карту попадают только точки с координатами, похожими на метрическую МСК;
        /// локальная, ещё не привязанная модель остаётся в PLY и не маскируется под МСК-25.
        /// </summary>
        private static bool TryReadPlyVertexCount(string plyPath, out long count, out string error)
        {
            count = 0; error = string.Empty;
            try
            {
                using var reader = new BinaryReader(File.OpenRead(plyPath), System.Text.Encoding.ASCII);
                string? line;
                while ((line = ReadPlyHeaderLine(reader)) != null)
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[0] == "element" && parts[1] == "vertex" &&
                        long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) continue;
                    if (parts.Length > 0 && parts[0] == "end_header") break;
                }
                if (count < 1) throw new InvalidDataException("В PLY не найдено число вершин.");
                return true;
            }
            catch (Exception ex) { error = "Не удалось прочитать заголовок dense PLY: " + ex.Message; return false; }
        }

        private static bool TryLoadDensePlyForMap(string plyPath, out string message)
        {
            message = string.Empty;
            LastDense3DPoints.Clear();
            LastDenseVertexCount = 0;

            try
            {
                using var stream = File.OpenRead(plyPath);
                using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                string? format = null;
                long vertexCount = -1;
                var properties = new List<(string Type, string Name)>();
                bool inVertex = false;
                string? line;

                while ((line = ReadPlyHeaderLine(reader)) != null)
                {
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;
                    if (parts[0] == "format" && parts.Length >= 2) format = parts[1];
                    else if (parts[0] == "element" && parts.Length >= 3)
                    {
                        inVertex = parts[1] == "vertex";
                        if (inVertex && !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out vertexCount))
                            throw new InvalidDataException("Некорректное число вершин PLY.");
                    }
                    else if (parts[0] == "property" && inVertex && parts.Length == 3)
                    {
                        properties.Add((parts[1], parts[2]));
                    }
                    else if (parts[0] == "end_header") break;
                }

                if (vertexCount < 1 || properties.Count < 3)
                    throw new InvalidDataException("В PLY нет описания вершин или координат.");
                if (format != "ascii" && format != "binary_little_endian")
                    throw new InvalidDataException($"Неподдерживаемый формат PLY: {format ?? "не указан"}.");

                int ix = properties.FindIndex(p => p.Name == "x");
                int iy = properties.FindIndex(p => p.Name == "y");
                int iz = properties.FindIndex(p => p.Name == "z");
                int ir = properties.FindIndex(p => p.Name is "red" or "r");
                int ig = properties.FindIndex(p => p.Name is "green" or "g");
                int ib = properties.FindIndex(p => p.Name is "blue" or "b");
                if (ix < 0 || iy < 0 || iz < 0)
                    throw new InvalidDataException("В PLY отсутствуют свойства x/y/z.");

                LastDenseVertexCount = vertexCount;
                long sampleStep = Math.Max(1, (long)Math.Ceiling(vertexCount / 750000.0));
                var values = new double[properties.Count];

                for (long i = 0; i < vertexCount; i++)
                {
                    if (format == "ascii")
                    {
                        string? row = ReadPlyHeaderLine(reader);
                        while (row != null && string.IsNullOrWhiteSpace(row)) row = ReadPlyHeaderLine(reader);
                        if (row == null) throw new EndOfStreamException("PLY неожиданно закончился в списке вершин.");
                        string[] fields = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (fields.Length < properties.Count) throw new InvalidDataException("Неполная строка вершины PLY.");
                        for (int p = 0; p < properties.Count; p++)
                            values[p] = double.Parse(fields[p], CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        for (int p = 0; p < properties.Count; p++)
                            values[p] = ReadPlyScalar(reader, properties[p].Type);
                    }

                    if (i % sampleStep != 0) continue;
                    double x = values[ix], y = values[iy], z = values[iz];
                    if (Math.Abs(x) <= 1000 || Math.Abs(y) <= 1000 || z < -20 || z > 250) continue;

                    byte r = ir >= 0 ? (byte)Math.Clamp(values[ir], 0, 255) : (byte)220;
                    byte g = ig >= 0 ? (byte)Math.Clamp(values[ig], 0, 255) : (byte)220;
                    byte b = ib >= 0 ? (byte)Math.Clamp(values[ib], 0, 255) : (byte)220;
                    LastDense3DPoints.Add((x, y, z, 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b));
                }

                if (LastDense3DPoints.Count == 0)
                {
                    message = $"PLY содержит {LastDenseVertexCount:N0} вершин, но ни одна точка не прошла проверку МСК-25. " +
                              "Облако сохранено в исходной системе COLMAP и не добавлено на карту как геопривязанное.";
                    return false;
                }

                message = $"Прочитано вершин PLY: {LastDenseVertexCount:N0}; выборка для просмотра: {LastDense3DPoints.Count:N0}.";
                return true;
            }
            catch (Exception ex)
            {
                message = "Не удалось прочитать dense PLY: " + ex.Message;
                LastDense3DPoints.Clear();
                LastDenseVertexCount = 0;
                return false;
            }
        }

        private static string? ReadPlyHeaderLine(BinaryReader reader)
        {
            var bytes = new List<byte>();
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                byte b = reader.ReadByte();
                if (b == 10) break;
                if (b != 13) bytes.Add(b);
            }
            if (bytes.Count == 0 && reader.BaseStream.Position >= reader.BaseStream.Length) return null;
            return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static double ReadPlyScalar(BinaryReader reader, string type) => type switch
        {
            "char" or "int8" => reader.ReadSByte(),
            "uchar" or "uint8" => reader.ReadByte(),
            "short" or "int16" => reader.ReadInt16(),
            "ushort" or "uint16" => reader.ReadUInt16(),
            "int" or "int32" => reader.ReadInt32(),
            "uint" or "uint32" => reader.ReadUInt32(),
            "float" or "float32" => reader.ReadSingle(),
            "double" or "float64" => reader.ReadDouble(),
            _ => throw new InvalidDataException("Неподдерживаемый тип свойства PLY: " + type)
        };
    }
}
