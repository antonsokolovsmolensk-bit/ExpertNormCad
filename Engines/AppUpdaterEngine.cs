using ExpertNormCAD.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD.Engines
{
    public sealed class AppUpdateManifest
    {
        public string Version { get; set; } = "1.0.0";
        public string ReleaseDate { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public string PackageFileName { get; set; } = "ExpertNormCAD_Update.zip";
        public string PackageDownloadUrl { get; set; } = string.Empty;
        public string ReleasePageUrl { get; set; } = string.Empty;
    }

    /// <summary>
    /// Обновления из локальной/сетевой папки и официальных GitHub Releases.
    /// Обновляется только опубликованный пакет приложения; данные пользователя не входят в пакет.
    /// </summary>
    public static class AppUpdaterEngine
    {
        private const string GitHubLatestReleaseApi =
            "https://api.github.com/repos/antonsokolovsmolensk-bit/ExpertNormCad/releases/latest";
        private const string GitHubReleaseAssetPrefix =
            "https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/";

        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExpertNormCAD-Updater/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        public static Version GetCurrentAppVersion()
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v ?? new Version(1, 0, 0, 0);
        }

        public static string ResolveUpdatesFolder()
        {
            string saved = AppSettingsManager.Current.UpdatesFolder;
            if (!string.IsNullOrWhiteSpace(saved))
                return saved.Trim();

            string docDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ExpertNormCAD_Updates");
            Directory.CreateDirectory(docDir);
            return docDir;
        }

        public static (bool HasUpdate, AppUpdateManifest? Manifest, string StatusMessage) CheckForUpdates(string updatesFolder)
        {
            if (string.IsNullOrWhiteSpace(updatesFolder) || !Directory.Exists(updatesFolder))
                return (false, null, $"Папка обновлений не найдена:\n{updatesFolder}");

            string manifestPath = Path.Combine(updatesFolder, "version.json");
            if (!File.Exists(manifestPath))
                return (false, null, "В указанной папке нет файла version.json.");

            try
            {
                var manifest = JsonSerializer.Deserialize<AppUpdateManifest>(
                    File.ReadAllText(manifestPath, Encoding.UTF8),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (manifest == null || !Version.TryParse(manifest.Version, out var remoteVer))
                    return (false, null, "Некорректный формат версии в файле version.json.");

                var localVer = GetCurrentAppVersion();
                if (remoteVer > localVer)
                {
                    return (true, manifest,
                        $"Доступна новая версия {manifest.Version} (текущая: {localVer.Major}.{localVer.Minor}.{localVer.Build}).");
                }

                return (false, manifest,
                    $"Установлена актуальная версия ({localVer.Major}.{localVer.Minor}.{localVer.Build}).");
            }
            catch (Exception ex)
            {
                return (false, null, $"Ошибка чтения version.json: {ex.Message}");
            }
        }

        public static async Task<(bool HasUpdate, AppUpdateManifest? Manifest, string StatusMessage)> CheckForGitHubUpdatesAsync()
        {
            try
            {
                using var checkTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var response = await Http.GetAsync(GitHubLatestReleaseApi, checkTimeout.Token);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return (false, null, "На GitHub пока нет опубликованного стабильного релиза ExpertNormCAD.");

                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync();
                using var doc = await JsonDocument.ParseAsync(stream);
                var root = doc.RootElement;

                string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
                string versionText = tag.TrimStart('v', 'V');
                if (!Version.TryParse(versionText, out var remoteVersion))
                    return (false, null, $"GitHub вернул некорректный номер версии: {tag}");

                string packageName = "ExpertNormCAD_Update.zip";
                string downloadUrl = string.Empty;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                        if (!string.Equals(name, packageName, StringComparison.OrdinalIgnoreCase)) continue;
                        downloadUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                            ? urlEl.GetString() ?? string.Empty
                            : string.Empty;
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(downloadUrl) ||
                    !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var assetUri) ||
                    assetUri.Scheme != Uri.UriSchemeHttps ||
                    !assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                    !assetUri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null, $"В релизе {tag} не найден безопасный пакет {packageName}.");
                }

                string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
                string releaseDate = root.TryGetProperty("published_at", out var dateEl) ? dateEl.GetString() ?? string.Empty : string.Empty;
                var manifest = new AppUpdateManifest
                {
                    Version = remoteVersion.ToString(),
                    ReleaseDate = releaseDate,
                    Notes = string.IsNullOrWhiteSpace(notes) ? "Исправления и улучшения ExpertNormCAD." : notes,
                    PackageFileName = packageName,
                    PackageDownloadUrl = downloadUrl,
                    ReleasePageUrl = root.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? string.Empty : string.Empty
                };

                Version current = GetCurrentAppVersion();
                if (remoteVersion > current)
                    return (true, manifest, $"На GitHub доступна версия {remoteVersion} (установлена {current}).");

                return (false, manifest, $"На GitHub опубликована версия {remoteVersion}; установлена актуальная версия {current}.");
            }
            catch (Exception ex)
            {
                return (false, null, $"Не удалось проверить GitHub Releases: {ex.Message}");
            }
        }

        public static async Task<(bool Ok, string Message)> InstallUpdateAndRestartAsync(
            string updatesFolder,
            AppUpdateManifest manifest)
        {
            string zipPath;
            bool downloadedFromGitHub = !string.IsNullOrWhiteSpace(manifest.PackageDownloadUrl);

            if (downloadedFromGitHub)
            {
                if (!Uri.TryCreate(manifest.PackageDownloadUrl, UriKind.Absolute, out var assetUri) ||
                    assetUri.Scheme != Uri.UriSchemeHttps ||
                    !assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                    !assetUri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                    return (false, "Ссылка на пакет обновления не прошла проверку безопасности.");

                string downloadFolder = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Updates");
                Directory.CreateDirectory(downloadFolder);
                zipPath = Path.Combine(downloadFolder, Path.GetFileName(manifest.PackageFileName));

                try
                {
                    using var response = await Http.GetAsync(assetUri, HttpCompletionOption.ResponseHeadersRead);
                    response.EnsureSuccessStatusCode();
                    await using var output = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await response.Content.CopyToAsync(output);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                    return (false, $"Не удалось скачать пакет с GitHub: {ex.Message}");
                }
            }
            else
            {
                zipPath = Path.Combine(updatesFolder, Path.GetFileName(manifest.PackageFileName));
                if (!File.Exists(zipPath))
                    return (false, $"Архив обновления не найден:\n{zipPath}");
            }

            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string exePath = Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(appDir, "ExpertNormCAD.exe");

            string stagingDir = Path.Combine(Path.GetTempPath(), $"ExpertNormCAD_Stage_{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDir);

            try
            {
                await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true));

                // Не запускаем замену файлов, если архив не содержит исполняемый файл
                // в корне пакета: это защищает установленную копию от неверного ZIP.
                if (!File.Exists(Path.Combine(stagingDir, "ExpertNormCAD.exe")))
                    throw new InvalidDataException("В архиве отсутствует ExpertNormCAD.exe в корне пакета.");
            }
            catch (Exception ex)
            {
                try { Directory.Delete(stagingDir, true); } catch { }
                return (false, $"Пакет обновления повреждён или имеет неверную структуру: {ex.Message}");
            }

            string batPath = Path.Combine(Path.GetTempPath(), $"apply_enc_update_{Guid.NewGuid():N}.bat");
            string backupDir = Path.Combine(Path.GetTempPath(), $"ExpertNormCAD_Backup_{Guid.NewGuid():N}");
            string logPath = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Update.log");
            int pid = Environment.ProcessId;

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 > nul");
            sb.AppendLine($"set \"LOG={logPath}\"");
            sb.AppendLine("echo ExpertNormCAD update started > %LOG%");
            sb.AppendLine(":waitloop");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>NUL | find /I /N \"{pid}\">NUL");
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"0\" (");
            sb.AppendLine("  timeout /t 1 /nobreak > nul");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine($"robocopy \"{appDir}\" \"{backupDir}\" /E /R:1 /W:1 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine($"robocopy \"{stagingDir}\" \"{appDir}\" /E /R:5 /W:2 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto copyfailed");
            sb.AppendLine($"if not exist \"{exePath}\" goto copyfailed");
            sb.AppendLine("echo Update completed successfully >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"rmdir /S /Q \"{backupDir}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":copyfailed");
            sb.AppendLine("echo Update failed. Restoring previous application files... >> %LOG%");
            sb.AppendLine($"robocopy \"{backupDir}\" \"{appDir}\" /E /R:3 /W:2 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" notepad.exe \"{logPath}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");

            File.WriteAllText(batPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{batPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });

            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
            return (true, "Пакет проверен. Программа закроется, обновит файлы и запустится снова.");
        }
    }
}