using ExpertNormCAD.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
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
        public string DeltaDownloadUrl { get; set; } = string.Empty;
        public string DeltaManifestDownloadUrl { get; set; } = string.Empty;
    }

    /// <summary>
    /// Обновления из локальной/сетевой папки и официальных GitHub Releases.
    /// Обновляется только опубликованный пакет приложения; данные пользователя не входят в пакет.
    /// </summary>
    public sealed record UpdateProgress(string Stage, long BytesReceived, long? TotalBytes);

    public sealed record ControlBuildInfo(string Tag, string Name, string PublishedAt, string Notes, string DownloadUrl, string ReleasePageUrl, int BuildNumber);

    public static class AppUpdaterEngine
    {
        private const string GitHubLatestReleaseApi =
            "https://api.github.com/repos/antonsokolovsmolensk-bit/ExpertNormCad/releases?per_page=100";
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

        private static int CompareReleaseVersions(Version left, Version right)
        {
            int result = left.Major.CompareTo(right.Major);
            if (result != 0) return result;
            result = left.Minor.CompareTo(right.Minor);
            if (result != 0) return result;
            return left.Build.CompareTo(right.Build);
        }

        public static Version GetCurrentAppVersion()
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v ?? new Version(1, 0, 0, 0);
        }

        // Control builds use the independent CI run number in InformationalVersion:
        // 1.10.15+build.2482. Stable release version comparison remains unchanged.
        public static int GetCurrentBuildNumber()
        {
            string informationalVersion = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
            return ParseBuildNumberFromInformationalVersion(informationalVersion);
        }

        public static int ParseBuildNumberFromInformationalVersion(string? informationalVersion)
        {
            if (string.IsNullOrWhiteSpace(informationalVersion)) return 0;
            const string marker = "+build.";
            const string featureMarker = "+feature.";
            int markerIndex = informationalVersion.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            int markerLength = marker.Length;
            if (markerIndex < 0)
            {
                markerIndex = informationalVersion.IndexOf(featureMarker, StringComparison.OrdinalIgnoreCase);
                markerLength = featureMarker.Length;
            }
            if (markerIndex < 0) return 0;
            string suffix = informationalVersion.Substring(markerIndex + markerLength);
            int digitCount = 0;
            while (digitCount < suffix.Length && char.IsDigit(suffix[digitCount])) digitCount++;
            return digitCount > 0 && int.TryParse(suffix.Substring(0, digitCount), out int buildNumber)
                ? buildNumber
                : 0;
        }

        private static int ParseTrailingBuildNumber(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            int end = value.Length - 1;
            while (end >= 0 && !char.IsDigit(value[end])) end--;
            if (end < 0) return 0;
            int start = end;
            while (start >= 0 && char.IsDigit(value[start])) start--;
            return int.TryParse(value.Substring(start + 1, end - start), out int buildNumber)
                ? buildNumber
                : 0;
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
                if (CompareReleaseVersions(remoteVer, localVer) > 0)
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
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync();
                using var doc = await JsonDocument.ParseAsync(stream);
                var releases = doc.RootElement;
                if (releases.ValueKind != JsonValueKind.Array)
                    return (false, null, "GitHub вернул некорректный список релизов.");

                // GitHub /releases/latest excludes prereleases. Scan the complete published
                // release page instead, then choose the highest semantic version with a usable
                // package. This avoids depending on release creation/edit ordering.
                JsonElement selectedRelease = default;
                Version? selectedVersion = null;
                string selectedTag = string.Empty;
                string selectedVersionText = string.Empty;
                string selectedPackageName = string.Empty;
                string selectedDownloadUrl = string.Empty;
                string selectedDeltaDownloadUrl = string.Empty;
                string selectedDeltaManifestDownloadUrl = string.Empty;

                foreach (var candidate in releases.EnumerateArray())
                {
                    bool draft = candidate.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
                    string candidateTag = candidate.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
                    if (draft || string.IsNullOrWhiteSpace(candidateTag) ||
                        candidateTag.StartsWith("control-", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string candidateVersionText = candidateTag.TrimStart('v', 'V');
                    string numericVersion = candidateVersionText;
                    int suffixIndex = numericVersion.IndexOfAny(new[] { '-', '+' });
                    if (suffixIndex >= 0) numericVersion = numericVersion[..suffixIndex];
                    if (!Version.TryParse(numericVersion, out var parsedVersion)) continue;
                    var candidateVersion = new Version(parsedVersion.Major, parsedVersion.Minor, Math.Max(0, parsedVersion.Build));
                    if (selectedVersion != null && CompareReleaseVersions(candidateVersion, selectedVersion) <= 0) continue;

                    // Prefer the standard lightweight package; retain compatibility with older
                    // stable releases that only published ExpertNormCAD_Update.zip.
                    string packageName = "ExpertNormCAD-Standard-win-x64.zip";
                    string downloadUrl = string.Empty;
                    string legacyDownloadUrl = string.Empty;
                    string deltaDownloadUrl = string.Empty;
                    string deltaManifestDownloadUrl = string.Empty;
                    if (candidate.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                            string assetUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;
                            if (string.Equals(assetName, packageName, StringComparison.OrdinalIgnoreCase)) downloadUrl = assetUrl;
                            else if (string.Equals(assetName, "ExpertNormCAD_Update.zip", StringComparison.OrdinalIgnoreCase)) legacyDownloadUrl = assetUrl;
                            else if (string.Equals(assetName, "ExpertNormCAD_Delta.zip", StringComparison.OrdinalIgnoreCase)) deltaDownloadUrl = assetUrl;
                            else if (string.Equals(assetName, "ExpertNormCAD_Delta.json", StringComparison.OrdinalIgnoreCase)) deltaManifestDownloadUrl = assetUrl;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(legacyDownloadUrl))
                    {
                        packageName = "ExpertNormCAD_Update.zip";
                        downloadUrl = legacyDownloadUrl;
                    }

                    if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var assetUri) ||
                        assetUri.Scheme != Uri.UriSchemeHttps ||
                        !assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                        !assetUri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    selectedRelease = candidate;
                    selectedVersion = candidateVersion;
                    selectedTag = candidateTag;
                    selectedVersionText = candidateVersionText;
                    selectedPackageName = packageName;
                    selectedDownloadUrl = downloadUrl;
                    selectedDeltaDownloadUrl = deltaDownloadUrl;
                    selectedDeltaManifestDownloadUrl = deltaManifestDownloadUrl;
                }

                if (selectedVersion == null || selectedRelease.ValueKind == JsonValueKind.Undefined)
                    return (false, null, "На GitHub пока нет опубликованных стабильных релизов с доступным ZIP-пакетом ExpertNormCAD.");

                string notes = selectedRelease.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
                string releaseDate = selectedRelease.TryGetProperty("published_at", out var dateEl) ? dateEl.GetString() ?? string.Empty : string.Empty;
                string releasePage = selectedRelease.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? string.Empty : string.Empty;
                var manifest = new AppUpdateManifest
                {
                    Version = selectedVersionText,
                    ReleaseDate = releaseDate,
                    Notes = string.IsNullOrWhiteSpace(notes) ? "Исправления и улучшения ExpertNormCAD." : notes,
                    PackageFileName = selectedPackageName,
                    PackageDownloadUrl = selectedDownloadUrl,
                    ReleasePageUrl = releasePage,
                    DeltaDownloadUrl = selectedDeltaDownloadUrl,
                    DeltaManifestDownloadUrl = selectedDeltaManifestDownloadUrl
                };

                Version current = GetCurrentAppVersion();
                if (CompareReleaseVersions(selectedVersion, current) > 0)
                    return (true, manifest, $"На GitHub доступна версия {selectedVersionText} (установлена {current}).");

                return (false, manifest, $"На GitHub опубликована версия {selectedVersionText}; установлена версия {current}.");
            }
            catch (Exception ex)
            {
                return (false, null, $"Не удалось проверить GitHub Releases: {ex.Message}");
            }
        }


        private static void ValidateRelativeUpdatePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
                relativePath.Contains(':') || relativePath.Contains('"') ||
                relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.None)
                    .Any(part => part == ".." || part == "." || part.Length == 0))
                throw new InvalidDataException($"Недопустимый путь в манифесте обновления: {relativePath}");
        }

        public static async Task<(ControlBuildInfo? Build, string StatusMessage)> GetLatestControlBuildAsync()
        {
            try
            {
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var response = await Http.GetAsync(GitHubLatestReleaseApi, timeout.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync();
                using var doc = await JsonDocument.ParseAsync(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return (null, "GitHub вернул некорректный список контрольных сборок.");
                foreach (var release in doc.RootElement.EnumerateArray())
                {
                    bool draft = release.TryGetProperty("draft", out var draftEl) && draftEl.GetBoolean();
                    bool prerelease = release.TryGetProperty("prerelease", out var preEl) && preEl.GetBoolean();
                    string tag = release.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
                    if (draft || !prerelease || !tag.StartsWith("control-", StringComparison.OrdinalIgnoreCase)) continue;
                    string assetUrl = string.Empty;
                    if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                            if (!string.Equals(assetName, "ExpertNormCAD-Standard-win-x64.zip", StringComparison.OrdinalIgnoreCase)) continue;
                            assetUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty; break;
                        }
                    }
                    if (!Uri.TryCreate(assetUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string name = release.TryGetProperty("name", out var titleEl) ? titleEl.GetString() ?? tag : tag;
                    string date = release.TryGetProperty("published_at", out var dateEl) ? dateEl.GetString() ?? string.Empty : string.Empty;
                    string notes = release.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
                    string page = release.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? string.Empty : string.Empty;
                    int buildNumber = ParseTrailingBuildNumber(name);
                    return (new ControlBuildInfo(tag, name, date, notes, assetUrl, page, buildNumber), $"Найдена контрольная сборка {tag} (build {buildNumber}).");
                }
                return (null, "Опубликованных контрольных сборок пока нет. Они появятся после успешной сборки ветки разработки.");
            }
            catch (Exception ex) { return (null, $"Не удалось получить контрольные сборки: {ex.Message}"); }
        }

        public static async Task DownloadControlBuildAsync(ControlBuildInfo build, string destinationPath, IProgress<UpdateProgress>? progress = null)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            if (!Uri.TryCreate(build.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Ссылка контрольной сборки не прошла проверку безопасности.");
            await DownloadFileWithProgressAsync(build.DownloadUrl, destinationPath, progress, "Скачиваем контрольную сборку…");
        }

        private static async Task DownloadFileWithProgressAsync(
            string url, string destinationPath, IProgress<UpdateProgress>? progress, string stage)
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            byte[] buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                received += read;
                progress?.Report(new UpdateProgress(stage, received, total));
            }
            progress?.Report(new UpdateProgress(stage, received, total));
        }

        public static async Task<(bool Ok, string Message)> InstallUpdateAndRestartAsync(
            string updatesFolder,
            AppUpdateManifest manifest,
            IProgress<UpdateProgress>? progress = null)
        {

            string zipPath = string.Empty;
            bool downloadedFromGitHub = !string.IsNullOrWhiteSpace(manifest.PackageDownloadUrl);
            bool isDelta = false;
            var filesToDelete = new List<string>();
            string downloadFolder = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Updates");
            Directory.CreateDirectory(downloadFolder);

            bool IsTrustedReleaseUrl(string value)
            {
                return Uri.TryCreate(value, UriKind.Absolute, out var u) &&
                    u.Scheme == Uri.UriSchemeHttps &&
                    u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                    u.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase);
            }

            try
            {
                if (downloadedFromGitHub)
                {
                    if (IsTrustedReleaseUrl(manifest.DeltaDownloadUrl) &&
                        IsTrustedReleaseUrl(manifest.DeltaManifestDownloadUrl))
                    {
                      try
                      {
                        string deltaManifestPath = Path.Combine(downloadFolder, "ExpertNormCAD_Delta.json");
                        progress?.Report(new UpdateProgress("Получаем описание обновления…", 0, null));
                        await DownloadFileWithProgressAsync(manifest.DeltaManifestDownloadUrl, deltaManifestPath, progress, "Получаем описание обновления…");

                        using var deltaDoc = JsonDocument.Parse(await File.ReadAllTextAsync(deltaManifestPath, Encoding.UTF8));
                        var deltaRoot = deltaDoc.RootElement;
                        string baseVersion = deltaRoot.TryGetProperty("BaseVersion", out var baseEl) ? baseEl.GetString() ?? "" : "";
                        if (Version.TryParse(baseVersion, out var parsedBase) && parsedBase.Major == GetCurrentAppVersion().Major && parsedBase.Minor == GetCurrentAppVersion().Minor && parsedBase.Build == GetCurrentAppVersion().Build)
                        {
                            zipPath = Path.Combine(downloadFolder, "ExpertNormCAD_Delta.zip");
                            await DownloadFileWithProgressAsync(manifest.DeltaDownloadUrl, zipPath, progress, "Скачиваем небольшое обновление…");

                            if (deltaRoot.TryGetProperty("Delete", out var deleteArray) && deleteArray.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in deleteArray.EnumerateArray())
                                {
                                    string relative = item.GetString() ?? "";
                                    ValidateRelativeUpdatePath(relative);
                                    filesToDelete.Add(relative);
                                }
                            }

                            if (!deltaRoot.TryGetProperty("Files", out var fileArray) || fileArray.ValueKind != JsonValueKind.Array)
                                throw new InvalidDataException("В delta-манифесте отсутствует список файлов.");

                            using var archive = ZipFile.OpenRead(zipPath);
                            foreach (var item in fileArray.EnumerateArray())
                            {
                                string relative = item.GetProperty("Path").GetString() ?? "";
                                string expectedHash = item.GetProperty("Sha256").GetString() ?? "";
                                ValidateRelativeUpdatePath(relative);
                                var entry = archive.GetEntry(relative.Replace('\\', '/'));
                                if (entry == null) throw new InvalidDataException($"В delta-архиве отсутствует файл {relative}.");
                                await using var entryStream = entry.Open();
                                string actualHash = Convert.ToHexString(await SHA256.HashDataAsync(entryStream));
                                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException($"Не совпала контрольная сумма файла {relative}.");
                            }
                            isDelta = true;
                        }
                      }
                      catch
                      {
                          // Повреждённая или недоступная delta не блокирует обновление: ниже скачается полный пакет.
                          isDelta = false;
                          filesToDelete.Clear();
                      }
                    }

                    if (!isDelta)
                    {
                        if (!IsTrustedReleaseUrl(manifest.PackageDownloadUrl))
                            return (false, "Ссылка на полный пакет обновления не прошла проверку безопасности.");
                        zipPath = Path.Combine(downloadFolder, Path.GetFileName(manifest.PackageFileName));
                        await DownloadFileWithProgressAsync(manifest.PackageDownloadUrl, zipPath, progress, "Скачиваем полный пакет программы…");
                    }
                }
                else
                {
                    zipPath = Path.Combine(updatesFolder, Path.GetFileName(manifest.PackageFileName));
                    if (!File.Exists(zipPath))
                        return (false, $"Архив обновления не найден:\\n{zipPath}");
                }
            }
            catch (Exception ex)
            {
                try { if (File.Exists(Path.Combine(downloadFolder, "ExpertNormCAD_Delta.zip"))) File.Delete(Path.Combine(downloadFolder, "ExpertNormCAD_Delta.zip")); } catch { }
                return (false, $"Не удалось загрузить или проверить обновление: {ex.Message}");
            }

            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string exePath = Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(appDir, "ExpertNormCAD.exe");

            string stagingDir = Path.Combine(Path.GetTempPath(), $"ExpertNormCAD_Stage_{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDir);

            try
            {
                progress?.Report(new UpdateProgress("Распаковываем и проверяем пакет…", 0, null));
                await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true));
                progress?.Report(new UpdateProgress("Пакет подготовлен. Готовим установку…", 1, 1));

                // Полный пакет обязан содержать EXE; delta накладывается на существующую установку.
                if (!isDelta && !File.Exists(Path.Combine(stagingDir, "ExpertNormCAD.exe")))
                    throw new InvalidDataException("В полном архиве отсутствует ExpertNormCAD.exe в корне пакета.");
                if (isDelta && !File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ExpertNormCAD.exe")))
                    throw new InvalidDataException("В установленной папке отсутствует ExpertNormCAD.exe для применения delta.");
            }
            catch (Exception ex)
            {
                try { Directory.Delete(stagingDir, true); } catch { }
                return (false, $"Пакет обновления повреждён или имеет неверную структуру: {ex.Message}");
            }

            string batPath = Path.Combine(Path.GetTempPath(), $"apply_enc_update_{Guid.NewGuid():N}.bat");
            string rollbackRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD", "Rollback");
            Directory.CreateDirectory(rollbackRoot);
            string backupId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
            string backupDir = Path.Combine(rollbackRoot, backupId);
            File.WriteAllText(Path.Combine(rollbackRoot, backupId + ".json"), JsonSerializer.Serialize(new RollbackPointInfo
            {
                Id = backupId,
                Version = GetCurrentAppVersion().ToString(3),
                CreatedUtc = DateTimeOffset.UtcNow,
                ApplicationDirectory = appDir
            }, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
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
            sb.AppendLine($"robocopy \"{appDir}\" \"{backupDir}\" /MIR /R:1 /W:1 /COPY:DAT /DCOPY:DAT /XF \"app_settings.json\" /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto backupfailed");
            sb.AppendLine($"robocopy \"{stagingDir}\" \"{appDir}\" /E /R:5 /W:2 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto copyfailed");
            sb.AppendLine($"if not exist \"{exePath}\" goto copyfailed");
            foreach (string relative in filesToDelete)
            {
                string target = Path.Combine(appDir, relative);
                sb.AppendLine($"if exist \"{target}\" del /F /Q \"{target}\"");
            }
            sb.AppendLine("echo Update completed successfully >> %LOG%");
            sb.AppendLine($"echo Previous application backup retained at {backupDir} >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine("goto updatefinished");
            sb.AppendLine(":backupfailed");
            sb.AppendLine("echo Backup failed. Application files were not changed. >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{backupDir}\"");
            sb.AppendLine($"del /F /Q \"{Path.Combine(rollbackRoot, backupId + ".json")}\"");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" notepad.exe \"{logPath}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 1");
            sb.AppendLine(":copyfailed");
            sb.AppendLine("echo Update failed. Restoring previous application files... >> %LOG%");
            sb.AppendLine($"robocopy \"{backupDir}\" \"{appDir}\" /MIR /R:3 /W:2 /COPY:DAT /DCOPY:DAT /XF \"app_settings.json\" /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" notepad.exe \"{logPath}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine(":updatefinished");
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

        public sealed class RollbackPointInfo
        {
            public string Id { get; set; } = string.Empty;
            public string Version { get; set; } = string.Empty;
            public DateTimeOffset CreatedUtc { get; set; }
            public string ApplicationDirectory { get; set; } = string.Empty;
            public string BackupDirectory { get; set; } = string.Empty;
            public bool IsLegacyTempBackup { get; set; }
        }

        public static IReadOnlyList<RollbackPointInfo> GetRollbackPoints()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD", "Rollback");
            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            var points = new List<RollbackPointInfo>();
            if (Directory.Exists(root))
            {
                foreach (string metadataPath in Directory.GetFiles(root, "*.json"))
                {
                    try
                    {
                        var point = JsonSerializer.Deserialize<RollbackPointInfo>(File.ReadAllText(metadataPath));
                        if (point == null || string.IsNullOrWhiteSpace(point.Id)) continue;
                        string backup = Path.Combine(root, point.Id);
                        if (!File.Exists(Path.Combine(backup, "ExpertNormCAD.exe"))) continue;
                        point.BackupDirectory = backup;
                        if (string.Equals(Path.GetFullPath(point.ApplicationDirectory).TrimEnd('\\', '/'), appDir, StringComparison.OrdinalIgnoreCase))
                            points.Add(point);
                    }
                    catch { }
                }
            }

            // Совместимость с предыдущим установщиком: он уже сохранял копию в TEMP,
            // но не создавал метаданные для пользовательского отката.
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            string legacyLogPath = Path.Combine(tempRoot, "ExpertNormCAD_Update.log");
            string legacyLog = File.Exists(legacyLogPath) ? File.ReadAllText(legacyLogPath) : string.Empty;
            foreach (string legacyDir in Directory.GetDirectories(tempRoot, "ExpertNormCAD_Backup_*"))
            {
                string legacyExe = Path.Combine(legacyDir, "ExpertNormCAD.exe");
                if (!File.Exists(legacyExe) || !legacyLog.Contains(legacyDir, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(legacyExe);
                    string version = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion ?? "Предыдущая сборка";
                    points.Add(new RollbackPointInfo
                    {
                        Id = "legacy-" + Path.GetFileName(legacyDir),
                        Version = version,
                        CreatedUtc = Directory.GetCreationTimeUtc(legacyDir),
                        ApplicationDirectory = appDir,
                        BackupDirectory = legacyDir,
                        IsLegacyTempBackup = true
                    });
                }
                catch { }
            }
            return points.OrderByDescending(x => x.CreatedUtc).ToArray();
        }

        public static Task<(bool Ok, string Message)> RollbackAndRestartAsync(RollbackPointInfo point)
        {
            if (point == null) return Task.FromResult((false, "Не выбрана резервная копия."));
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD", "Rollback");
            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string backupDir = Path.GetFullPath(point.BackupDirectory);
            if (point.IsLegacyTempBackup)
            {
                string tempRoot = Path.GetFullPath(Path.GetTempPath()) + Path.DirectorySeparatorChar;
                if (!backupDir.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(backupDir).StartsWith("ExpertNormCAD_Backup_", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult((false, "Старая резервная копия находится вне разрешённой временной папки."));
            }
            else
            {
                string expectedRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
                if (!backupDir.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(Path.Combine(root, point.Id + ".json")))
                    return Task.FromResult((false, "Резервная копия отсутствует или повреждена."));
            }
            if (!File.Exists(Path.Combine(backupDir, "ExpertNormCAD.exe")))
                return Task.FromResult((false, "В резервной копии отсутствует ExpertNormCAD.exe."));
            if (!string.Equals(Path.GetFullPath(point.ApplicationDirectory).TrimEnd('\\', '/'), appDir, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult((false, "Эта резервная копия создана для другой папки установки ExpertNormCAD."));
            string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(appDir, "ExpertNormCAD.exe");
            string beforeDir = Path.Combine(root, "before-rollback-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            string scriptPath = Path.Combine(Path.GetTempPath(), "rollback_enc_" + Guid.NewGuid().ToString("N") + ".bat");
            string logPath = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Rollback.log");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 > nul");
            sb.AppendLine($"set \"LOG={logPath}\"");
            sb.AppendLine("echo ExpertNormCAD rollback started > %LOG%");
            sb.AppendLine(":waitloop");
            sb.AppendLine($"tasklist /FI \"PID eq {Environment.ProcessId}\" 2>NUL | find /I /N \"{Environment.ProcessId}\">NUL");
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"0\" (");
            sb.AppendLine("  timeout /t 1 /nobreak > nul");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine($"robocopy \"{appDir}\" \"{beforeDir}\" /MIR /R:2 /W:2 /COPY:DAT /DCOPY:DAT /XF \"app_settings.json\" /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto rollbackfailed");
            sb.AppendLine($"robocopy \"{backupDir}\" \"{appDir}\" /MIR /R:3 /W:2 /COPY:DAT /DCOPY:DAT /XF \"app_settings.json\" /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine("if %ERRORLEVEL% GEQ 8 goto rollbackfailed");
            sb.AppendLine($"if not exist \"{exePath}\" goto rollbackfailed");
            sb.AppendLine("echo Rollback completed >> %LOG%");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":rollbackfailed");
            sb.AppendLine("echo Rollback failed. Previous files are preserved in the backup directory. >> %LOG%");
            sb.AppendLine($"robocopy \"{beforeDir}\" \"{appDir}\" /MIR /R:3 /W:2 /COPY:DAT /DCOPY:DAT /XF \"app_settings.json\" /NFL /NDL /NJH /NJS /NP >> %LOG%");
            sb.AppendLine($"start \"\" notepad.exe \"{logPath}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"") { CreateNoWindow = true, UseShellExecute = false });
            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
            return Task.FromResult((true, $"Откат к версии {point.Version} подготовлен. Программа закроется, восстановит файлы и запустится снова."));
        }
    }
}