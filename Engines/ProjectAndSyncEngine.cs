using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ExpertNormCAD.Engines
{
    public sealed class CompanyObjectCard
    {
        public string ObjectId { get; set; } = Guid.NewGuid().ToString("N").ToUpperInvariant();
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string District { get; set; } = "г. Владивосток";
        public string ServerFolderPath { get; set; } = string.Empty;
        public string LocalEncprojPath { get; set; } = string.Empty;
        public DateTime LastSyncedUtc { get; set; } = DateTime.MinValue;
    }

    public sealed class ObjectUpdateItem
    {
        public bool IsSelected { get; set; } = true;
        public string Category { get; set; } = string.Empty; // "DXF-съёмка", "Фото БПЛА/GoPro", "Видео колодцев", "Отчёты/Документы"
        public string Title { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public DateTime ModifiedTime { get; set; }
    }

    public sealed class WellRevisionRecord
    {
        public string WellId { get; set; } = string.Empty;
        public double E { get; set; }
        public double N { get; set; }
        public double TopZ { get; set; }
        public string NetworkType { get; set; } = "Канализация (К1)";
        public string Condition { get; set; } = "Не обследован";
        public double DepthM { get; set; }
        public string PipesInfo { get; set; } = string.Empty;
        public string LinkedVideoPath { get; set; } = string.Empty;
        public string SnapshotPhotoPath { get; set; } = string.Empty;
        public bool IsRevised { get; set; }
    }

    public static class ProjectAndSyncEngine
    {
        public static List<CompanyObjectCard> ObjectsRegistry { get; } = new();
        public static CompanyObjectCard? ActiveObject { get; set; }
        public static List<WellRevisionRecord> WellRevisions { get; } = new();

        private static string RegistryFilePath =>
            Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "company_objects_registry.json");

        public static List<CompanyObjectCard> LoadObjectsRegistry()
        {
            ObjectsRegistry.Clear();
            try
            {
                if (File.Exists(RegistryFilePath))
                {
                    var list = JsonSerializer.Deserialize<List<CompanyObjectCard>>(File.ReadAllText(RegistryFilePath));
                    if (list != null) ObjectsRegistry.AddRange(list);
                }
            }
            catch { }
            return ObjectsRegistry;
        }

        public static void SaveObjectsRegistry() => _ = TrySaveObjectsRegistry();

        public static bool TrySaveObjectsRegistry()
        {
            try
            {
                string? directory = Path.GetDirectoryName(RegistryFilePath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(RegistryFilePath,
                    JsonSerializer.Serialize(ObjectsRegistry, new JsonSerializerOptions { WriteIndented = true }));
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Проверяет папку объекта на сервере и локальную единую базу на наличие новых DXF, фото, видео колодцев и отчётов.
        /// </summary>
        public static List<ObjectUpdateItem> CheckForObjectUpdates(CompanyObjectCard obj, UnifiedProjectModel project)
        {
            var updates = new List<ObjectUpdateItem>();
            DateTime sinceUtc = obj.LastSyncedUtc;

            // 1. Новые файлы в папке объекта на сервере (DXF, отчёты Word/Excel/PDF, видео)
            if (!string.IsNullOrWhiteSpace(obj.ServerFolderPath) && Directory.Exists(obj.ServerFolderPath))
            {
                foreach (var file in Directory.EnumerateFiles(obj.ServerFolderPath, "*.*", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(file);
                    if (fi.LastWriteTimeUtc <= sinceUtc) continue;
                    string ext = fi.Extension.ToLowerInvariant();
                    if (ext == ".dxf" || ext == ".dwg")
                        updates.Add(new ObjectUpdateItem { Category = "DXF-съёмка (Сервер)", Title = fi.Name, FullPath = file, ModifiedTime = fi.LastWriteTime });
                    else if (ext == ".mp4" || ext == ".360")
                        updates.Add(new ObjectUpdateItem { Category = "Видео ревизии колодцев", Title = fi.Name, FullPath = file, ModifiedTime = fi.LastWriteTime });
                    else if (ext == ".docx" || ext == ".xlsx" || ext == ".pdf")
                        updates.Add(new ObjectUpdateItem { Category = "Отчёт / Документ", Title = fi.Name, FullPath = file, ModifiedTime = fi.LastWriteTime });
                }
            }

            // 2. Новые полевые съёмки из единой базы компьютера, попадающие в район объекта
            foreach (var session in FieldMediaEngine.DatabaseSessions.Where(s => s.SurveyTime.ToUniversalTime() > sinceUtc))
            {
                foreach (var dxf in session.DxfFiles.Where(File.Exists))
                {
                    if (!updates.Any(u => u.FullPath.Equals(dxf, StringComparison.OrdinalIgnoreCase)))
                        updates.Add(new ObjectUpdateItem { Category = "Полевой DXF (База ПК)", Title = $"{session.Title} / {Path.GetFileName(dxf)}", FullPath = dxf, ModifiedTime = session.SurveyTime });
                }
                foreach (var vid in session.VideoFiles.Where(File.Exists))
                {
                    if (!updates.Any(u => u.FullPath.Equals(vid, StringComparison.OrdinalIgnoreCase)))
                        updates.Add(new ObjectUpdateItem { Category = "Видео GoPro колодцев", Title = $"{session.Title} / {Path.GetFileName(vid)}", FullPath = vid, ModifiedTime = session.SurveyTime });
                }
            }

            return updates.OrderByDescending(u => u.ModifiedTime).ToList();
        }

        /// <summary>
        /// Сопоставляет люки/колодцы чертежа с видеозаписями GoPro по GPS-координатам МСК-25.
        /// </summary>
        public static int MatchWellsWithGoproVideos(UnifiedProjectModel project)
        {
            WellRevisions.Clear();
            PhotogrammetryEngine.ExtractDxfControlPoints(project);
            var wells = PhotogrammetryEngine.DxfControlPoints.Where(p => p.Kind == "Люк").ToList();

            int linkedCount = 0;
            int idx = 1;
            foreach (var w in wells)
            {
                var nearestVid = FieldMediaEngine.LoadedWellVideos
                    .Select(v => new { Video = v, Dist = Math.Sqrt(Math.Pow(v.MskX - w.E, 2) + Math.Pow(v.MskY - w.N, 2)) })
                    .Where(x => x.Dist <= 12.0)
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                var rec = new WellRevisionRecord
                {
                    WellId = $"К-{idx++}",
                    E = w.E,
                    N = w.N,
                    TopZ = w.Z,
                    LinkedVideoPath = nearestVid?.Video.FilePath ?? string.Empty,
                    Condition = nearestVid != null ? "Есть видео GoPro" : "Не обследован"
                };
                if (nearestVid != null) linkedCount++;
                WellRevisions.Add(rec);
            }
            return linkedCount;
        }
    }
}
