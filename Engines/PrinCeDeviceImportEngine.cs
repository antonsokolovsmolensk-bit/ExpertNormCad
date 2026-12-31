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
                    prince_i30vr_usb_mass_storage = "full_file_tree_copy_all_extensions_reparse_point_safe_conflict_preserving_sha256_verified",
                    prince_i30vr_wifi_ftp = "not_implemented",
                    hce600_android_mtp_wpd = "read_only_device_discovery_content_tree_inventory_and_file_stream_export_with_size_check_sha256_manifest",
                    landstar_point_database_parser = "not_implemented_pending_real_export",
                    landstar_point_auto_photo_pairing = "not_implemented_pending_real_export",
                    landstar_video_image_task_parser = "posFile_and_posFile_NE_sidecar_inspection_exact_image_name_audit_and_sequential_video_metadata_probe_frame_extraction_and_SfM_not_implemented",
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
            foreach (string file in EnumerateFiles(root, token, message => result.Warnings.Add(message)))
            {
                try { var i = new FileInfo(file); result.CandidateFiles++; result.CandidateBytes += i.Length; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { result.Warnings.Add($"{file}: {ex.Message}"); }
            }
        }

        private static IEnumerable<string> EnumerateFiles(
            string root, CancellationToken token, Action<string>? warning = null)
        {
            bool rootIsReparsePoint = false;
            string? rootAttributeError = null;
            try { rootIsReparsePoint = (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0; }
            catch (Exception ex) { rootAttributeError = ex.GetType().Name + ": " + ex.Message; }
            if (rootIsReparsePoint)
            {
                warning?.Invoke(root + ": reparse-point root skipped.");
                yield break;
            }
            if (rootAttributeError != null)
            {
                warning?.Invoke(root + ": " + rootAttributeError);
                yield break;
            }

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string directory = pending.Pop();
                string[] directories;
                string[] files;
                try { directories = Directory.GetDirectories(directory); }
                catch (Exception ex)
                {
                    warning?.Invoke(directory + ": " + ex.GetType().Name + ": " + ex.Message);
                    directories = Array.Empty<string>();
                }
                try { files = Directory.GetFiles(directory); }
                catch (Exception ex)
                {
                    warning?.Invoke(directory + ": " + ex.GetType().Name + ": " + ex.Message);
                    files = Array.Empty<string>();
                }

                foreach (string childDirectory in directories)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if ((File.GetAttributes(childDirectory) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(childDirectory);
                    }
                    catch (Exception ex)
                    {
                        warning?.Invoke(childDirectory + ": " + ex.GetType().Name + ": " + ex.Message);
                    }
                }

                foreach (string file in files)
                {
                    token.ThrowIfCancellationRequested();
                    bool isReparsePoint;
                    try { isReparsePoint = (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0; }
                    catch (Exception ex)
                    {
                        warning?.Invoke(file + ": " + ex.GetType().Name + ": " + ex.Message);
                        continue;
                    }
                    if (!isReparsePoint)
                        yield return file;
                }
            }
        }

        public static async Task<PrinCeDeviceImportResult> CopyAsync(
            PrinCeDeviceScanResult scan, string projectDataRoot,
            IProgress<(int Done, int Total, string Current)>? progress = null,
            CancellationToken token = default)
        {
            if (scan == null) throw new ArgumentNullException(nameof(scan));
            Directory.CreateDirectory(projectDataRoot);
            var roots = scan.ReceiverRoots.Concat(scan.LandStarProjectRoots)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var result = new PrinCeDeviceImportResult();
            var files = new List<(string Root, string File)>();
            foreach (string root in roots)
            {
                token.ThrowIfCancellationRequested();
                files.AddRange(EnumerateFiles(root, token, message => result.Errors.Add(message))
                    .Select(file => (Root: root, File: file)));
            }

            SessionBlackBoxLogger.LogStep("PrinCeDeviceImport", "Начато копирование всех файлов с выбранных устройств",
                metrics: new Dictionary<string, string>
                {
                    ["Источников"] = roots.Count.ToString(),
                    ["Файлов_к_проверке"] = files.Count.ToString()
                });
            int done = 0;
            foreach (var item in files)
            {
                token.ThrowIfCancellationRequested();
                string? temp = null;
                try
                {
                    bool receiver = scan.ReceiverRoots.Any(r => item.Root.Equals(r, StringComparison.OrdinalIgnoreCase));
                    string category = receiver ? "PrinCe_i30VR" : "LandStar8";
                    string relative = Path.GetRelativePath(item.Root, item.File);
                    string target = Path.Combine(projectDataRoot, category, SafeName(Path.GetFileName(item.Root)), relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    var sourceInfo = new FileInfo(item.File);
                    string sourceHash = await Hash(item.File, token);
                    bool same = false;
                    if (File.Exists(target))
                    {
                        var targetInfo = new FileInfo(target);
                        same = targetInfo.Length == sourceInfo.Length &&
                            string.Equals(await Hash(target, token), sourceHash, StringComparison.OrdinalIgnoreCase);
                        if (!same)
                        {
                            target = await ResolveVersionedTargetAsync(target, sourceHash, token);
                            if (File.Exists(target))
                                same = string.Equals(await Hash(target, token), sourceHash, StringComparison.OrdinalIgnoreCase);
                        }
                    }

                    if (same)
                    {
                        File.SetLastWriteTimeUtc(target, sourceInfo.LastWriteTimeUtc);
                        result.Unchanged++;
                    }
                    else
                    {
                        temp = target + ".expertNormCAD-" + Guid.NewGuid().ToString("N") + ".partial";
                        await using (var input = new FileStream(item.File, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 1024 * 1024, true))
                        await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                            FileShare.None, 1024 * 1024, true))
                        {
                            await input.CopyToAsync(output, 1024 * 1024, token);
                            await output.FlushAsync(token);
                            output.Flush(true);
                        }

                        var copiedInfo = new FileInfo(temp);
                        string copiedHash = await Hash(temp, token);
                        if (copiedInfo.Length != sourceInfo.Length ||
                            !string.Equals(copiedHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Размер или SHA-256 копии не совпал с исходным файлом; копия не опубликована.");

                        File.SetLastWriteTimeUtc(temp, sourceInfo.LastWriteTimeUtc);
                        File.Move(temp, target, overwrite: false);
                        temp = null;
                        result.Copied++;
                        result.CopiedBytes += sourceInfo.Length;
                    }

                    var copied = new FileInfo(target);
                    result.Sources.Add(new LoadedSourceFile
                    {
                        FilePath = target,
                        FileName = Path.GetFileName(target),
                        FormatType = Format(item.File),
                        DetectedDiscipline = "GNSS / фотограмметрия",
                        LoadedAt = DateTime.Now,
                        Summary = "Полная копия файла с PrinCe i30VR / LandStar 8; исходник на устройстве не изменён.",
                        IsIncluded = true,
                        FileSizeBytes = copied.Length,
                        LastWriteTimeUtc = copied.LastWriteTimeUtc
                    });
                }
                catch (OperationCanceledException)
                {
                    if (temp != null && File.Exists(temp))
                    {
                        try { File.Delete(temp); } catch { }
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    if (temp != null && File.Exists(temp))
                    {
                        try { File.Delete(temp); } catch { }
                    }
                    result.Errors.Add(item.File + ": " + ex.GetType().Name + ": " + ex.Message);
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
            SessionBlackBoxLogger.LogStep("PrinCeDeviceImport", "Копирование всех файлов с устройств завершено",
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

        private static async Task<string> ResolveVersionedTargetAsync(string target, string sourceHash, CancellationToken token)
        {
            string directory = Path.GetDirectoryName(target)!;
            string name = Path.GetFileNameWithoutExtension(target);
            string extension = Path.GetExtension(target);
            string suffix = ".source-" + sourceHash[..12];
            string candidate = Path.Combine(directory, name + suffix + extension);
            if (!File.Exists(candidate) ||
                string.Equals(await Hash(candidate, token), sourceHash, StringComparison.OrdinalIgnoreCase))
                return candidate;

            int index = 2;
            do
            {
                candidate = Path.Combine(directory, name + suffix + "-" + index.ToString("D2") + extension);
                if (!File.Exists(candidate) ||
                    string.Equals(await Hash(candidate, token), sourceHash, StringComparison.OrdinalIgnoreCase))
                    return candidate;
                index++;
            } while (index < 1000);

            throw new IOException("Не удалось подобрать свободное имя для сохранения новой версии файла без перезаписи.");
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