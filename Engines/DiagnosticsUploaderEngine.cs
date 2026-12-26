using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Creates user-approved diagnostic packages and uploads them only to the private diagnostics repository.
    /// The GitHub token is protected with Windows DPAPI and is never written to app_settings.json.
    /// </summary>
    public static class DiagnosticsUploaderEngine
    {
        private const string Repository = "antonsokolovsmolensk-bit/ExpertNormCAD-Diagnostics";
        private const string ApiRoot = "https://api.github.com/repos/" + Repository + "/contents/";
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExpertNormCAD-Diagnostics/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        public static string CreatePackage(string[] selectedFiles, string[]? mediaFiles = null)
        {
            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Diagnostics_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            try
            {
                string report = SessionBlackBoxLogger.ExportMarkdownForAI(workDir, null, fullDump: true);
                string safeReport = SanitizeText(File.ReadAllText(report, Encoding.UTF8));
                File.WriteAllText(Path.Combine(workDir, "session-report.md"), safeReport, new UTF8Encoding(true));
                if (File.Exists(report)) File.Delete(report);

                // A user-triggered diagnostics upload also captures the visible ExpertNormCAD window
                // and a textual inventory of visible windows, so the report includes UI state.
                CaptureUiSnapshot(workDir);

                string logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs");
                if (Directory.Exists(logsDir))
                {
                    const long processLogBudget = 48L * 1024 * 1024;
                    const long processLogLimit = 8L * 1024 * 1024;
                    long copiedLogBytes = 0;
                    var logManifest = new StringBuilder();
                    logManifest.AppendLine("# Автоматически собранные журналы процессов фотограмметрии");
                    logManifest.AppendLine("- Рекурсивный сбор всех доступных *.log из SessionLogs.");
                    logManifest.AppendLine("- Лимит одного файла: 8 MiB; общий лимит: 48 MiB.");
                    string targetLogs = Path.Combine(workDir, "SessionLogs");
                    Directory.CreateDirectory(targetLogs);
                    // The blackbox is the primary application-level failure record. Copy it first,
                    // before verbose child-process logs can consume the shared SessionLogs budget.
                    string[] blackboxFiles = Directory.GetFiles(logsDir, "blackbox_*.log", SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
                    var prioritizedFiles = blackboxFiles.Concat(
                        Directory.GetFiles(logsDir, "*.log", SearchOption.AllDirectories)
                            .Where(f => !Path.GetFileName(f).StartsWith("blackbox_", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(File.GetLastWriteTimeUtc)).ToArray();

                    foreach (string file in prioritizedFiles)
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            string relative = Path.GetRelativePath(logsDir, file);
                            if (info.Length > processLogLimit)
                            {
                                logManifest.AppendLine("- SKIPPED " + relative + ": exceeds per-file limit 8 MiB");
                                continue;
                            }
                            if (copiedLogBytes + info.Length > processLogBudget)
                            {
                                logManifest.AppendLine("- SKIPPED " + relative + ": shared SessionLogs budget 48 MiB reached");
                                continue;
                            }
                            string target = Path.Combine(targetLogs, relative);
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            string logContent = SanitizeText(File.ReadAllText(file, Encoding.UTF8));
                            File.WriteAllText(target, logContent, new UTF8Encoding(true));
                            copiedLogBytes += info.Length;
                            logManifest.AppendLine("- INCLUDED " + relative + " (" + info.Length + " bytes)" +
                                (Path.GetFileName(file).StartsWith("blackbox_", StringComparison.OrdinalIgnoreCase)
                                    ? " [PRIORITY BLACKBOX]" : string.Empty));
                        }
                        catch (Exception ex)
                        {
                            logManifest.AppendLine("- ERROR " + Path.GetRelativePath(logsDir, file) + ": " + ex);
                        }
                    }
                    logManifest.AppendLine("- Copied bytes: " + copiedLogBytes);
                    File.WriteAllText(Path.Combine(workDir, "SessionLogs", "collection-manifest.md"), logManifest.ToString(), new UTF8Encoding(true));
                    string crash = Path.Combine(logsDir, "crash_startup.txt");
                    if (File.Exists(crash))
                        File.WriteAllText(Path.Combine(workDir, "crash_startup.txt"),
                            SanitizeText(File.ReadAllText(crash, Encoding.UTF8)), new UTF8Encoding(true));
                }

                var metadata = new
                {
                    created_local = DateTimeOffset.Now.ToString("O"),
                    app_version = typeof(DiagnosticsUploaderEngine).Assembly.GetName().Version?.ToString() ?? "unknown",
                    os = Environment.OSVersion.ToString(),
                    framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                    process_architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                    selected_export_count = selectedFiles?.Length ?? 0,
                    media_file_count = mediaFiles?.Length ?? 0,
                    media_files = (mediaFiles ?? Array.Empty<string>()).Where(File.Exists).Select((file, index) => new
                    {
                        index = index + 1,
                        file_name = Path.GetFileName(file),
                        size_bytes = new FileInfo(file).Length,
                        last_write_utc = File.GetLastWriteTimeUtc(file).ToString("O"),
                        sha256 = ComputeSha256(file),
                        note = "Original file is uploaded separately without recompression."
                    }).ToArray(),
                    note = "Selected exports are user-provided. Original media files are uploaded separately, byte-for-byte."
                };
                File.WriteAllText(Path.Combine(workDir, "environment.json"),
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

                // Snapshot only the last explicit equipment scan/import. Do not probe devices here.
                File.WriteAllText(Path.Combine(workDir, "equipment-integration.json"),
                    PrinCeDeviceImportEngine.CreateDiagnosticsSnapshotJson(), new UTF8Encoding(true));

                // Automatically attach the latest GoPro/COLMAP reconstruction diagnostics.
                // Original camera media and generated sector images are not copied into the ZIP.
                CollectAutomaticPhotogrammetryArtifacts(workDir);
                CollectLatestHce600Artifacts(workDir);

                // Inventory only: file names and sizes, never source code or project contents.
                var inventory = new StringBuilder();
                inventory.AppendLine("# Структура каталога приложения (только имена и размеры)");
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                foreach (string file in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                    .Where(f => !f.Contains(Path.DirectorySeparatorChar + "SessionLogs" + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    .Take(2500))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        inventory.Append("- ").Append(Path.GetRelativePath(baseDir, file))
                            .Append(" (").Append(info.Length).AppendLine(" bytes)");
                    }
                    catch { }
                }
                File.WriteAllText(Path.Combine(workDir, "application-file-inventory.md"), inventory.ToString(), Encoding.UTF8);

                if (selectedFiles != null && selectedFiles.Length > 0)
                {
                    string exports = Path.Combine(workDir, "selected_exports");
                    Directory.CreateDirectory(exports);
                    int index = 0;
                    foreach (string file in selectedFiles.Where(File.Exists))
                    {
                        index++;
                        string safeName = Path.GetFileName(file);
                        string target = Path.Combine(exports, $"{index:D2}_{safeName}");
                        File.Copy(file, target, true);
                    }
                }

                string zipPath = Path.Combine(Path.GetTempPath(),
                    $"ExpertNormCAD_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.zip");
                ZipFile.CreateFromDirectory(workDir, zipPath, CompressionLevel.Optimal, false);
                var zipInfo = new FileInfo(zipPath);
                if (zipInfo.Length > 80 * 1024 * 1024)
                {
                    File.Delete(zipPath);
                    throw new InvalidOperationException("Пакет больше 80 МБ — это предел единого диагностического запроса к GitHub. Разделите крупные вложения на несколько отправок.");
                }
                return zipPath;
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void CaptureUiSnapshot(string workDir)
        {
            var app = Application.Current;
            if (app == null) return;

            void Capture()
            {
                var windows = app.Windows.Cast<Window>().Where(w => w.IsVisible).ToArray();
                var state = new StringBuilder();
                state.AppendLine("# Состояние интерфейса на момент отправки диагностики");
                state.AppendLine("- Снимок создаётся только при явной команде пользователя «Отправить диагностику».");
                state.AppendLine("- Активное окно: " + (windows.FirstOrDefault(w => w.IsActive)?.Title ?? "(не определено)"));
                foreach (var window in windows)
                {
                    state.AppendLine($"- Окно: «{window.Title}»; активное={window.IsActive}; " +
                        $"состояние={window.WindowState}; размер={window.ActualWidth:F0}×{window.ActualHeight:F0}; " +
                        $"видимость={window.Visibility}.");
                }
                File.WriteAllText(Path.Combine(workDir, "ui-state.md"), state.ToString(), new UTF8Encoding(true));

                var main = app.MainWindow;
                if (main == null || !main.IsVisible || main.WindowState == WindowState.Minimized ||
                    main.ActualWidth < 2 || main.ActualHeight < 2)
                    return;

                int width = Math.Clamp((int)Math.Ceiling(main.ActualWidth), 1, 6000);
                int height = Math.Clamp((int)Math.Ceiling(main.ActualHeight), 1, 6000);
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(main);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(workDir, "ui-screenshot.png"));
                encoder.Save(stream);
            }

            try
            {
                if (app.Dispatcher.CheckAccess()) Capture();
                else app.Dispatcher.Invoke(Capture);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(workDir, "ui-state-capture-error.txt"),
                    ex.ToString(), new UTF8Encoding(true));
            }
        }

        public static string DescribeAutomaticArtifacts()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string colmapRoot = Path.Combine(documents, "ExpertNormCAD_GoPro_COLMAP");
            string orthoRoot = Path.Combine(documents, "ExpertNormCAD_ГотовыеОртофото_GoPro");
            string latestSession = Directory.Exists(colmapRoot)
                ? Directory.GetDirectories(colmapRoot, "session_*")
                    .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault() ?? string.Empty
                : string.Empty;
            string latestOrtho = Directory.Exists(orthoRoot)
                ? Directory.GetFiles(orthoRoot, "*.png")
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? string.Empty
                : string.Empty;
            var parts = new System.Collections.Generic.List<string>();
            parts.Add(string.IsNullOrWhiteSpace(latestSession)
                ? "сессия COLMAP не найдена"
                : "последняя сессия COLMAP: " + Path.GetFileName(latestSession));
            parts.Add(string.IsNullOrWhiteSpace(latestOrtho)
                ? "PNG ортофото не найден"
                : "последнее ортофото: " + Path.GetFileName(latestOrtho));
            parts.Add("будут добавлены журналы, модели и база COLMAP в пределах лимита пакета");
            parts.Add("исходные фото и видео автоматически не копируются");
            return string.Join("; ", parts);
        }

        private static void CollectAutomaticPhotogrammetryArtifacts(string workDir)
        {
            const long totalBudget = 12L * 1024 * 1024;
            const long perFileLimit = 8L * 1024 * 1024;
            long copiedBytes = 0;
            var copied = new System.Collections.Generic.List<string>();
            var skipped = new System.Collections.Generic.List<string>();

            void CopyIfAllowed(string source, string relativeTarget)
            {
                if (!File.Exists(source)) return;
                try
                {
                    long length = new FileInfo(source).Length;
                    if (length > perFileLimit)
                    {
                        skipped.Add(relativeTarget + " — файл больше 8 МБ");
                        return;
                    }
                    if (copiedBytes + length > totalBudget)
                    {
                        skipped.Add(relativeTarget + " — превышен общий лимит 12 МБ");
                        return;
                    }
                    string target = Path.Combine(workDir, "photogrammetry", relativeTarget);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(source, target, true);
                    copiedBytes += length;
                    copied.Add(relativeTarget + " (" + length + " bytes)");
                }
                catch (Exception ex)
                {
                    skipped.Add(relativeTarget + " — " + ex.Message);
                }
            }

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string colmapRoot = Path.Combine(documents, "ExpertNormCAD_GoPro_COLMAP");
            string session = Directory.Exists(colmapRoot)
                ? Directory.GetDirectories(colmapRoot, "session_*")
                    .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault() ?? string.Empty
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(session))
            {
                string sessionName = Path.GetFileName(session);
                foreach (string name in new[] { "photo-selection-manifest.json", "database.db", "ref_msk25.txt" })
                    CopyIfAllowed(Path.Combine(session, name), Path.Combine("COLMAP", sessionName, name));

                foreach (string folder in new[] { "sparse", "sparse_aligned", "sparse_txt" })
                {
                    string sourceDir = Path.Combine(session, folder);
                    if (!Directory.Exists(sourceDir)) continue;
                    foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)
                        .Where(f => new[] { ".bin", ".txt", ".ply", ".json", ".log" }
                            .Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        string relative = Path.GetRelativePath(session, file);
                        CopyIfAllowed(file, Path.Combine("COLMAP", sessionName, relative));
                    }
                }

                string denseDir = Path.Combine(session, "dense");
                if (Directory.Exists(denseDir))
                {
                    foreach (string file in Directory.EnumerateFiles(denseDir, "*", SearchOption.AllDirectories)
                        .Where(f =>
                        {
                            string rel = Path.GetRelativePath(denseDir, f);
                            if (rel.StartsWith("images" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                return false;
                            return new[] { ".log", ".mvs", ".ply", ".obj", ".mtl", ".txt", ".json", ".cfg" }
                                .Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase);
                        })
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        string relative = Path.GetRelativePath(session, file);
                        CopyIfAllowed(file, Path.Combine("COLMAP", sessionName, relative));
                    }
                }

                string sectorDir = Path.Combine(session, "images");
                if (Directory.Exists(sectorDir))
                {
                    string contact = Path.Combine(workDir, "photogrammetry", "COLMAP", sessionName, "sector-contact-sheet.jpg");
                    Directory.CreateDirectory(Path.GetDirectoryName(contact)!);
                    string[] sectors = Directory.GetFiles(sectorDir, "*.jpg")
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(48).ToArray();
                    if (sectors.Length > 0 && CreateContactSheet(sectors, contact))
                    {
                        long length = new FileInfo(contact).Length;
                        if (copiedBytes + length <= totalBudget)
                        {
                            copiedBytes += length;
                            copied.Add(Path.GetRelativePath(workDir, contact) + " (" + length + " bytes)");
                        }
                        else
                        {
                            File.Delete(contact);
                            skipped.Add("COLMAP sector contact sheet — превышен общий лимит 12 МБ");
                        }
                    }
                }
            }
            else
            {
                skipped.Add("Папка сессий ExpertNormCAD_GoPro_COLMAP не найдена");
            }

            string orthoRoot = Path.Combine(documents, "ExpertNormCAD_ГотовыеОртофото_GoPro");
            string latestPng = Directory.Exists(orthoRoot)
                ? Directory.GetFiles(orthoRoot, "*.png").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? string.Empty
                : string.Empty;
            if (!string.IsNullOrWhiteSpace(latestPng))
            {
                CopyIfAllowed(latestPng, Path.Combine("Orthophoto", Path.GetFileName(latestPng)));
                string world = Path.ChangeExtension(latestPng, ".pgw");
                CopyIfAllowed(world, Path.Combine("Orthophoto", Path.GetFileName(world)));
            }
            else
            {
                skipped.Add("Папка с готовыми GoPro-ортофото или PNG не найдена");
            }

            var report = new StringBuilder();
            report.AppendLine("# Автоматически собранные материалы фотограмметрии");
            report.AppendLine("- Исходные фото/видео и полный набор производных кадров не копируются.");
            report.AppendLine("- Подборка ограничена последней сессией COLMAP и последним GoPro PNG.");
            report.AppendLine("- Максимум на автоматические вложения: 18 МБ; максимум одного файла: 8 МБ.");
            report.AppendLine("- Скопировано байт: " + copiedBytes);
            report.AppendLine();
            report.AppendLine("## Включено");
            foreach (string item in copied) report.AppendLine("- " + item);
            report.AppendLine();
            report.AppendLine("## Не включено");
            foreach (string item in skipped) report.AppendLine("- " + item);
            File.WriteAllText(Path.Combine(workDir, "photogrammetry-auto-collection.md"),
                report.ToString(), new UTF8Encoding(true));
        }

        public static async Task<string> UploadAsync(string zipPath, string[] mediaFiles, string token)
        {
            if (!File.Exists(zipPath)) throw new FileNotFoundException("Диагностический архив не найден.", zipPath);
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Не настроен GitHub token.");
            string runId = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string root = "uploads/" + runId;
            var media = (mediaFiles ?? Array.Empty<string>()).Where(File.Exists).ToArray();
            var oversized = media.FirstOrDefault(file => new FileInfo(file).Length > 45L * 1024 * 1024);
            if (oversized != null)
                throw new InvalidOperationException("Файл " + Path.GetFileName(oversized) + " больше 45 МБ. Уберите его или разделите перед отправкой; ни один файл ещё не загружен.");
            await UploadContentAsync(root + "/ExpertNormCAD_Diagnostics.zip", zipPath, token, "Upload ExpertNormCAD diagnostics archive " + runId);
            var manifestItems = new System.Collections.Generic.List<object>();
            for (int i = 0; i < media.Length; i++)
            {
                string file = media[i];
                var info = new FileInfo(file);
                string storedName = (i + 1).ToString("D3") + "_" + SafeFileName(info.Name);
                string relativePath = root + "/media/originals/" + storedName;
                await UploadContentAsync(relativePath, file, token, "Upload original diagnostic media " + storedName);
                manifestItems.Add(new
                {
                    original_name = info.Name,
                    extension = info.Extension,
                    repository_path = relativePath,
                    size_bytes = info.Length,
                    last_write_utc = info.LastWriteTimeUtc.ToString("O"),
                    sha256 = ComputeSha256(file),
                    uploaded_without_recompression = true
                });
            }
            string manifestPath = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_MediaManifest_" + Guid.NewGuid().ToString("N") + ".json");
            string sheetPath = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_ContactSheet_" + Guid.NewGuid().ToString("N") + ".jpg");
            try
            {
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
                {
                    created_utc = DateTimeOffset.UtcNow.ToString("O"),
                    original_count = manifestItems.Count,
                    originals = manifestItems
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                await UploadContentAsync(root + "/media/media-manifest.json", manifestPath, token, "Upload diagnostic media manifest " + runId);
                if (media.Length > 0 && CreateContactSheet(media, sheetPath))
                    await UploadContentAsync(root + "/media/contact-sheet.jpg", sheetPath, token, "Upload diagnostic media contact sheet " + runId);
            }
            finally
            {
                try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
                try { if (File.Exists(sheetPath)) File.Delete(sheetPath); } catch { }
            }
            return "https://github.com/" + Repository + "/tree/main/" + root;
        }

        private static void CollectLatestHce600Artifacts(string workDir)
        {
            string manifestPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs", "HCE600", "latest-run.json");
            var report = new StringBuilder();
            report.AppendLine("# HCE600 / COLMAP / OpenMVS diagnostic artifacts");
            if (!File.Exists(manifestPath))
            {
                report.AppendLine("Latest HCE600 run manifest was not found. The Global Graph runner now writes this manifest after every completed preflight.");
                string missingDir = Path.Combine(workDir, "photogrammetry", "HCE600");
                Directory.CreateDirectory(missingDir);
                File.WriteAllText(Path.Combine(missingDir, "collection-manifest.md"), report.ToString(), new UTF8Encoding(true));
                return;
            }

            string outputRoot = string.Empty, runRoot = string.Empty, reportPath = string.Empty;
            string framesCsvPath = string.Empty, edgesCsvPath = string.Empty, isolatedCsvPath = string.Empty, runId = string.Empty;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                JsonElement root = json.RootElement;
                string ReadString(string name) =>
                    root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() ?? string.Empty : string.Empty;
                outputRoot = ReadString("outputRoot");
                runRoot = ReadString("runRoot");
                reportPath = ReadString("reportPath");
                framesCsvPath = ReadString("framesCsvPath");
                edgesCsvPath = ReadString("edgesCsvPath");
                isolatedCsvPath = ReadString("isolatedCsvPath");
                runId = ReadString("runId");
            }
            catch (Exception ex)
            {
                report.AppendLine("Cannot read latest-run.json: " + ex);
            }

            const long totalBudget = 32L * 1024 * 1024;
            const long perFileLimit = 8L * 1024 * 1024;
            long copied = 0;
            string targetRoot = Path.Combine(workDir, "photogrammetry", "HCE600");
            Directory.CreateDirectory(targetRoot);
            File.WriteAllText(Path.Combine(targetRoot, "latest-run.json"),
                SanitizeText(File.ReadAllText(manifestPath, Encoding.UTF8)), new UTF8Encoding(true));
            report.AppendLine("Source output directory: " + outputRoot);
            report.AppendLine("Latest Global Graph run: " + (string.IsNullOrWhiteSpace(runId) ? "(not specified)" : runId));

            if (!Directory.Exists(runRoot) && !string.IsNullOrWhiteSpace(reportPath) && File.Exists(reportPath))
                runRoot = Path.GetDirectoryName(reportPath) ?? string.Empty;
            if (!Directory.Exists(runRoot) && Directory.Exists(outputRoot))
            {
                string runsDirectory = Path.Combine(outputRoot, "_GLOBAL_GRAPH_RUNS");
                if (Directory.Exists(runsDirectory))
                    runRoot = Directory.GetDirectories(runsDirectory)
                        .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault() ?? string.Empty;
            }

            var requiredSourcePaths = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(runRoot))
            {
                report.AppendLine("Selected Global Graph run directory: " + runRoot);
                var requiredRunFiles = new[]
                {
                    (Name: "HCE600_GLOBAL_GRAPH_GATE.txt", Path: reportPath),
                    (Name: "HCE600_GLOBAL_GRAPH_FRAMES.csv", Path: framesCsvPath),
                    (Name: "HCE600_GLOBAL_GRAPH_EDGES.csv", Path: edgesCsvPath),
                    (Name: "HCE600_GLOBAL_GRAPH_ISOLATED_FRAMES.csv", Path: isolatedCsvPath)
                };
                foreach (var item in requiredRunFiles)
                {
                    string source = !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path)
                        ? item.Path : Path.Combine(runRoot, item.Name);
                    if (!File.Exists(source))
                    {
                        report.AppendLine("- REQUIRED MISSING " + item.Name + " (expected in latest Global Graph run)");
                        continue;
                    }
                    try
                    {
                        string destination = Path.Combine(targetRoot, item.Name);
                        CopySanitizedTextFile(source, destination);
                        requiredSourcePaths.Add(Path.GetFullPath(source));
                        long size = new FileInfo(source).Length;
                        copied += size;
                        report.AppendLine("- REQUIRED INCLUDED " + item.Name + " (" + size + " bytes; latest run)");
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine("- REQUIRED ERROR " + item.Name + ": " + ex);
                    }
                }
            }
            else
            {
                report.AppendLine("Latest Global Graph run directory is not available: " + runRoot);
            }

            if (Directory.Exists(outputRoot))
            {
                foreach (string file in Directory.EnumerateFiles(outputRoot, "*", SearchOption.AllDirectories)
                    .Where(f => new[] { ".log", ".csv", ".json", ".txt" }
                        .Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .Where(f => !requiredSourcePaths.Contains(Path.GetFullPath(f)))
                    .OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        string relative = Path.GetRelativePath(outputRoot, file);
                        if (info.Length > perFileLimit) { report.AppendLine("- SKIPPED " + relative + ": larger than 8 MiB"); continue; }
                        if (copied + info.Length > totalBudget) { report.AppendLine("- SKIPPED " + relative + ": 32 MiB HCE600 budget reached"); continue; }
                        string target = Path.Combine(targetRoot, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        CopySanitizedTextFile(file, target);
                        copied += info.Length;
                        report.AppendLine("- INCLUDED " + relative + " (" + info.Length + " bytes)");
                    }
                    catch (Exception ex) { report.AppendLine("- ERROR " + Path.GetFileName(file) + ": " + ex); }
                }

                foreach (string ply in Directory.EnumerateFiles(outputRoot, "*.ply", SearchOption.AllDirectories))
                {
                    try
                    {
                        var info = new FileInfo(ply);
                        report.AppendLine("- PLY INVENTORY " + Path.GetRelativePath(outputRoot, ply) +
                            " (" + info.Length + " bytes; modified " + info.LastWriteTimeUtc.ToString("O") + ")");
                    }
                    catch { }
                }
            }
            else report.AppendLine("HCE600 output directory is not available: " + outputRoot);

            report.AppendLine("Copied diagnostic bytes: " + copied);
            report.AppendLine("Required Global Graph reports are copied outside the generic 8 MiB per-file / 32 MiB total budget.");
            File.WriteAllText(Path.Combine(targetRoot, "collection-manifest.md"), report.ToString(), new UTF8Encoding(true));
        }

        private static void CopySanitizedTextFile(string source, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var reader = new StreamReader(source, Encoding.UTF8, true);
            using var writer = new StreamWriter(destination, false, new UTF8Encoding(true));
            string? line;
            while ((line = reader.ReadLine()) != null)
                writer.WriteLine(SanitizeText(line));
        }

        private static async Task UploadContentAsync(string relativePath, string sourceFile, string token, string message)
        {
            byte[] bytes = await File.ReadAllBytesAsync(sourceFile);
            string encodedPath = string.Join("/", relativePath.Split('/').Select(Uri.EscapeDataString));
            using var request = new HttpRequestMessage(HttpMethod.Put, ApiRoot + encodedPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                message = message,
                content = Convert.ToBase64String(bytes),
                branch = "main"
            }), Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                string detail = body.Length > 1200 ? body.Substring(0, 1200) : body;
                throw new InvalidOperationException("Не удалось загрузить " + Path.GetFileName(sourceFile) + ": GitHub вернул " + (int)response.StatusCode + " (" + response.ReasonPhrase + "). " + detail);
            }
        }

        private static bool CreateContactSheet(string[] files, string outputPath)
        {
            var valid = files.Where(File.Exists).Take(48).ToArray();
            if (valid.Length == 0) return false;
            const int columns = 4, cellWidth = 300, cellHeight = 230, imageWidth = 280, imageHeight = 185;
            int rows = (int)Math.Ceiling(valid.Length / (double)columns);
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, columns * cellWidth, rows * cellHeight));
                for (int i = 0; i < valid.Length; i++)
                {
                    try
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = imageWidth;
                        bitmap.UriSource = new Uri(valid[i], UriKind.Absolute);
                        bitmap.EndInit();
                        bitmap.Freeze();
                        double scale = Math.Min(imageWidth / (double)bitmap.PixelWidth, imageHeight / (double)bitmap.PixelHeight);
                        double w = bitmap.PixelWidth * scale, h = bitmap.PixelHeight * scale;
                        double x = (i % columns) * cellWidth + (cellWidth - w) / 2;
                        double y = (i / columns) * cellHeight + 4 + (imageHeight - h) / 2;
                        dc.DrawImage(bitmap, new Rect(x, y, w, h));
                        string caption = (i + 1).ToString("D2") + ". " + Path.GetFileName(valid[i]);
                        var label = new FormattedText(caption, System.Globalization.CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Brushes.Black,
                            1.0);
                        dc.DrawText(label, new Point((i % columns) * cellWidth + 8, (i / columns) * cellHeight + 194));
                    }
                    catch { }
                }
            }
            var rendered = new RenderTargetBitmap(columns * cellWidth, rows * cellHeight, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(rendered));
            using var output = File.Create(outputPath);
            encoder.Save(output);
            return true;
        }

        private static string ComputeSha256(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private static string SafeFileName(string name)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
            return Regex.Replace(name, @"[^A-Za-z0-9._-]", "_");
        }

        private static string SanitizeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Regex.Replace(text, @"(?i)(authorization\s*[:=]\s*(?:bearer|token)\s+)[^\s,;]+", "$1[REDACTED]");
            text = Regex.Replace(text, @"(?i)(password|passwd|secret|api[_-]?key|access[_-]?token)(\s*[:=]\s*)[^\s,;]+", "$1$2[REDACTED]");
            text = Regex.Replace(text, @"gh[pousr]_[A-Za-z0-9_]{20,}", "[REDACTED_GITHUB_TOKEN]");
            return text;
        }

    }
}
