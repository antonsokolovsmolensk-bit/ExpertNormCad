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
                string deltaDownloadUrl = string.Empty;
                string deltaManifestDownloadUrl = string.Empty;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                        string assetUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                            ? urlEl.GetString() ?? string.Empty : string.Empty;
                        if (string.Equals(name, packageName, StringComparison.OrdinalIgnoreCase)) downloadUrl = assetUrl;
                        else if (string.Equals(name, "ExpertNormCAD_Delta.zip", StringComparison.OrdinalIgnoreCase)) deltaDownloadUrl = assetUrl;
                        else if (string.Equals(name, "ExpertNormCAD_Delta.json", StringComparison.OrdinalIgnoreCase)) deltaManifestDownloadUrl = assetUrl;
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
                    ReleasePageUrl = root.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? string.Empty : string.Empty,
                    DeltaDownloadUrl = deltaDownloadUrl,
                    DeltaManifestDownloadUrl = deltaManifestDownloadUrl
                };

                Version current = GetCurrentAppVersion();
                if (CompareReleaseVersions(remoteVersion, current) > 0)
                    return (true, manifest, $"На GitHub доступна версия {remoteVersion} (установлена {current}).");

                return (false, manifest, $"На GitHub опубликована версия {remoteVersion}; установлена актуальная версия {current}.");
            }
            catch (Exception ex)
            {
                return (false, null, $"Не удалось проверить GitHub Releases: {ex.Message}");
            }
        }


        /// <summary>
        /// Скачивает ZIP контрольной сборки в явно выбранную пользователем папку.
        /// Не устанавливает файлы в текущий каталог приложения.
        /// </summary>
        public static async Task<(bool Ok, string FilePath, string Message)> DownloadControlBuildZipAsync(
            string targetFolder,
            AppUpdateManifest manifest,
            IProgress<UpdateProgress>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(targetFolder))
                return (false, string.Empty, "Не задана папка для сохранения контрольной сборки.");

            if (!Uri.TryCreate(manifest.PackageDownloadUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                !uri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                return (false, string.Empty, "Ссылка на контрольную сборку не прошла проверку безопасности.");

            try
            {
                Directory.CreateDirectory(targetFolder);
                string safeName = Path.GetFileName(manifest.PackageFileName);
                if (string.IsNullOrWhiteSpace(safeName) || !safeName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    return (false, string.Empty, "Некорректное имя ZIP-файла контрольной сборки.");

                string destination = Path.Combine(targetFolder, safeName);
                progress?.Report(new UpdateProgress("Скачиваем ZIP контрольной сборки…", 0, null));
                await DownloadFileWithProgressAsync(manifest.PackageDownloadUrl, destination, progress,
                    "Скачиваем ZIP контрольной сборки…");

                using (var archive = ZipFile.OpenRead(destination))
                {
                    if (archive.GetEntry("ExpertNormCAD.exe") == null)
                        throw new InvalidDataException("В архиве отсутствует ExpertNormCAD.exe в корне ZIP.");
                    if (archive.GetEntry("ScanMergeCAD/ScanMergeCAD.exe") == null)
                        throw new InvalidDataException("В архиве отсутствует ScanMergeCAD/ScanMergeCAD.exe. Это не полный интегрированный пакет.");
                    if (archive.GetEntry("control-build.json") == null)
                        throw new InvalidDataException("В архиве отсутствует control-build.json с идентификатором контрольной сборки.");
                }

                return (true, destination,
                    $"Контрольная сборка сохранена:\n{destination}\n\nТекущая установленная программа не изменялась.");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"Не удалось скачать или проверить ZIP контрольной сборки: {ex.Message}");
            }
        }

        /// <summary>
        /// Ищет последнюю контрольную сборку (GitHub prerelease с тегом control-*).
        /// Этот канал не использует Releases/latest и не затрагивает официальный обновлятор.
        /// </summary>
        public static async Task<(bool HasUpdate, AppUpdateManifest? Manifest, string StatusMessage)> CheckForLatestControlBuildAsync()
        {
            const string releasesApi =
                "https://api.github.com/repos/antonsokolovsmolensk-bit/ExpertNormCad/releases?per_page=100";
            try
            {
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(25));
                using var response = await Http.GetAsync(releasesApi, timeout.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync();
                using var doc = await JsonDocument.ParseAsync(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return (false, null, "GitHub вернул некорректный список контрольных сборок.");

                JsonElement selected = default;
                string selectedTag = string.Empty;
                string selectedUrl = string.Empty;
                string selectedPackageName = string.Empty;
                string selectedMetadataUrl = string.Empty;
                string selectedNotes = string.Empty;
                string selectedPublishedAt = string.Empty;
                DateTimeOffset selectedPublishedUtc = DateTimeOffset.MinValue;
                long selectedBuildNumber = -1;

                foreach (var release in doc.RootElement.EnumerateArray())
                {
                    bool isDraft = release.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
                    bool prerelease = release.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
                    string tag = release.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
                    if (isDraft || !prerelease || !tag.StartsWith("control-", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string publishedAt = release.TryGetProperty("published_at", out var publishedEl)
                        ? publishedEl.GetString() ?? string.Empty : string.Empty;
                    if (!DateTimeOffset.TryParse(publishedAt, out var publishedUtc))
                    {
                        string createdAt = release.TryGetProperty("created_at", out var createdEl)
                            ? createdEl.GetString() ?? string.Empty : string.Empty;
                        if (!DateTimeOffset.TryParse(createdAt, out publishedUtc))
                            continue;
                    }
                    publishedUtc = publishedUtc.ToUniversalTime();

                    long buildNumber = -1;
                    if (!long.TryParse(tag.Substring("control-".Length), out buildNumber))
                        buildNumber = -1;

                    string packageUrl = string.Empty;
                    string packageName = string.Empty;
                    string timestampedPackageUrl = string.Empty;
                    string timestampedPackageName = string.Empty;
                    string legacyPackageUrl = string.Empty;
                    string metadataUrl = string.Empty;
                    if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                            string assetUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                                ? urlEl.GetString() ?? string.Empty : string.Empty;
                            if (string.Equals(assetName, "control-build.json", StringComparison.OrdinalIgnoreCase))
                                metadataUrl = assetUrl;

                            bool isTimestampedZip = assetName.StartsWith("ExpertNormCAD-Control-", StringComparison.OrdinalIgnoreCase)
                                && assetName.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase);
                            bool isLegacyZip = string.Equals(assetName, "ExpertNormCAD-Standard-win-x64.zip", StringComparison.OrdinalIgnoreCase);
                            if (isTimestampedZip)
                            {
                                timestampedPackageName = assetName;
                                timestampedPackageUrl = assetUrl;
                            }
                            else if (isLegacyZip)
                            {
                                legacyPackageUrl = assetUrl;
                            }
                        }
                    }

                    // Новая версия предпочитает ZIP с датой/временем; старый ZIP оставлен
                    // только для совместимости с обновляторами предыдущих выпусков.
                    if (!string.IsNullOrWhiteSpace(timestampedPackageUrl))
                    {
                        packageName = timestampedPackageName;
                        packageUrl = timestampedPackageUrl;
                    }
                    else
                    {
                        packageName = "ExpertNormCAD-Standard-win-x64.zip";
                        packageUrl = legacyPackageUrl;
                    }

                    if (string.IsNullOrWhiteSpace(packageUrl) ||
                        !Uri.TryCreate(packageUrl, UriKind.Absolute, out var assetUri) ||
                        assetUri.Scheme != Uri.UriSchemeHttps ||
                        !assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                        !assetUri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Сравниваем время публикации релиза, а не внутренний GitHub run_id.
                    if (publishedUtc > selectedPublishedUtc)
                    {
                        selected = release.Clone();
                        selectedPublishedUtc = publishedUtc;
                        selectedPublishedAt = publishedAt;
                        selectedBuildNumber = buildNumber;
                        selectedTag = tag;
                        selectedUrl = packageUrl;
                        selectedPackageName = packageName;
                        selectedMetadataUrl = metadataUrl;
                        selectedNotes = release.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
                    }
                }

                if (selectedPublishedUtc == DateTimeOffset.MinValue)
                    return (false, null, "Свежая контрольная сборка пока не опубликована. Дождитесь успешного завершения контрольной сборки.");

                long installedBuildNumber = -1;
                DateTimeOffset installedTimestampUtc = DateTimeOffset.MinValue;
                DateTimeOffset selectedBuildTimestampUtc = DateTimeOffset.MinValue;
                try
                {
                    if (Uri.TryCreate(selectedMetadataUrl, UriKind.Absolute, out var metadataUri) &&
                        metadataUri.Scheme == Uri.UriSchemeHttps &&
                        metadataUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                        metadataUri.AbsoluteUri.StartsWith(GitHubReleaseAssetPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string metadataJson = await Http.GetStringAsync(metadataUri);
                        using var metadata = JsonDocument.Parse(metadataJson);
                        var metadataRoot = metadata.RootElement;
                        if (metadataRoot.TryGetProperty("BuildTimestampUtc", out var buildTimeEl))
                            DateTimeOffset.TryParse(buildTimeEl.GetString(), out selectedBuildTimestampUtc);
                        if (selectedBuildTimestampUtc == DateTimeOffset.MinValue && metadataRoot.TryGetProperty("BuiltAt", out var builtAtEl))
                            DateTimeOffset.TryParse(builtAtEl.GetString(), out selectedBuildTimestampUtc);
                    }
                }
                catch { /* Для старых релизов используем номер сборки как резервный идентификатор. */ }
                string markerPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "control-build.json");
                try
                {
                    if (File.Exists(markerPath))
                    {
                        using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(markerPath));
                        var root = marker.RootElement;
                        string channel = root.TryGetProperty("Channel", out var channelEl) ? channelEl.GetString() ?? string.Empty : string.Empty;
                        if (channel.Equals("control", StringComparison.OrdinalIgnoreCase))
                        {
                            if (root.TryGetProperty("BuildNumber", out var numberEl))
                                numberEl.TryGetInt64(out installedBuildNumber);
                            if (root.TryGetProperty("BuildTimestampUtc", out var timestampEl))
                                DateTimeOffset.TryParse(timestampEl.GetString(), out installedTimestampUtc);
                        }
                    }
                }
                catch { /* Отсутствующий/старый маркер не мешает первому обновлению контрольной сборки. */ }

                string readableTime = selectedPublishedUtc.ToString("dd.MM.yyyy HH:mm:ss 'UTC'");
                var manifest = new AppUpdateManifest
                {
                    Version = selectedTag,
                    ReleaseDate = selectedPublishedUtc.ToString("dd.MM.yyyy HH:mm:ss 'UTC'"),
                    Notes = string.IsNullOrWhiteSpace(selectedNotes)
                        ? "Контрольная сборка ExpertNormCAD + ScanMergeCAD."
                        : selectedNotes,
                    PackageFileName = string.IsNullOrWhiteSpace(selectedPackageName)
                        ? $"ExpertNormCAD-Control-{selectedPublishedUtc:yyyy-MM-dd_HH-mm-ss}Z-win-x64.zip"
                        : selectedPackageName,
                    PackageDownloadUrl = selectedUrl,
                    ReleasePageUrl = selected.TryGetProperty("html_url", out var pageEl) ? pageEl.GetString() ?? string.Empty : string.Empty
                };

                bool alreadyInstalled = selectedBuildTimestampUtc != DateTimeOffset.MinValue && installedTimestampUtc != DateTimeOffset.MinValue
                    ? installedTimestampUtc >= selectedBuildTimestampUtc
                    : installedBuildNumber >= 0 && selectedBuildNumber >= 0 && installedBuildNumber >= selectedBuildNumber;

                if (alreadyInstalled)
                    return (false, manifest, $"Установлена контрольная сборка от {readableTime}.");

                return (true, manifest,
                    $"Доступна контрольная сборка от {readableTime}. В архив входят ExpertNormCAD и ScanMergeCAD; установленная программа не изменяется.");
            }
            catch (Exception ex)
            {
                return (false, null, $"Не удалось проверить контрольные сборки GitHub: {ex.Message}");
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
            sb.AppendLine($"robocopy \"{appDir}\" \"{backupDir}\" /MIR /R:1 /W:1 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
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
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"rmdir /S /Q \"{backupDir}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 0");
            sb.AppendLine("goto updatefinished");
            sb.AppendLine(":backupfailed");
            sb.AppendLine("echo Backup failed. Application files were not changed. >> %LOG%");
            sb.AppendLine($"rmdir /S /Q \"{backupDir}\"");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" notepad.exe \"{logPath}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");
            sb.AppendLine("exit /b 1");
            sb.AppendLine(":copyfailed");
            sb.AppendLine("echo Update failed. Restoring previous application files... >> %LOG%");
            sb.AppendLine($"robocopy \"{backupDir}\" \"{appDir}\" /E /R:3 /W:2 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP >> %LOG%");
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
    }
}