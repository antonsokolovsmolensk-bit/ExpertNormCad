using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Core;

/// <summary>
/// Downloads the pinned, CPU-only photogrammetry tools from their official release pages,
/// verifies the published-in-project SHA-256 values, and configures the application.
/// The original ZIP contents, including upstream license notices, are preserved.
/// </summary>
public static class PhotogrammetryRuntimeInstaller
{
    private const string ColmapUrl = "https://github.com/colmap/colmap/releases/download/4.1.1/colmap-x64-windows-nocuda.zip";
    private const string ColmapSha256 = "faf1247d2ec90933aa8bd003709790abf0211cdc132cceec4c831718f2e0895a";
    private const string OpenMvsUrl = "https://github.com/cdcseacave/openMVS/releases/download/v2.4.0/OpenMVS_Windows_x64.zip";
    private const string OpenMvsSha256 = "0c31660c15c9ebc4c106873cf67564d9570d404aef7a6403451da1b6178b2167";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public sealed record InstallResult(string ColmapExecutable, string OpenMvsBinDirectory, string InstallRoot);

    public static async Task<InstallResult> InstallAsync(IProgress<string>? progress, CancellationToken token)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "Tools", "Photogrammetry");
        Directory.CreateDirectory(root);

        progress?.Report("Проверяю COLMAP 4.1.1 CPU…");
        string colmapDir = await EnsureArchiveAsync(root, "COLMAP_4.1.1_CPU",
            ColmapUrl, ColmapSha256, "colmap", token, progress);
        string colmapBat = Directory.GetFiles(colmapDir, "COLMAP.bat", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("В архиве COLMAP не найден COLMAP.bat.");
        string colmapExe = Directory.GetFiles(colmapDir, "colmap.exe", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("В архиве COLMAP не найден colmap.exe.");
        await SmokeTestAsync(colmapBat, true, token);

        progress?.Report("Проверяю OpenMVS 2.4.0 CPU…");
        string openMvsDir = await EnsureArchiveAsync(root, "OpenMVS_2.4.0_CPU",
            OpenMvsUrl, OpenMvsSha256, "openmvs", token, progress);
        string interfaceExe = Directory.GetFiles(openMvsDir, "InterfaceCOLMAP.exe", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("В архиве OpenMVS не найден InterfaceCOLMAP.exe.");
        string densifyExe = Directory.GetFiles(openMvsDir, "DensifyPointCloud.exe", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException("В архиве OpenMVS не найден DensifyPointCloud.exe.");
        string bin = Path.GetDirectoryName(interfaceExe)!;
        if (!string.Equals(bin, Path.GetDirectoryName(densifyExe), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CLI-файлы OpenMVS находятся в разных папках.");
        await SmokeTestAsync(interfaceExe, false, token);
        await SmokeTestAsync(densifyExe, false, token);

        AppSettingsManager.Current.PhotogrammetryExePath = colmapBat;
        AppSettingsManager.Current.OpenMvsBinDirectory = bin;
        AppSettingsManager.Save();
        var persisted = AppSettingsManager.Load();
        if (!string.Equals(persisted.PhotogrammetryExePath, colmapBat, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(persisted.OpenMvsBinDirectory, bin, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Движки установлены, но ExpertNormCAD не смог сохранить их пути в app_settings.json. " +
                "Проверьте право записи в папку приложения. Установленные файлы сохранены и повторно загружать их не потребуется.");
        progress?.Report("COLMAP и OpenMVS проверены. Пути сохранены и повторно прочитаны из настроек ExpertNormCAD.");
        return new InstallResult(colmapBat, bin, root);
    }

    private static async Task<string> EnsureArchiveAsync(string root, string folderName, string url,
        string expectedSha256, string kind, CancellationToken token, IProgress<string>? progress)
    {
        string destination = Path.Combine(root, folderName);
        if (Directory.Exists(destination) && HasRequiredRuntime(destination, kind))
            return destination;

        if (Directory.Exists(destination))
            throw new IOException("Найдена неполная папка движка: " + destination +
                ". Она сохранена без изменений; переименуйте её перед повторной установкой.");

        string archive = Path.Combine(root, folderName + ".zip.download");
        string staging = Path.Combine(root, folderName + ".staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            progress?.Report("Загружаю официальный архив " + folderName + "…");
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] buffer = new byte[1024 * 1024];
                long received = 0;
                while (true)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    if (total.HasValue && total.Value > 0)
                        progress?.Report($"Загружено {folderName}: {received / 1048576d:N0} / {total.Value / 1048576d:N0} МБ");
                    else
                        progress?.Report($"Загружено {folderName}: {received / 1048576d:N0} МБ");
                }
            }

            await using (var stream = File.OpenRead(archive))
            {
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 архива {folderName} не совпал. Ожидался {expectedSha256}, получен {actual}. Архив не установлен.");
            }

            progress?.Report("Распаковываю и проверяю " + folderName + "…");
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(archive, staging, overwriteFiles: false);
            if (!HasRequiredRuntime(staging, kind))
                throw new InvalidDataException("Архив " + folderName + " не содержит обязательные исполняемые файлы.");
            Directory.Move(staging, destination);
            return destination;
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    private static bool HasRequiredRuntime(string root, string kind)
    {
        if (!Directory.Exists(root)) return false;
        if (kind == "colmap")
            return Directory.GetFiles(root, "COLMAP.bat", SearchOption.AllDirectories).Length > 0 &&
                   Directory.GetFiles(root, "colmap.exe", SearchOption.AllDirectories).Length > 0;
        string? interfaceExe = Directory.GetFiles(root, "InterfaceCOLMAP.exe", SearchOption.AllDirectories).FirstOrDefault();
        string? densifyExe = Directory.GetFiles(root, "DensifyPointCloud.exe", SearchOption.AllDirectories).FirstOrDefault();
        return interfaceExe != null && densifyExe != null &&
               string.Equals(Path.GetDirectoryName(interfaceExe), Path.GetDirectoryName(densifyExe),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static async Task SmokeTestAsync(string executable, bool batch, CancellationToken token)
    {
        var psi = new ProcessStartInfo
        {
            FileName = batch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (batch)
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("\"" + executable + "\" -h");
        }
        else
        {
            psi.ArgumentList.Add("--help");
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить проверку " + Path.GetFileName(executable));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            _ = await stdout;
            _ = await stderr;
            if (process.ExitCode != 0 && process.ExitCode != 1)
                throw new InvalidOperationException($"{Path.GetFileName(executable)} не прошёл запуск (код {process.ExitCode}).");
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            throw;
        }
    }
}
