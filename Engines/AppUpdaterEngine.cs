using ExpertNormCAD.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
    }

    /// <summary>
    /// Проверка и установка обновлений из папки version.json (локальная, сетевая или облако).
    /// Базы данных, индексы и настройки не затрагиваются: обновляется только папка программы.
    /// </summary>
    public static class AppUpdaterEngine
    {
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

        public static async Task<(bool Ok, string Message)> InstallUpdateAndRestartAsync(
            string updatesFolder,
            AppUpdateManifest manifest)
        {
            string zipPath = Path.Combine(updatesFolder, manifest.PackageFileName);
            if (!File.Exists(zipPath))
                return (false, $"Архив обновления не найден:\n{zipPath}");

            string appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string exePath = Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(appDir, "ExpertNormCAD.exe");

            string stagingDir = Path.Combine(Path.GetTempPath(), $"ExpertNormCAD_Stage_{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDir);

            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true));

            string batPath = Path.Combine(Path.GetTempPath(), $"apply_enc_update_{Guid.NewGuid():N}.bat");
            int pid = Environment.ProcessId;

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 > nul");
            sb.AppendLine(":waitloop");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>NUL | find /I /N \"{pid}\">NUL");
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"0\" (");
            sb.AppendLine("  timeout /t 1 /nobreak > nul");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine($"xcopy /E /Y /I /Q \"{stagingDir}\\*\" \"{appDir}\\\" > nul");
            sb.AppendLine($"rmdir /S /Q \"{stagingDir}\"");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine("del \"%~f0\"");

            File.WriteAllText(batPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{batPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });

            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
            return (true, "Обновление запущено, программа перезапускается...");
        }
    }
}
