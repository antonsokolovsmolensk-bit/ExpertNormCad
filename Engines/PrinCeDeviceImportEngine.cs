using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace ExpertNormCAD.Engines
{
    public sealed class PrinCeDeviceScanResult
    {
        public List<string> ReceiverRoots { get; } = new();
        public List<string> LandStarProjectRoots { get; } = new();
        public List<string> Warnings { get; } = new();
        public int CandidateFiles { get; set; }
        public long CandidateBytes { get; set; }
    }

    public sealed class PrinCeDeviceImportResult
    {
        public int Copied { get; set; }
        public int Unchanged { get; set; }
        public long CopiedBytes { get; set; }
        public List<LoadedSourceFile> Sources { get; } = new();
        public List<string> Errors { get; } = new();
    }

    /// <summary>Read-only discovery and copy. No files are deleted or changed on connected devices.</summary>
    public static class PrinCeDeviceImportEngine
    {
        // Populated only by the user's explicit device scan/import action. Diagnostics never
        // starts a scan and never reads connected media.
        private static readonly object DiagnosticsSync = new();
        private static DateTimeOffset? _lastScanUtc;
        private static int _lastReceiverRootCount, _lastLandStarRootCount, _lastCandidateFiles, _lastWarningCount;
        private static long _lastCandidateBytes;
        private static DateTimeOffset? _lastImportUtc;
        private static int _lastCopied, _lastUnchanged, _lastImportErrors, _lastImportedSources;
        private static long _lastCopiedBytes;

        public static string CreateDiagnosticsSnapshotJson()
        {
            Dictionary<string, object?> scan;
            Dictionary<string, object?> import;
            lock (DiagnosticsSync)
            {
                scan = new Dictionary<string, object?>
                {
                    ["status"] = _lastScanUtc.HasValue ? "completed" : "not_run_in_this_session",
                    ["completed_utc"] = _lastScanUtc?.ToString("O"),
                    ["receiver_storage_roots"] = _lastReceiverRootCount,
                    ["landstar_project_roots"] = _lastLandStarRootCount,
                    ["candidate_files"] = _lastCandidateFiles,
                    ["candidate_bytes"] = _lastCandidateBytes,
                    ["warning_count"] = _lastWarningCount
                };
                import = new Dictionary<string, object?>
                {
                    ["status"] = _lastImportUtc.HasValue ? "completed" : "not_run_in_this_session",
                    ["completed_utc"] = _lastImportUtc?.ToString("O"),
                    ["copied_files"] = _lastCopied,
                    ["unchanged_files"] = _lastUnchanged,
                    ["copied_bytes"] = _lastCopiedBytes,
                    ["error_count"] = _lastImportErrors,
                    ["project_sources_added"] = _lastImportedSources
                };
            }

            var snapshot = new
            {
                schema = "ExpertNormCAD.EquipmentIntegrationDiagnostics",
                schema_version = 1,
                generated_utc = DateTimeOffset.UtcNow.ToString("O"),
                collection_policy = "No new device scan is started during diagnostics. Only counters from explicit user-initiated scan/import actions in this application session are included. No device paths, serial numbers, point coordinates, filenames, or original media are included.",
                implementation = new
                {
                    prince_i30vr_usb_mass_storage = "partial_file_discovery_and_copy",
                    prince_i30vr_wifi_ftp = "not_implemented",
                    hce600_android_mtp_wpd = "read_only_device_discovery_content_tree_inventory_and_file_stream_export_with_size_check_sha256_manifest",
                    landstar_point_database_parser = "not_implemented_pending_real_export",
                    landstar_point_auto_photo_pairing = "not_implemented_pending_real_export",
                    landstar_video_image_task_parser = "not_implemented",
                    landstar_model_capture_parser = "not_implemented",
                    project_reopen_index_restore = "not_verified_for_device_imports"
                },
                last_scan = scan,
                last_import = import
            };
            return JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        }

        private static void RecordScanDiagnostics(PrinCeDeviceScanResult result)
        {
            lock (DiagnosticsSync)
            {
                _lastScanUtc = DateTimeOffset.UtcNow;
                _lastReceiverRootCount = result.ReceiverRoots.Count;
                _lastLandStarRootCount = result.LandStarProjectRoots.Count;
                _lastCandidateFiles = result.CandidateFiles;
                _lastCandidateBytes = result.CandidateBytes;
                _lastWarningCount = result.Warnings.Count;
            }
        }

        private static void RecordImportDiagnostics(PrinCeDeviceImportResult result)
        {
            lock (DiagnosticsSync)
            {
                _lastImportUtc = DateTimeOffset.UtcNow;
                _lastCopied = result.Copied;
                _lastUnchanged = result.Unchanged;
                _lastCopiedBytes = result.CopiedBytes;
                _lastImportErrors = result.Errors.Count;
                _lastImportedSources = result.Sources.Count;
            }
        }
        private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp", ".mp4", ".mov", ".avi",
          ".hcn", ".obs", ".nav", ".pos", ".dat", ".jps", ".ubx", ".rinex", ".txt",
          ".csv", ".xml", ".json", ".bin" };

        public static PrinCeDeviceScanResult ScanConnectedStorage(CancellationToken token = default)
        {
            var result = new PrinCeDeviceScanResult();
            foreach (var drive in DriveInfo.GetDrives())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!drive.IsReady) continue;
                    string root = drive.RootDirectory.FullName;
                    foreach (string repo in Directory.GetDirectories(root, "repo_*", SearchOption.TopDirectoryOnly))
                    {
                        result.ReceiverRoots.Add(repo);
                        CountFiles(repo, result, token);
                    }
                    string projects = Path.Combine(root, "CHCNAV", "Projects");
                    if (Directory.Exists(projects))
                    {
                        result.LandStarProjectRoots.Add(projects);
                        CountFiles(projects, result, token);
                    }
                    string directProjects = Path.Combine(root, "Projects");
                    if (Directory.Exists(directProjects) &&
                        Directory.EnumerateDirectories(directProjects).Any(p => Directory.Exists(Path.Combine(p, "ImageTask"))))
                    {
                        result.LandStarProjectRoots.Add(directProjects);
                        CountFiles(directProjects, result, token);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { result.Warnings.Add($"{drive.Name}: {ex.Message}"); }
            }
            if (result.ReceiverRoots.Count == 0)
                result.Warnings.Add("i30VR не обнаружен как USB-накопитель. Проверьте кабель, включение прибора и режим USB.");
            if (result.LandStarProjectRoots.Count == 0)
                result.Warnings.Add("LandStar/CHCNAV Projects не обнаружен на дисках. Android MTP не имеет буквы диска и требует отдельного доступа Windows Portable Devices.");
            RecordScanDiagnostics(result);
            SessionBlackBoxLogger.LogStep("PrinCeDeviceImport",
                "Завершён поиск доступных USB-хранилищ i30VR и папок LandStar",
                metrics: new Dictionary<string, string>
                {
                    ["Корней_i30VR"] = result.ReceiverRoots.Count.ToString(),
                    ["Корней_LandStar"] = result.LandStarProjectRoots.Count.ToString(),
                    ["Файлов-кандидатов"] = result.CandidateFiles.ToString(),
                    ["Объём_кандидатов_байт"] = result.CandidateBytes.ToString(),
                    ["Предупреждений"] = result.Warnings.Count.ToString()
                });
            if (result.Warnings.Count > 0)
                SessionBlackBoxLogger.LogWarning("PrinCeDeviceImport",
                    "При поиске оборудования обнаружены предупреждения; подробности доступны в результате операции",
                    new Dictionary<string, string> { ["Количество"] = result.Warnings.Count.ToString() });
            return result;
        }

        private static void CountFiles(string root, PrinCeDeviceScanResult result, CancellationToken token)
        {
            foreach (string file in EnumerateFiles(root, token))
            {
                try { var i = new FileInfo(file); result.CandidateFiles++; result.CandidateBytes += i.Length; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { result.Warnings.Add($"{file}: {ex.Message}"); }
            }
        }

        private static IEnumerable<string> EnumerateFiles(string root, CancellationToken token)
        {
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string dir = pending.Pop();
                string[] dirs, files;
                try { dirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); }
                catch { continue; }
                foreach (string d in dirs) pending.Push(d);
                foreach (string f in files) if (Extensions.Contains(Path.GetExtension(f))) yield return f;
            }
        }

        public static async Task<PrinCeDeviceImportResult> CopyAsync(
            PrinCeDeviceScanResult scan, string projectDataRoot,
            IProgress<(int Done, int Total, string Current)>? progress = null,
            CancellationToken token = default)
        {
            if (scan == null) throw new ArgumentNullException(nameof(scan));
            Directory.CreateDirectory(projectDataRoot);
            var roots = scan.ReceiverRoots.SelectMany(r => new[] { r })
                .Concat(scan.LandStarProjectRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var files = roots.SelectMany(r => EnumerateFiles(r, token).Select(f => (Root:r, File:f))).ToList();
            var result = new PrinCeDeviceImportResult();
            SessionBlackBoxLogger.LogStep("PrinCeDeviceImport", "Начато копирование данных с выбранных устройств",
                metrics: new Dictionary<string, string>
                {
                    ["Источников"] = roots.Count.ToString(),
                    ["Файлов_к_проверке"] = files.Count.ToString()
                });
            int done = 0;
            foreach (var item in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    bool receiver = scan.ReceiverRoots.Any(r => item.Root.Equals(r, StringComparison.OrdinalIgnoreCase));
                    string category = receiver ? "PrinCe_i30VR" : "LandStar8";
                    string relative = Path.GetRelativePath(item.Root, item.File);
                    string target = Path.Combine(projectDataRoot, category, SafeName(Path.GetFileName(item.Root)), relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var src = new FileInfo(item.File);
                    bool same = false;
                    if (File.Exists(target))
                    {
                        var dst = new FileInfo(target);
                        same = dst.Length == src.Length && dst.LastWriteTimeUtc == src.LastWriteTimeUtc &&
                            await Hash(item.File, token) == await Hash(target, token);
                    }
                    if (same) result.Unchanged++;
                    else
                    {
                        string temp = target + ".importing";
                        await using (var input = new FileStream(item.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1024*1024, true))
                        await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1024*1024, true))
                            await input.CopyToAsync(output, 1024*1024, token);
                        File.Move(temp, target, true);
                        File.SetLastWriteTimeUtc(target, src.LastWriteTimeUtc);
                        result.Copied++; result.CopiedBytes += src.Length;
                    }
                    var copied = new FileInfo(target);
                    result.Sources.Add(new LoadedSourceFile {
                        FilePath=target, FileName=Path.GetFileName(target), FormatType=Format(item.File),
                        DetectedDiscipline="GNSS / фотограмметрия", LoadedAt=DateTime.Now,
                        Summary="Копия с PrinCe i30VR / LandStar 8; исходник на устройстве не изменён.",
                        IsIncluded=true, FileSizeBytes=copied.Length, LastWriteTimeUtc=copied.LastWriteTimeUtc
                    });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    result.Errors.Add(item.File + ": " + ex.Message);
                    SessionBlackBoxLogger.LogWarning("PrinCeDeviceImport",
                        "Не удалось скопировать один из файлов устройства",
                        new Dictionary<string, string>
                        {
                            ["Тип_ошибки"] = ex.GetType().Name,
                            ["Расширение"] = Path.GetExtension(item.File).ToLowerInvariant()
                        });
                }
                progress?.Report((++done, files.Count, item.File));
            }
            RecordImportDiagnostics(result);
            SessionBlackBoxLogger.LogStep("PrinCeDeviceImport", "Копирование данных с устройств завершено",
                metrics: new Dictionary<string, string>
                {
                    ["Файлов_проверено"] = files.Count.ToString(),
                    ["Скопировано"] = result.Copied.ToString(),
                    ["Без_изменений"] = result.Unchanged.ToString(),
                    ["Ошибок"] = result.Errors.Count.ToString(),
                    ["Источников_добавлено"] = result.Sources.Count.ToString(),
                    ["Скопировано_байт"] = result.CopiedBytes.ToString()
                });
            return result;
        }

        private static async Task<string> Hash(string path, CancellationToken token)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024*1024, true);
            using var sha = SHA256.Create();
            return Convert.ToHexString(await sha.ComputeHashAsync(stream, token));
        }
        private static string Format(string path)
        {
            string e=Path.GetExtension(path).ToLowerInvariant();
            if (e==".hcn" || e==".rinex" || e==".ubx" || e==".jps" || e==".obs" || e==".nav") return "GNSS observations";
            if (e==".mp4" || e==".mov" || e==".avi") return "LandStar video";
            if (e==".jpg" || e==".jpeg" || e==".png" || e==".tif" || e==".tiff") return "LandStar georeferenced image";
            if (e==".txt" || e==".csv" || e==".xml" || e==".json") return "LandStar metadata";
            return "GNSS device data";
        }
        private static string SafeName(string value)
        { foreach(char c in Path.GetInvalidFileNameChars()) value=value.Replace(c,'_'); return string.IsNullOrWhiteSpace(value)?"device":value; }
    }
}