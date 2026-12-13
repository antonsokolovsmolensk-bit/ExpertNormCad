using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security;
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
        private static readonly string TokenPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "github-diagnostics-token.bin");

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExpertNormCAD-Diagnostics/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        public static bool HasSavedToken => File.Exists(TokenPath);

        public static void SaveToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new ArgumentException("GitHub token is empty.", nameof(token));

            byte[] plain = Encoding.UTF8.GetBytes(token.Trim());
            byte[] encrypted = DpapiProtect(plain);
            string? dir = Path.GetDirectoryName(TokenPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(TokenPath, encrypted);
            Array.Clear(plain, 0, plain.Length);
        }

        public static string? ReadToken()
        {
            if (!File.Exists(TokenPath)) return null;
            byte[] encrypted = File.ReadAllBytes(TokenPath);
            byte[] plain = DpapiUnprotect(encrypted);
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain, 0, plain.Length); }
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

                string logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs");
                if (Directory.Exists(logsDir))
                {
                    string targetLogs = Path.Combine(workDir, "SessionLogs");
                    Directory.CreateDirectory(targetLogs);
                    foreach (string file in Directory.GetFiles(logsDir, "*.log").TakeLast(12))
                    {
                        string content = SanitizeText(File.ReadAllText(file, Encoding.UTF8));
                        File.WriteAllText(Path.Combine(targetLogs, Path.GetFileName(file)), content, new UTF8Encoding(true));
                    }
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
                if (zipInfo.Length > 24 * 1024 * 1024)
                {
                    File.Delete(zipPath);
                    throw new InvalidOperationException("Пакет больше 24 МБ. Уберите часть крупных экспортов и повторите выгрузку.");
                }
                return zipPath;
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        public static async Task<string> UploadAsync(string zipPath, string[] mediaFiles, string token)
        {
            if (!File.Exists(zipPath)) throw new FileNotFoundException("Диагностический архив не найден.", zipPath);
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Не настроен GitHub token.");
            string runId = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string root = "uploads/" + runId;
            await UploadContentAsync(root + "/ExpertNormCAD_Diagnostics.zip", zipPath, token, "Upload ExpertNormCAD diagnostics archive " + runId);
            var media = (mediaFiles ?? Array.Empty<string>()).Where(File.Exists).ToArray();
            var manifestItems = new System.Collections.Generic.List<object>();
            for (int i = 0; i < media.Length; i++)
            {
                string file = media[i];
                var info = new FileInfo(file);
                if (info.Length > 45L * 1024 * 1024)
                    throw new InvalidOperationException("Файл " + info.Name + " больше 45 МБ. Архив уже отправлен; этот файл не загружен. Папка: https://github.com/" + Repository + "/tree/main/" + root);
                string storedName = (i + 1).ToString("D3") + "_" + SafeFileName(info.Name);
                string relativePath = root + "/media/originals/" + storedName;
                await UploadContentAsync(relativePath, file, token, "Upload original diagnostic media " + storedName);
                manifestItems.Add(new
                {
                    original_name = info.Name,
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
                            VisualTreeHelper.GetDpi(visual).PixelsPerDip);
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

        private static byte[] DpapiProtect(byte[] input) => DpapiTransform(input, protect: true);
        private static byte[] DpapiUnprotect(byte[] input) => DpapiTransform(input, protect: false);

        private static byte[] DpapiTransform(byte[] input, bool protect)
        {
            DataBlob inputBlob = default;
            DataBlob outputBlob = default;
            IntPtr inputPtr = IntPtr.Zero;
            try
            {
                inputPtr = Marshal.AllocHGlobal(input.Length);
                Marshal.Copy(input, 0, inputPtr, input.Length);
                inputBlob.cbData = input.Length;
                inputBlob.pbData = inputPtr;
                bool ok = protect
                    ? CryptProtectData(ref inputBlob, "ExpertNormCAD GitHub diagnostics", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outputBlob)
                    : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outputBlob);
                if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                byte[] result = new byte[outputBlob.cbData];
                Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
                return result;
            }
            finally
            {
                if (inputPtr != IntPtr.Zero) Marshal.FreeHGlobal(inputPtr);
                if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(ref DataBlob pDataIn, string szDataDescr,
            IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
