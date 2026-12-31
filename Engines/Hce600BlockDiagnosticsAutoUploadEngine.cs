using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Best-effort background uploader for small, block-scoped HCE600 diagnostics.
/// It deliberately never copies SQLite databases, point clouds, meshes or source photos.
/// </summary>
public static class Hce600BlockDiagnosticsAutoUploadEngine
{
    private const long TotalBudgetBytes = 16L * 1024 * 1024;
    private const long PerFileLimitBytes = 4L * 1024 * 1024;
    private static readonly SemaphoreSlim UploadGate = new(1, 1);
    private static int _missingTokenLogged;

    private static readonly HashSet<string> WorkspaceReportNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HCE600_POSE_PRIORS_REPORT.csv",
        "HCE600_GEOREFERENCING_REPORT.csv",
        "HCE600_GEOREFERENCING_REPORT_REPAIR.csv",
        "HCE600_CAMERA_ACCURACY_RECHECK.csv",
        "HCE600_SPARSE_MODEL_QA.json",
        "HCE600_GEOREFERENCED_BLOCK_QA.json"
    };

    /// <summary>Whitelist for workspace artifacts; tests can assert that heavy/source files are excluded.</summary>
    public static bool IsWorkspaceArtifactAllowed(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or "..")) return false;
        string extension = Path.GetExtension(normalized);
        if (extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
            return !parts.Any(p => p.Equals("images", StringComparison.OrdinalIgnoreCase));
        if (parts.Length == 1 && WorkspaceReportNames.Contains(Path.GetFileName(normalized)))
            return true;
        return parts.Length == 2 &&
            parts[0].Equals("images", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(normalized).Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only small text reports from the per-block filter report directory are eligible.</summary>
    public static bool IsFilterReportArtifactAllowed(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Split('/').Any(p => p is "." or "..")) return false;
        return new[] { ".csv", ".json", ".txt" }.Contains(Path.GetExtension(normalized),
            StringComparer.OrdinalIgnoreCase);
    }

    public static void Enqueue(
        string outputRoot,
        string workspace,
        string filterReportRoot,
        string resultsRoot,
        string blockId,
        string blockKey,
        int blockNumber,
        int frameCount,
        string status,
        string message,
        IProgress<string>? progress,
        DateTime blockStartedUtc)
    {
        if (!AppSettingsManager.Current.Hce600AutoUploadDiagnostics) return;

        // The entire collection, ZIP creation and HTTP upload runs away from the reconstruction thread.
        _ = Task.Run(async () =>
        {
            await UploadGate.WaitAsync().ConfigureAwait(false);
            string? zipPath = null;
            try
            {
                string? token = Hce600DiagnosticsTokenStore.TryRead();
                if (string.IsNullOrWhiteSpace(token))
                {
                    if (Interlocked.Exchange(ref _missingTokenLogged, 1) == 0)
                        SessionBlackBoxLogger.LogWarning("HCE600 / автодиагностика",
                            "Автоотправка пропущена: GitHub token не настроен в защищённом хранилище Windows DPAPI.");
                    return;
                }

                zipPath = CreateBlockPackage(outputRoot, workspace, filterReportRoot, resultsRoot,
                    blockId, blockKey, blockNumber, frameCount, status, message, blockStartedUtc);
                string link = await GitHubDiagnosticsEngine.UploadAsync(zipPath, token, CancellationToken.None)
                    .ConfigureAwait(false);
                string uploadPath = link.Contains("/tree/main/", StringComparison.OrdinalIgnoreCase)
                    ? link[(link.IndexOf("/tree/main/", StringComparison.OrdinalIgnoreCase) + "/tree/main/".Length)..]
                    : link;
                string line = "📡 Диагностика блока отправлена в ExpertNormCAD-Diagnostics: " + uploadPath;
                SessionBlackBoxLogger.Log("HCE600 / автодиагностика", line,
                    new Dictionary<string, string>
                    {
                        ["BlockKey"] = blockKey,
                        ["BlockNumber"] = blockNumber.ToString(CultureInfo.InvariantCulture),
                        ["Status"] = status
                    });
                progress?.Report(line);
            }
            catch (Exception ex)
            {
                // Network, token and GitHub failures must never affect the reconstruction queue.
                SessionBlackBoxLogger.LogWarning("HCE600 / автодиагностика",
                    "Фоновая отправка диагностического пакета не выполнена; расчёт не затронут: " +
                    ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(zipPath))
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                }
                UploadGate.Release();
            }
        });
    }

    private static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = Regex.Replace(text, @"(?i)(authorization\\s*[:=]\\s*(?:bearer|token)\\s+)[^\\s,;]+", "$1[REDACTED]");
        text = Regex.Replace(text, @"(?i)(password|passwd|secret|api[_-]?key|access[_-]?token)(\\s*[:=]\\s*)[^\\s,;]+", "$1$2[REDACTED]");
        text = Regex.Replace(text, @"gh[pousr]_[A-Za-z0-9_]{20,}", "[REDACTED_GITHUB_TOKEN]");
        text = Regex.Replace(text, @"github_pat_[A-Za-z0-9_]{20,}", "[REDACTED_GITHUB_TOKEN]");
        return text;
    }

    private static string CreateBlockPackage(
        string outputRoot,
        string workspace,
        string filterReportRoot,
        string resultsRoot,
        string blockId,
        string blockKey,
        int blockNumber,
        int frameCount,
        string status,
        string message,
        DateTime blockStartedUtc)
    {
        string work = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_HCE600_BlockDiag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            long copiedBytes = 0;
            var included = new List<string>();
            var skipped = new List<string>();

            void CopyFresh(string source, string relativeTarget)
            {
                if (!File.Exists(source)) return;
                try
                {
                    var info = new FileInfo(source);
                    if (info.LastWriteTimeUtc < blockStartedUtc.AddSeconds(-3))
                    {
                        skipped.Add(relativeTarget + ": not modified during this block run");
                        return;
                    }
                    if (info.Length > PerFileLimitBytes)
                    {
                        skipped.Add(relativeTarget + ": per-file 4 MiB limit");
                        return;
                    }
                    if (copiedBytes + info.Length > TotalBudgetBytes)
                    {
                        skipped.Add(relativeTarget + ": 16 MiB package budget");
                        return;
                    }
                    string destination = Path.Combine(work, relativeTarget.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    string content = File.ReadAllText(source, Encoding.UTF8);
                    content = SanitizeText(content);
                    File.WriteAllText(destination, content, new UTF8Encoding(false));
                    copiedBytes += info.Length;
                    included.Add(relativeTarget + " (" + info.Length.ToString(CultureInfo.InvariantCulture) + " bytes)");
                }
                catch (Exception ex) { skipped.Add(relativeTarget + ": " + ex.GetType().Name); }
            }

            if (Directory.Exists(workspace))
            {
                foreach (string file in Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string relative = Path.GetRelativePath(workspace, file);
                    if (IsWorkspaceArtifactAllowed(relative))
                        CopyFresh(file, "block/" + relative.Replace('\\', '/'));
                }
            }

            if (Directory.Exists(filterReportRoot))
            {
                foreach (string file in Directory.EnumerateFiles(filterReportRoot, "*", SearchOption.AllDirectories)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string relative = Path.GetRelativePath(filterReportRoot, file);
                    if (IsFilterReportArtifactAllowed(relative))
                        CopyFresh(file, "frame-filter/" + relative.Replace('\\', '/'));
                }
            }

            // Only the JSON QA sidecars are copied; their adjacent WORKING/OVERVIEW PLYs are excluded.
            CopyFresh(Path.Combine(resultsRoot, "WORKING", $"pooled_block_{blockNumber:D4}_WORKING.json"),
                "quality/WORKING.json");
            CopyFresh(Path.Combine(resultsRoot, "OVERVIEW", $"block_{blockNumber:D4}_OVERVIEW.json"),
                "quality/OVERVIEW.json");

            using var process = Process.GetCurrentProcess();
            double availableRamGb = ComputerPerformanceMonitor.GetAvailableMemoryGb();
            string driveRoot = Path.GetPathRoot(Path.GetFullPath(outputRoot)) ?? string.Empty;
            string freeDisk = "n/a";
            try
            {
                var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady &&
                    string.Equals(d.Name, driveRoot, StringComparison.OrdinalIgnoreCase));
                if (drive != null) freeDisk = (drive.AvailableFreeSpace / 1073741824.0).ToString("F2", CultureInfo.InvariantCulture);
            }
            catch { }

            var metrics = new
            {
                capturedUtc = DateTime.UtcNow,
                operatingSystem = Environment.OSVersion.ToString(),
                framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                logicalProcessors = Environment.ProcessorCount,
                availableRamGb = double.IsFinite(availableRamGb) ? availableRamGb : (double?)null,
                processWorkingSetMb = process.WorkingSet64 / 1048576.0,
                processPrivateMemoryMb = process.PrivateMemorySize64 / 1048576.0,
                outputDriveFreeGb = freeDisk,
                applicationVersion = typeof(Hce600BlockDiagnosticsAutoUploadEngine).Assembly.GetName().Version?.ToString() ?? "unknown",
                informationalVersion = typeof(Hce600BlockDiagnosticsAutoUploadEngine).Assembly
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion ?? "unknown"
            };
            File.WriteAllText(Path.Combine(work, "system-metrics.json"),
                JsonSerializer.Serialize(metrics, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            var summary = new
            {
                schema = "HCE600_BLOCK_DIAGNOSTICS_V1",
                createdUtc = DateTime.UtcNow,
                blockKey,
                blockId,
                blockNumber,
                inputFrameCount = frameCount,
                status,
                message,
                blockStartedUtc,
                outputRootName = Path.GetFileName(outputRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                includedFiles = included,
                skippedFiles = skipped,
                copiedBytes,
                exclusions = new[] { "*.ply", "*.mvs", "*.obj", "database.db", "*.db-wal", "*.db-shm", "source photos/videos", "dense/sparse binary models" }
            };
            File.WriteAllText(Path.Combine(work, "block-summary.json"),
                JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(work, "session.md"),
                "# HCE600 block diagnostic\n\n" +
                $"- Block: {blockKey}\n- Number: {blockNumber}\n- Frames: {frameCount}\n- Status: {status}\n- Message: {message}\n" +
                "- Scope: current block/run only. No source photos, SQLite databases, PLY clouds or mesh files are included.\n",
                new UTF8Encoding(false));

            string zip = Path.Combine(Path.GetTempPath(),
                "ExpertNormCAD_HCE600_BlockDiag_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) +
                "_" + Guid.NewGuid().ToString("N")[..8] + ".zip");
            ZipFile.CreateFromDirectory(work, zip, CompressionLevel.Optimal, false);
            return zip;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }
}

/// <summary>Current-user DPAPI token store; plaintext token never enters app_settings.json.</summary>
public static class Hce600DiagnosticsTokenStore
{
    private static readonly string TokenPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExpertNormCAD", "hce600-diagnostics-token.dpapi");

    public static bool IsConfigured => File.Exists(TokenPath);

    public static void Save(string token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows DPAPI is required.");
        if (string.IsNullOrWhiteSpace(token) || !token.Trim().StartsWith("github_pat_", StringComparison.Ordinal))
            throw new ArgumentException("Ожидается Fine-grained GitHub token формата github_pat_…", nameof(token));
        byte[] protectedBytes = Protect(Encoding.UTF8.GetBytes(token.Trim()));
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        string temporary = TokenPath + ".tmp";
        File.WriteAllBytes(temporary, protectedBytes);
        File.Move(temporary, TokenPath, overwrite: true);
    }

    public static string? TryRead()
    {
        if (!File.Exists(TokenPath)) return null;
        byte[] protectedBytes = File.ReadAllBytes(TokenPath);
        return Encoding.UTF8.GetString(Unprotect(protectedBytes));
    }

    public static void Clear()
    {
        if (File.Exists(TokenPath)) File.Delete(TokenPath);
    }

    private static byte[] Protect(byte[] plain)
    {
        DataBlob input = Allocate(plain);
        DataBlob output = default;
        try
        {
            if (!CryptProtectData(ref input, "ExpertNormCAD HCE600 diagnostics token",
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            Free(input);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] Unprotect(byte[] protectedBytes)
    {
        DataBlob input = Allocate(protectedBytes);
        DataBlob output = default;
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            Free(input);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    private static DataBlob Allocate(byte[] bytes)
    {
        IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = pointer };
    }

    private static void Free(DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(blob.pbData);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
