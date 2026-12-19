using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public delegate void ProgressCallback(string message);

    public sealed class Mesh3DTriangle
    {
        public (double X, double Y, double Z) V1 { get; set; }
        public (double X, double Y, double Z) V2 { get; set; }
        public (double X, double Y, double Z) V3 { get; set; }
        public byte R { get; set; } = 160;
        public byte G { get; set; } = 165;
        public byte B { get; set; } = 175;
    }

    public sealed class PhotogrammetryBlock
    {
        public int BlockIndex { get; set; }
        public string Title { get; set; } = string.Empty;
        public FieldMediaItem[] Frames { get; set; } = Array.Empty<FieldMediaItem>();
        public (double X, double Y)[] BoundsPolygon { get; set; } = Array.Empty<(double X, double Y)>();
        public bool IsQueuedForNight { get; set; } = true;
        public bool IsCompleted { get; set; }
        public string StatusText { get; set; } = "Ожидает";
        public string ResultOrthoPath { get; set; } = string.Empty;
    }

    public sealed class DxfControlPoint
    {
        public string Kind { get; set; } = string.Empty;
        public double E { get; set; }
        public double N { get; set; }
        public double Z { get; set; }
    }

    public sealed class DjiXmpTelemetry
    {
        public bool HasXmp { get; set; }
        public double GimbalYawDeg { get; set; }
        public double GimbalPitchDeg { get; set; } = -90.0;
        public double RelativeAltM { get; set; } = 85.0;
    }

    internal sealed class CameraMskMeta
    {
        public double X;
        public double Y;
        public double Alt;
        public double YawDeg;
        public bool HasXmp;
    }

    internal sealed class CameraPoseInfo
    {
        public string FileName = string.Empty;
        public double Cx;
        public double Cy;
        public double Cz;
        public double CamYawRad;
        public double MskE;
        public double MskN;
        public double Alt;
        public double XmpYawDeg;
        public bool HasXmp;
    }

    internal sealed class ProjectedQuadInfo
    {
        public string FilePath = string.Empty;
        public SKPoint[] QuadMsk = Array.Empty<SKPoint>();
    }

    public static class PhotogrammetryEngine
    {
        public static List<Mesh3DTriangle> LoadedMeshTriangles { get; } = new List<Mesh3DTriangle>();
        public static List<(double X, double Y)> FragmentLassoPolygon { get; } = new List<(double X, double Y)>();
        public static List<List<(double X, double Y)>> CompletedFragmentPolygons { get; } = new List<List<(double X, double Y)>>();
        public static List<PhotogrammetryBlock> PolygonBlocks { get; } = new List<PhotogrammetryBlock>();
        public static List<DxfControlPoint> DxfControlPoints { get; } = new List<DxfControlPoint>();

        /// <summary>Сколько опорных точек съёмки реально уточнили посадку в последнем прогоне.</summary>
        public static int LastGcpUsed { get; private set; }
        public static double LastGcpShiftE { get; private set; }
        public static double LastGcpShiftN { get; private set; }
        public static double LastGcpRmsM { get; private set; }
        public static int LastGcpFound { get; private set; }
        public static List<OrthophotoLayer> BakedOrthophotos { get; } = new List<OrthophotoLayer>();

        public static string ActiveSourceFilter { get; set; } = "DRONE";
        public static SKBitmap? HighResTerrainTexture { get; private set; }
        public static (double MinE, double MaxE, double MinN, double MaxN) TerrainTextureBounds { get; set; }

        private static volatile bool _cancelRequested;
        private static Process? _activeProcess;

        public static void CancelReconstruction()
        {
            _cancelRequested = true;
            try
            {
                if (_activeProcess != null && !_activeProcess.HasExited)
                    _activeProcess.Kill(entireProcessTree: true);
            }
            catch { }
        }

        public static bool IsPointInLasso(double x, double y)
        {
            if (FragmentLassoPolygon.Count < 3) return true;
            bool inside = false;
            for (int i = 0, j = FragmentLassoPolygon.Count - 1; i < FragmentLassoPolygon.Count; j = i++)
            {
                var pi = FragmentLassoPolygon.ElementAt(i);
                var pj = FragmentLassoPolygon.ElementAt(j);
                if (((pi.Y > y) != (pj.Y > y)) && (x < (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) + 1e-12) + pi.X))
                    inside = !inside;
            }
            return inside;
        }
        public static FieldMediaItem[] GetMediaInFragmentOrAll(UnifiedProjectModel project)
        {
            var all = FieldMediaEngine.LoadedMedia;
            if (FragmentLassoPolygon.Count >= 3)
                return all.Where(m => IsPointInLasso(m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE, m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN)).ToArray();
            if (project.ProjectBoundaryPolygon.Count >= 3)
                return all.Where(m => project.IsPointInsideProjectBoundary(m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE, m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN, 25.0)).ToArray();
            return all.ToArray();
        }

        public static FieldMediaItem[] PreparePolygonFrames(
      UnifiedProjectModel project,
      bool onlyDrones,
      int? targetCount = null)
        {
            var raw = GetMediaInFragmentOrAll(project)
                .Where(m => File.Exists(m.FilePath))
                .ToArray();

            raw = onlyDrones
                ? raw.Where(m => DetectSessionCategoryByFolder(m) == "Полёты БПЛА").ToArray()
                : raw.Where(m => DetectSessionCategoryByFolder(m) != "Полёты БПЛА").ToArray();

            if (raw.Length <= 3) return raw;

            // 1. Убираем дубликаты и панорамы 2:1 ДО группировки по дню съёмки
            var cleanWithDate = new ArrayList();
            var seenSignatures = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var item in raw.OrderBy(m => m.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var fi = new FileInfo(item.FilePath);
                    DateTime capTime = ReadExifCaptureTime(item.FilePath);
                    string sig = $"{fi.Length}_{capTime:yyyyMMdd_HHmmss}";
                    if (seenSignatures.ContainsKey(sig)) continue;
                    seenSignatures.Add(sig, true);

                    if (onlyDrones)
                    {
                        using var codec = SKCodec.Create(item.FilePath);
                        if (codec != null && (double)codec.Info.Width / Math.Max(1, codec.Info.Height) >= 1.85)
                            continue;
                    }
                    cleanWithDate.Add((Item: item, CaptureDate: capTime.Date, CaptureTime: capTime));
                }
                catch { }
            }

            var typed = ((FieldMediaItem Item, DateTime CaptureDate, DateTime CaptureTime)[])cleanWithDate.ToArray(
                typeof((FieldMediaItem Item, DateTime CaptureDate, DateTime CaptureTime)));
            if (typed.Length <= 3)
                return typed.Select(x => x.Item).ToArray();

            // 2. Берём один актуальный день съёмки (все батареи этого дня), чтобы не смешивать разные недели на стройке
            var bestDay = typed
                .GroupBy(x => x.CaptureDate)
                .Where(g => g.Count() >= 4)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .FirstOrDefault();

            raw = bestDay != null
                ? bestDay.OrderBy(x => x.CaptureTime).Select(x => x.Item).ToArray()
                : typed.OrderBy(x => x.CaptureTime).Select(x => x.Item).ToArray();

            // 3. Отбираем равномерно распределённые кадры с шагом >= 5.0 м по всей площади полигона
            double hoverRadius = onlyDrones ? 5.0 : 1.5;
            var uniqueList = new ArrayList();
            foreach (var cand in raw)
            {
                bool tooClose = false;
                foreach (FieldMediaItem u in uniqueList)
                {
                    if (Hypot(u.MskX - cand.MskX, u.MskY - cand.MskY) < hoverRadius)
                    {
                        tooClose = true;
                        break;
                    }
                }
                if (!tooClose) uniqueList.Add(cand);
            }

            var uniqueArr = (FieldMediaItem[])uniqueList.ToArray(typeof(FieldMediaItem));
            int maxAutoLimit = targetCount ?? 220;
            if (maxAutoLimit >= uniqueArr.Length)
                return uniqueArr;

            int want = Math.Clamp(maxAutoLimit, 4, uniqueArr.Length);
            var selected = new ArrayList { uniqueArr.First() };
            var pool = new ArrayList(uniqueArr.Skip(1).ToArray());

            while (selected.Count < want && pool.Count > 0)
            {
                int bestIdx = 0;
                double maxMinDist = -1.0;
                for (int i = 0; i < pool.Count; i++)
                {
                    var p = (FieldMediaItem)pool[i]!;
                    double minDistToSel = double.MaxValue;
                    foreach (FieldMediaItem s in selected)
                    {
                        double d = Hypot(s.MskX - p.MskX, s.MskY - p.MskY);
                        if (d < minDistToSel) minDistToSel = d;
                    }
                    if (minDistToSel > maxMinDist)
                    {
                        maxMinDist = minDistToSel;
                        bestIdx = i;
                    }
                }
                selected.Add(pool[bestIdx]);
                pool.RemoveAt(bestIdx);
            }

            return ((FieldMediaItem[])selected.ToArray(typeof(FieldMediaItem)))
                .OrderBy(m => ReadExifCaptureTime(m.FilePath))
                .ToArray();
        }


        private static string DetectSessionCategoryByFolder(FieldMediaItem m)
        {
            string fullLow = (m.FilePath ?? string.Empty).ToLowerInvariant();
            if (fullLow.Contains("gopro") || fullLow.Contains("insta") || fullLow.Contains("360") || fullLow.Contains("gsbu"))
                return "Панорамы GoPro/Insta";
            if (m.MediaType == "БПЛА" || fullLow.Contains("полет") || fullLow.Contains("полёт") || fullLow.Contains("fly") || fullLow.Contains("dji"))
                return "Полёты БПЛА";
            return "Панорамы GoPro/Insta";
        }

        public static DjiXmpTelemetry ReadDjiXmpFromJpeg(string filePath)
        {
            var res = new DjiXmpTelemetry();
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int readLen = (int)Math.Min(131072, fs.Length);
                byte[] buf = new byte[readLen];
                int n = fs.Read(buf, 0, readLen);
                string head = Encoding.Latin1.GetString(buf, 0, n);

                var mYaw = Regex.Match(head, @"GimbalYawDegree\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);
                if (!mYaw.Success)
                    mYaw = Regex.Match(head, @"FlightYawDegree\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);

                var mPitch = Regex.Match(head, @"GimbalPitchDegree\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);
                var mAlt = Regex.Match(head, @"RelativeAltitude\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);

                if (mYaw.Success && double.TryParse(mYaw.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double yaw))
                {
                    res.GimbalYawDeg = yaw;
                    res.HasXmp = true;
                }
                if (mPitch.Success && double.TryParse(mPitch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double pitch))
                {
                    res.GimbalPitchDeg = pitch;
                    res.HasXmp = true;
                }
                if (mAlt.Success && double.TryParse(mAlt.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double alt) && alt > 5.0)
                {
                    res.RelativeAltM = alt;
                    res.HasXmp = true;
                }
            }
            catch { }
            return res;
        }

        public static int ExtractDxfControlPoints(UnifiedProjectModel project)
        {
            DxfControlPoints.Clear();
            foreach (var ent in project.CadEntities)
            {
                // Результаты машинного зрения/спутниковой векторизации не являются
                // геодезическими опорными точками. Их нельзя классифицировать как люки,
                // даже если растровый контур случайно имеет квадратный bbox 0.4–1.25 м.
                string materialTag = ent.Material ?? string.Empty;
                string blockTag = ent.BlockName ?? string.Empty;
                string semanticsTag = ent.FieldSemantics ?? string.Empty;
                if (materialTag.StartsWith("RASTER_", StringComparison.OrdinalIgnoreCase) ||
                    blockTag.StartsWith("RASTER_", StringComparison.OrdinalIgnoreCase) ||
                    semanticsTag.StartsWith("RASTER", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Одиночная точка из DXF (POINT): люк, колодец, угол, бордюр.
                // Раньше такие объекты отбрасывались на входе, хотя вся полевая съёмка — это точки.
                if (ent.Points.Count == 1)
                {
                    string layerOne = (ent.LayerName ?? string.Empty).ToLowerInvariant();
                    bool isWell = layerOne.Contains("люк") || layerOne.Contains("колод") ||
                                  layerOne.Contains("коллек") || layerOne.Contains("смотров") || layerOne.Contains("камер");
                    bool isCorner = layerOne.Contains("угол") || layerOne.Contains("борд") ||
                                    layerOne.Contains("бров") || layerOne.Contains("привяз");
                    double zOne = ent.PointZ.Count > 0 ? ent.PointZ[0] : 0.0;
                    if ((isWell || isCorner) && zOne > -100.0 && zOne < 2000.0)
                    {
                        DxfControlPoints.Add(new DxfControlPoint
                        {
                            Kind = isWell ? "Люк" : "Угол",
                            E = ent.Points[0].X,
                            N = ent.Points[0].Y,
                            Z = zOne
                        });
                    }
                    continue;
                }

                if (ent.Points.Count < 3) continue;
                string layerLow = (ent.LayerName ?? string.Empty).ToLowerInvariant();
                string networkLow = (ent.NetworkType ?? string.Empty).ToLowerInvariant();
                bool isWellFeature =
                    layerLow.Contains("люк") || layerLow.Contains("колод") ||
                    layerLow.Contains("коллек") || layerLow.Contains("смотров") ||
                    layerLow.Contains("камер") || layerLow.Contains("ливн") ||
                    networkLow.Contains("люк") || networkLow.Contains("колод") ||
                    networkLow.Contains("ливнев") || networkLow.Contains("канализац");
                bool isClosed = Hypot(ent.Points.First().X - ent.Points.Last().X, ent.Points.First().Y - ent.Points.Last().Y) < 0.15;

                double minX = ent.Points.Min(p => p.X), maxX = ent.Points.Max(p => p.X);
                double minY = ent.Points.Min(p => p.Y), maxY = ent.Points.Max(p => p.Y);
                double w = maxX - minX, h = maxY - minY;
                double z = ent.PointZ.Count > 0 ? ent.PointZ.Average() : 0.0;

                if (isWellFeature && isClosed && w >= 0.40 && w <= 1.25 && h >= 0.40 && h <= 1.25 && Math.Abs(w - h) < 0.30)
                {
                    DxfControlPoints.Add(new DxfControlPoint { Kind = "Люк", E = (minX + maxX) * 0.5, N = (minY + maxY) * 0.5, Z = z });
                    continue;
                }

                bool isBuilding = ent.NetworkType == "Здания и сооружения" || layerLow.Contains("здан") || layerLow.Contains("дом") || layerLow.Contains("строен");
                bool isCurb = layerLow.Contains("борд") || layerLow.Contains("бров") || layerLow.Contains("дорог") || layerLow.Contains("проезд") || layerLow.Contains("тротуар");

                if ((isBuilding && isClosed && w >= 4.0 && w <= 120.0 && h >= 4.0 && h <= 120.0) || isCurb)
                {
                    int start = isClosed ? 0 : 1;
                    int limit = ent.Points.Count - 1;
                    for (int i = start; i < limit; i++)
                    {
                        var prev = ent.Points[(i - 1 + ent.Points.Count) % ent.Points.Count];
                        var curr = ent.Points[i];
                        var next = ent.Points[(i + 1) % ent.Points.Count];

                        double v1x = prev.X - curr.X, v1y = prev.Y - curr.Y;
                        double v2x = next.X - curr.X, v2y = next.Y - curr.Y;
                        double l1 = Hypot(v1x, v1y), l2 = Hypot(v2x, v2y);
                        if (l1 < 2.0 || l2 < 2.0) continue;

                        double cosAng = Math.Abs((v1x * v2x + v1y * v2y) / (l1 * l2));
                        if (isBuilding && cosAng < 0.14)
                            DxfControlPoints.Add(new DxfControlPoint { Kind = "Угол дома", E = curr.X, N = curr.Y, Z = z });
                        else if (isCurb && cosAng < 0.65 && cosAng > 0.05)
                            DxfControlPoints.Add(new DxfControlPoint { Kind = "Угол бордюра", E = curr.X, N = curr.Y, Z = z });
                    }
                }
            }
            return DxfControlPoints.Count;
        }
        public static DateTime ReadExifCaptureTime(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int readLen = (int)Math.Min(131072, fs.Length);
                byte[] buf = new byte[readLen];
                int n = fs.Read(buf, 0, readLen);
                string head = Encoding.Latin1.GetString(buf, 0, n);

                var m = Regex.Match(head, @"(20\d{2}):(0[1-9]|1[0-2]):(0[1-9]|[12]\d|3[01])\s+([01]\d|2[0-3]):([0-5]\d):([0-5]\d)");
                if (m.Success)
                {
                    int yr = int.Parse(m.Groups.Cast<Group>().ElementAt(1).Value, CultureInfo.InvariantCulture);
                    int mo = int.Parse(m.Groups.Cast<Group>().ElementAt(2).Value, CultureInfo.InvariantCulture);
                    int dy = int.Parse(m.Groups.Cast<Group>().ElementAt(3).Value, CultureInfo.InvariantCulture);
                    int hr = int.Parse(m.Groups.Cast<Group>().ElementAt(4).Value, CultureInfo.InvariantCulture);
                    int mi = int.Parse(m.Groups.Cast<Group>().ElementAt(5).Value, CultureInfo.InvariantCulture);
                    int sc = int.Parse(m.Groups.Cast<Group>().ElementAt(6).Value, CultureInfo.InvariantCulture);
                    return new DateTime(yr, mo, dy, hr, mi, sc);
                }
            }
            catch { }
            return File.GetLastWriteTime(filePath);
        }

       

        private static FieldMediaItem[] OrderMediaAlongTrack(FieldMediaItem[] items)
        {
            if (items.Length <= 2) return items.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            var sorted = items.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            var remaining = new ArrayList(sorted.Skip(1).ToArray());
            var ordered = new ArrayList { sorted.First() };

            while (remaining.Count > 0)
            {
                var last = (FieldMediaItem)ordered[ordered.Count - 1]!;
                int bestIdx = 0;
                double bestScore = double.MaxValue;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var cand = (FieldMediaItem)remaining[i]!;
                    double dist = Hypot(cand.MskX - last.MskX, cand.MskY - last.MskY);
                    if (dist < bestScore) { bestScore = dist; bestIdx = i; }
                }
                ordered.Add(remaining[bestIdx]);
                remaining.RemoveAt(bestIdx);
            }
            return ordered.Cast<FieldMediaItem>().ToArray();
        }

        public static PhotogrammetryBlock[] BuildBlocksFromPolygon(UnifiedProjectModel project)
        {
            PolygonBlocks.Clear();
            bool onlyDrones = ActiveSourceFilter != "GOPRO";
            var frames = PreparePolygonFrames(project, onlyDrones, null);
            if (frames.Length == 0) return PolygonBlocks.ToArray();

            var block = new PhotogrammetryBlock
            {
                BlockIndex = 1,
                Title = onlyDrones
                    ? $"Единый полигон БПЛА ({frames.Length} уникальных кадров без дубликатов)"
                    : $"Наземная съёмка GoPro ({frames.Length} уникальных кадров)",
                StatusText = "Готов к бесшовной сшивке"
            };
            block.Frames = frames;

            double minX = frames.Min(m => m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE) - 10.0;
            double maxX = frames.Max(m => m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE) + 10.0;
            double minY = frames.Min(m => m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN) - 10.0;
            double maxY = frames.Max(m => m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN) + 10.0;
            block.BoundsPolygon = new[] { (minX, minY), (maxX, minY), (maxX, maxY), (minX, maxY) };


            

            PolygonBlocks.Add(block);
            return PolygonBlocks.ToArray();
        }
        public static (bool Success, string Message) ReconstructSelectedFramesWholePolygon(
            IEnumerable frames,
            string baseWorkDir,
            ProgressCallback? onProgress = null)
        {
            using var operationLease = GroundColmapProcessSupervisor.BeginOperation();
            using var performanceMonitor = ComputerPerformanceMonitor.Start("Фотограмметрия / блоки");
            _cancelRequested = false;
            LoadedMeshTriangles.Clear();
            string polyDir = Path.Combine(baseWorkDir, $"ortho_seam_{DateTime.Now:HHmmss}");
            return ReconstructFromMediaList(frames.Cast<FieldMediaItem>().ToArray(), polyDir, onProgress);
        }

        public static (bool Success, string Message) RunSingleBlock(PhotogrammetryBlock block, string baseWorkDir, ProgressCallback? onProgress = null)
        {
            var res = ReconstructSelectedFramesWholePolygon(block.Frames, baseWorkDir, msg =>
            {
                block.StatusText = msg;
                onProgress?.Invoke(msg);
            });
            block.IsCompleted = res.Success;
            block.StatusText = res.Success ? "Готово ✔ (единое бесшовное ортополотно)" : res.Message;
            return res;
        }

        public static (int Completed, string Summary) RunNightQueue(string baseWorkDir, ProgressCallback? onProgress = null)
        {
            _cancelRequested = false;
            int done = 0;
            foreach (var block in PolygonBlocks.Where(b => b.IsQueuedForNight && !b.IsCompleted))
            {
                if (_cancelRequested) break;
                var res = RunSingleBlock(block, baseWorkDir, onProgress);
                if (res.Success) done++;
            }
            return (done, $"Сшивка завершена. Готово полигонов: {done}.");
        }

        private static bool IsHorizonOrSkyFrame(SKBitmap bmp, DjiXmpTelemetry xmp)
        {
            if ((double)bmp.Width / Math.Max(1, bmp.Height) >= 1.85) return true;
            if (xmp.HasXmp && xmp.GimbalPitchDeg > -45.0) return true;
            return false;
        }

        private static void WriteMskCoordsToColmapDb(string dbPath, Hashtable mskCameras)
        {
            // Записываем локальные метры МСК-25 (MskE, MskN, Alt) в столбцы prior_tx, prior_ty, prior_tz таблицы images COLMAP
            // чтобы spatial_matcher (--SpatialMatching.is_gps 0) связал все параллельные галсы в радиусе 110 метров!
            try
            {
                string pyScript = Path.Combine(Path.GetDirectoryName(dbPath)!, "write_priors.py");
                var sb = new StringBuilder();
                sb.AppendLine("import sqlite3");
                sb.AppendLine($"conn = sqlite3.connect(r'{dbPath}')");
                sb.AppendLine("cur = conn.cursor()");
                sb.AppendLine("cols = [r[1] for r in cur.execute('PRAGMA table_info(images)').fetchall()]");
                sb.AppendLine("priors = {");
                foreach (DictionaryEntry de in mskCameras)
                {
                    if (de.Value is CameraMskMeta m)
                        sb.AppendLine($"  '{de.Key}': ({m.X.ToString(CultureInfo.InvariantCulture)}, {m.Y.ToString(CultureInfo.InvariantCulture)}, {m.Alt.ToString(CultureInfo.InvariantCulture)}),");
                }
                sb.AppendLine("}");
                sb.AppendLine("if 'prior_tx' in cols:");
                sb.AppendLine("  for name, (x, y, z) in priors.items():");
                sb.AppendLine("    cur.execute('UPDATE images SET prior_tx=?, prior_ty=?, prior_tz=? WHERE name=?', (x, y, z, name))");
                sb.AppendLine("conn.commit()");
                sb.AppendLine("conn.close()");
                File.WriteAllText(pyScript, sb.ToString(), Encoding.UTF8);

                // Пробуем стандартный python, либо встроенный python из папки COLMAP
                string colmapDir = Path.GetDirectoryName(AppSettingsManager.Current.PhotogrammetryExePath) ?? "";
                string embeddedPy = Path.Combine(colmapDir, "python", "python.exe");
                string pyExe = File.Exists(embeddedPy) ? embeddedPy : "python";
                RunProcessSync(pyExe, $"\"{pyScript}\"");
            }
            catch { }
        }

        private static (bool Success, string Message) ReconstructFromMediaList(
            FieldMediaItem[] frames,
            string workDir,
            ProgressCallback? onProgress = null)
        {
            string configuredColmapPath = AppSettingsManager.Current.PhotogrammetryExePath;
            string exePath = ResolveColmapExecutable(configuredColmapPath);
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return (false, "Не найден COLMAP. Укажите путь к установленному COLMAP.bat или colmap.exe в Настройках.");

            var existing = frames.Where(m => File.Exists(m.FilePath))
                .OrderBy(m => ReadExifCaptureTime(m.FilePath))
                .ToArray();
            if (existing.Length < 3)
                return (false, "В полигоне меньше 3 кадров.");

            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
                string imgDir = Path.Combine(workDir, "images");
                string sparseDir = Path.Combine(workDir, "sparse");
                string txtDir = Path.Combine(workDir, "sparse_txt");
                string dbPath = Path.Combine(workDir, "database.db");
                Directory.CreateDirectory(imgDir);
                Directory.CreateDirectory(sparseDir);
                Directory.CreateDirectory(txtDir);

                onProgress?.Invoke("Чтение телеметрии БПЛА и определение рабочего эшелона высоты...");
                var preList = new ArrayList();
                int skippedSky = 0;

                foreach (var item in existing)
                {
                    if (_cancelRequested) return (false, "Остановлено.");
                    var xmp = ReadDjiXmpFromJpeg(item.FilePath);
                    using var srcBmp = SKBitmap.Decode(item.FilePath);
                    if (srcBmp == null) continue;

                    if (IsHorizonOrSkyFrame(srcBmp, xmp))
                    {
                        skippedSky++;
                        continue;
                    }

                    double cx = item.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double cy = item.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                    double alt = xmp.HasXmp ? xmp.RelativeAltM : (item.AltitudeM > 1.0 ? item.AltitudeM : 85.0);
                    preList.Add((Item: item, Xmp: xmp, Cx: cx, Cy: cy, Alt: alt));
                }

                var candidates = ((FieldMediaItem Item, DjiXmpTelemetry Xmp, double Cx, double Cy, double Alt)[])preList.ToArray(
                    typeof((FieldMediaItem Item, DjiXmpTelemetry Xmp, double Cx, double Cy, double Alt)));

                if (candidates.Length < 3)
                    return (false, $"После отсева косых кадров ({skippedSky} шт.) осталось меньше 3 надир-снимков.");

                var bins = new Hashtable();
                int bestBin = 0, bestBinCount = 0;
                foreach (var c in candidates)
                {
                    int bin = (int)Math.Round(c.Alt / 5.0);
                    int cnt = bins.ContainsKey(bin) ? (int)bins[bin]! + 1 : 1;
                    bins[bin] = cnt;
                    if (cnt > bestBinCount) { bestBinCount = cnt; bestBin = bin; }
                }
                double modalAlt = bestBin * 5.0;

                double toleranceM = 8.0;
                int inBandCount = candidates.Count(c => Math.Abs(c.Alt - modalAlt) <= toleranceM);
                double minAllowedAlt = inBandCount >= candidates.Length * 0.65
                    ? (modalAlt - toleranceM)
                    : candidates.Select(c => c.Alt).OrderBy(a => a).ElementAt((int)(candidates.Length * 0.15));

                var mskCameras = new Hashtable(StringComparer.OrdinalIgnoreCase);
                int idx = 1;
                int skippedClimb = 0;

                foreach (var cand in candidates)
                {
                    if (_cancelRequested) return (false, "Остановлено.");
                    if (cand.Alt < minAllowedAlt)
                    {
                        skippedClimb++;
                        continue;
                    }

                    using var srcBmp = SKBitmap.Decode(cand.Item.FilePath);
                    if (srcBmp == null) continue;

                    int targetW = Math.Min(1800, srcBmp.Width);
                    int targetH = (int)Math.Round(srcBmp.Height * ((double)targetW / srcBmp.Width));
                    using var resized = srcBmp.Resize(new SKImageInfo(targetW, targetH), SKSamplingOptions.Default);
                    if (resized == null) continue;

                    string outName = $"frame_{idx:D4}.jpg";
                    using (var img = SKImage.FromBitmap(resized))
                    using (var data = img.Encode(SKEncodedImageFormat.Jpeg, 92))
                    using (var fs = File.OpenWrite(Path.Combine(imgDir, outName)))
                        data.SaveTo(fs);

                    mskCameras[outName] = new CameraMskMeta
                    {
                        X = cand.Cx,
                        Y = cand.Cy,
                        Alt = cand.Alt,
                        YawDeg = cand.Xmp.GimbalYawDeg,
                        HasXmp = cand.Xmp.HasXmp
                    };
                    idx++;
                }

                if (mskCameras.Count < 3)
                    return (false, $"После отсева кадров взлёта/снижения ({skippedClimb} шт.) осталось меньше 3 кадров.");

                onProgress?.Invoke($"COLMAP [1/3]: поиск ключевых точек на {mskCameras.Count} кадрах...");
                var r1 = RunProcessSync(exePath, $"feature_extractor --database_path \"{dbPath}\" --image_path \"{imgDir}\" --ImageReader.single_camera 1");
                if (!r1.Ok) return (false, $"Ошибка COLMAP feature_extractor:\n{r1.Log}");

                WriteMskCoordsToColmapDb(dbPath, mskCameras);

                if (_cancelRequested) return (false, "Остановлено.");
                onProgress?.Invoke("COLMAP [2/3]: пространственная связка всех параллельных галсов (spatial_matcher 110 м)...");
                var r2 = RunProcessSync(exePath, $"spatial_matcher --database_path \"{dbPath}\" --SpatialMatching.is_gps 0 --SpatialMatching.max_distance 110 --SpatialMatching.max_num_neighbors 35");
                if (!r2.Ok)
                    r2 = RunProcessSync(exePath, $"sequential_matcher --database_path \"{dbPath}\" --SequentialMatching.overlap 25 --SequentialMatching.quadratic_overlap 1");
                if (!r2.Ok) return (false, $"Ошибка COLMAP matcher:\n{r2.Log}");

                if (_cancelRequested) return (false, "Остановлено.");
                onProgress?.Invoke("COLMAP [3/3]: уравнивание всех галсов и построение 3D-облака (Bundle Adjustment)...");
                var r3 = RunProcessSync(exePath, $"mapper --database_path \"{dbPath}\" --image_path \"{imgDir}\" --output_path \"{sparseDir}\"");

                var modelSubDir = Directory.GetDirectories(sparseDir)
                    .OrderByDescending(d => File.Exists(Path.Combine(d, "images.bin")) ? new FileInfo(Path.Combine(d, "images.bin")).Length : 0)
                    .FirstOrDefault();
                if (modelSubDir == null)
                    return (false, "Модель камер не сформирована.");

                RunProcessSync(exePath, $"model_converter --input_path \"{modelSubDir}\" --output_path \"{txtDir}\" --output_type TXT");

                onProgress?.Invoke("Построение ЦМР и плавное ортотрансформирование без швов (Feather Blending)...");
                bool baked = RenderTrueOrthoByDemAndMatrices(imgDir, txtDir, mskCameras);
                string tieNote = LastGcpUsed > 0
                    ? $"; автопривязка по съёмке: {LastGcpUsed} из {LastGcpFound} точек, сдвиг ΔE={LastGcpShiftE:F2} м, ΔN={LastGcpShiftN:F2} м, СКО={LastGcpRmsM:F2} м"
                    : $"; точки съёмки не совпали с облаком (найдено {LastGcpFound}) — посадка только по GPS";
                return baked
                    ? (true, $"Рельефный ортофотоплан МСК-25 сшит по всем галсам из {mskCameras.Count} кадров (отсеяно косых: {skippedSky}, взлёт/снижение: {skippedClimb}{tieNote})!") : (false, "Не удалось построить ортопроекцию.");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка сшивки: {ex.Message}");
            }
        }


        private sealed class ColmapCamMatrix
        {
            public string FileName = string.Empty;
            public double R00, R01, R02, Tx;
            public double R10, R11, R12, Ty;
            public double R20, R21, R22, Tz;
            public double Cx, Cy, Cz;
            public double MskE, MskN, Alt;
            public double CenterE, CenterN, Pad;
        }

        private static unsafe bool RenderTrueOrthoByDemAndMatrices(
            string imgDir,
            string txtDir,
            Hashtable mskCameras)
        {
            string imgsFile = Path.Combine(txtDir, "images.txt");
            string camsFile = Path.Combine(txtDir, "cameras.txt");
            string ptsFile = Path.Combine(txtDir, "points3D.txt");
            if (!File.Exists(imgsFile) || !File.Exists(camsFile)) return false;

            double focalPx = 1400.0, camW = 1800.0, camH = 1350.0, cx0 = 900.0, cy0 = 675.0;
            foreach (var line in File.ReadLines(camsFile))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 5 &&
                    double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double w) &&
                    double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double h) &&
                    double.TryParse(p[4], NumberStyles.Any, CultureInfo.InvariantCulture, out double f))
                {
                    camW = w; camH = h; focalPx = f;
                    cx0 = p.Length >= 6 && double.TryParse(p[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double px) ? px : w * 0.5;
                    cy0 = p.Length >= 7 && double.TryParse(p[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double py) ? py : h * 0.5;
                    break;
                }
            }

            var camList = new List<ColmapCamMatrix>();
            var imgLines = File.ReadLines(imgsFile).Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#")).ToArray();
            for (int i = 0; i < imgLines.Length; i += 2)
            {
                var p = imgLines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 10 &&
                    double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double qw) &&
                    double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double qx) &&
                    double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double qy) &&
                    double.TryParse(p[4], NumberStyles.Any, CultureInfo.InvariantCulture, out double qz) &&
                    double.TryParse(p[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double tx) &&
                    double.TryParse(p[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double ty) &&
                    double.TryParse(p[7], NumberStyles.Any, CultureInfo.InvariantCulture, out double tz))
                {
                    string name = Path.GetFileName(p[9]);
                    if (mskCameras[name] is not CameraMskMeta msk) continue;

                    double r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy);
                    double r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx);
                    double r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy);

                    camList.Add(new ColmapCamMatrix
                    {
                        FileName = name,
                        R00 = r00, R01 = r01, R02 = r02, Tx = tx,
                        R10 = r10, R11 = r11, R12 = r12, Ty = ty,
                        R20 = r20, R21 = r21, R22 = r22, Tz = tz,
                        Cx = -(r00 * tx + r10 * ty + r20 * tz),
                        Cy = -(r01 * tx + r11 * ty + r21 * tz),
                        Cz = -(r02 * tx + r12 * ty + r22 * tz),
                        MskE = msk.X,
                        MskN = msk.Y,
                        Alt = msk.Alt
                    });
                }
            }

            var cams = camList.ToArray();
            if (cams.Length < 2) return false;

            double optX = cams.Sum(c => c.R20);
            double optY = cams.Sum(c => c.R21);
            double optZ = cams.Sum(c => c.R22);
            int upAxis = (Math.Abs(optY) >= Math.Abs(optX) && Math.Abs(optY) >= Math.Abs(optZ)) ? 1
                       : (Math.Abs(optZ) >= Math.Abs(optX) ? 2 : 0);

            double bestMag = -1.0;
            double scale = 1.0, cosA = 1.0, sinA = 0.0, cMean1 = 0, cMean2 = 0, mMeanE = 0, mMeanN = 0;
            int bestSign2 = 1;

            foreach (int sign2 in new[] { 1, -1 })
            {
                double H1(ColmapCamMatrix c) => upAxis == 0 ? c.Cy : c.Cx;
                double H2(ColmapCamMatrix c) => sign2 * (upAxis == 1 ? c.Cz : (upAxis == 2 ? c.Cy : c.Cz));

                double cm1 = cams.Average(H1), cm2 = cams.Average(H2);
                double me = cams.Average(c => c.MskE), mn = cams.Average(c => c.MskN);
                double nc = 0, ns = 0, dnSum = 0;
                foreach (var c in cams)
                {
                    double ux = H1(c) - cm1, uy = H2(c) - cm2;
                    double de = c.MskE - me, dn = c.MskN - mn;
                    nc += ux * de + uy * dn;
                    ns += ux * dn - uy * de;
                    dnSum += ux * ux + uy * uy;
                }
                double m = Math.Sqrt(nc * nc + ns * ns);
                if (m > bestMag && dnSum > 1e-6)
                {
                    bestMag = m;
                    bestSign2 = sign2;
                    cMean1 = cm1; cMean2 = cm2; mMeanE = me; mMeanN = mn;
                    scale = Math.Clamp(m / dnSum, 0.05, 500.0);
                    cosA = nc / m;
                    sinA = ns / m;
                }
            }

            double GetUp(ColmapCamMatrix c) => upAxis == 1 ? c.Cy : (upAxis == 2 ? c.Cz : c.Cx);
            double gcpDx = 0.0, gcpDy = 0.0;

            (double E, double N) ColmapToMsk(double wx, double wy, double wz)
            {
                double h1 = upAxis == 0 ? wy : wx;
                double h2 = bestSign2 * (upAxis == 1 ? wz : (upAxis == 2 ? wy : wz));
                double ux = h1 - cMean1, uy = h2 - cMean2;
                return (mMeanE + scale * (ux * cosA - uy * sinA) + gcpDx,
                        mMeanN + scale * (ux * sinA + uy * cosA) + gcpDy);
            }

            (double Wx, double Wy, double Wz) MskAndUpToColmap(double e, double n, double upCoord)
            {
                e -= gcpDx;
                n -= gcpDy;
                double de = (e - mMeanE) / scale, dn = (n - mMeanN) / scale;
                double h1 = cMean1 + (de * cosA + dn * sinA);
                double h2 = bestSign2 * (cMean2 + (-de * sinA + dn * cosA));
                if (upAxis == 1) return (h1, upCoord, h2);
                if (upAxis == 2) return (h1, h2, upCoord);
                return (upCoord, h1, h2);
            }

            var pts3D = new List<(double E, double N, double Up)>(65536);
            double defaultUp = cams.Average(c =>
            {
                double optVal = upAxis == 1 ? c.R21 : (upAxis == 2 ? c.R22 : c.R20);
                return GetUp(c) + (optVal >= 0 ? 1.0 : -1.0) * (c.Alt / scale);
            });

            if (File.Exists(ptsFile))
            {
                foreach (var line in File.ReadLines(ptsFile))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 4 &&
                        double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double px) &&
                        double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double py) &&
                        double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double pz))
                    {
                        var (pe, pn) = ColmapToMsk(px, py, pz);
                        double pUp = upAxis == 1 ? py : (upAxis == 2 ? pz : px);
                        pts3D.Add((pe, pn, pUp));
                    }
                }
            }

            var terrainPts = pts3D.ToArray();

            int gcpFound = DxfControlPoints.Count;
            int gcpUsed = 0;
            double gcpRms = 0.0;
            if (DxfControlPoints.Count > 0 && terrainPts.Length > 0)
            {
                var resE = new List<double>(256);
                var resN = new List<double>(256);
                const double searchD2 = 1600.0;

                foreach (var cp in DxfControlPoints)
                {
                    if (cp.Z < -100.0 || cp.Z > 2000.0) continue;
                    double bestD2 = searchD2;
                    int bestI = -1;
                    for (int i = 0; i < terrainPts.Length; i++)
                    {
                        double dx = terrainPts[i].E - cp.E, dy = terrainPts[i].N - cp.N;
                        double d2 = dx * dx + dy * dy;
                        if (d2 < bestD2) { bestD2 = d2; bestI = i; }
                    }
                    if (bestI >= 0)
                    {
                        resE.Add(terrainPts[bestI].E - cp.E);
                        resN.Add(terrainPts[bestI].N - cp.N);
                    }
                }

                if (resE.Count >= 3)
                {
                    resE.Sort();
                    resN.Sort();
                    gcpDx = -resE[resE.Count / 2];
                    gcpDy = -resN[resN.Count / 2];
                    gcpUsed = resE.Count;

                    double errSum = 0.0;
                    for (int i = 0; i < resE.Count; i++)
                    {
                        double de = resE[i] + gcpDx, dn = resN[i] + gcpDy;
                        errSum += de * de + dn * dn;
                    }
                    gcpRms = Math.Sqrt(errSum / resE.Count);

                    for (int i = 0; i < terrainPts.Length; i++)
                        terrainPts[i] = (terrainPts[i].E + gcpDx, terrainPts[i].N + gcpDy, terrainPts[i].Up);
                }
            }
            LastGcpFound = gcpFound;
            LastGcpUsed = gcpUsed;
            LastGcpShiftE = gcpDx;
            LastGcpShiftN = gcpDy;
            LastGcpRmsM = gcpRms;

            double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
            foreach (var c in cams)
            {
                var (ce, cn) = ColmapToMsk(c.Cx, c.Cy, c.Cz);
                double pad = Math.Max(45.0, c.Alt * 0.75);
                c.CenterE = ce;
                c.CenterN = cn;
                c.Pad = pad;
                minE = Math.Min(minE, ce - pad); maxE = Math.Max(maxE, ce + pad);
                minN = Math.Min(minN, cn - pad); maxN = Math.Max(maxN, cn + pad);
            }
            if (maxE <= minE || maxN <= minN) return false;

            int outW = 4000;
            int outH = Math.Clamp((int)Math.Round(outW * ((maxN - minN) / (maxE - minE))), 1000, 4000);
            double pxSize = (maxE - minE) / outW;

            const double bucketSize = 25.0;
            var spatialBuckets = new Dictionary<(int BX, int BY), List<(double E, double N, double Up)>>();
            for (int i = 0; i < terrainPts.Length; i++)
            {
                var tp = terrainPts[i];
                var key = ((int)Math.Floor(tp.E / bucketSize), (int)Math.Floor(tp.N / bucketSize));
                if (!spatialBuckets.TryGetValue(key, out var list))
                {
                    list = new List<(double, double, double)>(32);
                    spatialBuckets[key] = list;
                }
                list.Add(tp);
            }

            int gridStep = 4;
            int gw = (outW / gridStep) + 2;
            int gh = (outH / gridStep) + 2;
            var demUp = new double[gw, gh];
            double optSignSum = cams.Sum(c => upAxis == 1 ? c.R21 : (upAxis == 2 ? c.R22 : c.R20));
            double downDir = optSignSum >= 0 ? 1.0 : -1.0;
            System.Threading.Tasks.Parallel.For(0, gh, gy =>
            {
                double n = maxN - gy * gridStep * pxSize;
                int byCenter = (int)Math.Floor(n / bucketSize);
                for (int gx = 0; gx < gw; gx++)
                {
                    double e = minE + gx * gridStep * pxSize;
                    if (terrainPts.Length == 0) { demUp[gx, gy] = defaultUp; continue; }
                    int bxCenter = (int)Math.Floor(e / bucketSize);
                    double wSum = 0, zSum = 0;
                    for (int dxB = -1; dxB <= 1; dxB++)
                    {
                        for (int dyB = -1; dyB <= 1; dyB++)
                        {
                            if (!spatialBuckets.TryGetValue((bxCenter + dxB, byCenter + dyB), out var list)) continue;
                            for (int k = 0; k < list.Count; k++)
                            {
                                var tp = list[k];
                                double dx = tp.E - e, dy = tp.N - n;
                                double d2 = dx * dx + dy * dy;
                                if (d2 < 484.0)
                                {
                                    double w = 1.0 / (d2 + 1.5);
                                    wSum += w; zSum += w * tp.Up;
                                }
                            }
                        }
                    }
                    if (wSum > 0)
                    {
                        demUp[gx, gy] = zSum / wSum;
                    }
                    else
                    {
                        for (int dxB = -3; dxB <= 3; dxB++)
                        {
                            for (int dyB = -3; dyB <= 3; dyB++)
                            {
                                if (!spatialBuckets.TryGetValue((bxCenter + dxB, byCenter + dyB), out var list)) continue;
                                for (int k = 0; k < list.Count; k++)
                                {
                                    var tp = list[k];
                                    double dx = tp.E - e, dy = tp.N - n;
                                    double d2 = dx * dx + dy * dy;
                                    if (d2 < 4225.0)
                                    {
                                        double w = 1.0 / (d2 + 25.0);
                                        wSum += w; zSum += w * tp.Up;
                                    }
                                }
                            }
                        }
                        demUp[gx, gy] = wSum > 0 ? (zSum / wSum) : defaultUp;
                    }
                }
            });

            double SampleDemUp(double e, double n)
            {
                double fxAll = (e - minE) / (gridStep * pxSize);
                double fyAll = (maxN - n) / (gridStep * pxSize);
                int gx0 = Math.Clamp((int)fxAll, 0, gw - 2);
                int gy0 = Math.Clamp((int)fyAll, 0, gh - 2);
                double fx = Math.Clamp(fxAll - gx0, 0.0, 1.0);
                double fy = Math.Clamp(fyAll - gy0, 0.0, 1.0);
                double zTop = demUp[gx0, gy0] * (1.0 - fx) + demUp[gx0 + 1, gy0] * fx;
                double zBot = demUp[gx0, gy0 + 1] * (1.0 - fx) + demUp[gx0 + 1, gy0 + 1] * fx;
                return zTop * (1.0 - fy) + zBot * fy;
            }

            bool IsRayOccluded(double e, double n, double groundUp, ColmapCamMatrix cam)
            {
                double camUp = GetUp(cam);
                double thresh = 2.5 / Math.Max(0.1, scale);
                for (int step = 1; step <= 4; step++)
                {
                    double t = step * 0.18;
                    double se = e + (cam.CenterE - e) * t;
                    double sn = n + (cam.CenterN - n) * t;
                    double rayUp = groundUp + (camUp - groundUp) * t;
                    double surfUp = SampleDemUp(se, sn);
                    double protrusion = downDir > 0 ? (rayUp - surfUp) : (surfUp - rayUp);
                    if (protrusion > thresh) return true;
                }
                return false;
            }

            var bitmaps = new SKBitmap?[cams.Length];
            var camPtrs = new uint*[cams.Length];
            var camWidths = new int[cams.Length];
            var camHeights = new int[cams.Length];
            var orthoBmp = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            orthoBmp.Erase(SKColors.Transparent);
            try
            {
                for (int i = 0; i < cams.Length; i++)
                {
                    string fullPath = Path.Combine(imgDir, cams[i].FileName);
                    if (!File.Exists(fullPath)) continue;
                    var bmp = SKBitmap.Decode(fullPath);
                    if (bmp != null)
                    {
                        bitmaps[i] = bmp;
                        camPtrs[i] = (uint*)bmp.GetPixels().ToPointer();
                        camWidths[i] = bmp.Width;
                        camHeights[i] = bmp.Height;
                    }
                }
                uint* dstBasePtr = (uint*)orthoBmp.GetPixels().ToPointer();
                System.Threading.Tasks.Parallel.For(0, outH, py =>
                {
                    double n = maxN - py * pxSize;
                    uint* dstRow = dstBasePtr + py * outW;
                    for (int px = 0; px < outW; px++)
                    {
                        double e = minE + px * pxSize;
                        double upCoord = SampleDemUp(e, n);
                        var (wx, wy, wz) = MskAndUpToColmap(e, n, upCoord);
                        double sumR = 0, sumG = 0, sumB = 0, sumWeight = 0;
                        for (int idxC = 0; idxC < cams.Length; idxC++)
                        {
                            uint* srcPtr = camPtrs[idxC];
                            if (srcPtr == null) continue;
                            var cam = cams[idxC];
                            double dCenter = Hypot(e - cam.CenterE, n - cam.CenterN);
                            if (dCenter > cam.Pad * 1.45) continue;
                            double xc = cam.R00 * wx + cam.R01 * wy + cam.R02 * wz + cam.Tx;
                            double yc = cam.R10 * wx + cam.R11 * wy + cam.R12 * wz + cam.Ty;
                            double zc = cam.R20 * wx + cam.R21 * wy + cam.R22 * wz + cam.Tz;
                            if (zc <= 0.1) continue;
                            double u = focalPx * (xc / zc) + cx0;
                            double v = focalPx * (yc / zc) + cy0;
                            int cw = camWidths[idxC];
                            int ch = camHeights[idxC];
                            double marginX = cw * 0.04;
                            double marginY = ch * 0.04;
                            if (u >= marginX && u < cw - marginX - 1 && v >= marginY && v < ch - marginY - 1)
                            {
                                if (IsRayOccluded(e, n, upCoord, cam)) continue;
                                double nx = Math.Abs(u - cx0) / (cw * 0.5);
                                double ny = Math.Abs(v - cy0) / (ch * 0.5);
                                double edgeFactor = Math.Max(0.02, (1.0 - nx * nx) * (1.0 - ny * ny));
                                double weight = edgeFactor * edgeFactor;
                                int u0 = (int)u, v0 = (int)v;
                                double du = u - u0, dv = v - v0;
                                double idu = 1.0 - du, idv = 1.0 - dv;
                                uint p00 = srcPtr[v0 * cw + u0];
                                uint p10 = srcPtr[v0 * cw + u0 + 1];
                                uint p01 = srcPtr[(v0 + 1) * cw + u0];
                                uint p11 = srcPtr[(v0 + 1) * cw + u0 + 1];
                                double w00 = idu * idv, w10 = du * idv, w01 = idu * dv, w11 = du * dv;
                                double b = ((p00 & 0xFF) * w00 + (p10 & 0xFF) * w10 + (p01 & 0xFF) * w01 + (p11 & 0xFF) * w11);
                                double g = (((p00 >> 8) & 0xFF) * w00 + ((p10 >> 8) & 0xFF) * w10 + ((p01 >> 8) & 0xFF) * w01 + ((p11 >> 8) & 0xFF) * w11);
                                double r = (((p00 >> 16) & 0xFF) * w00 + ((p10 >> 16) & 0xFF) * w10 + ((p01 >> 16) & 0xFF) * w01 + ((p11 >> 16) & 0xFF) * w11);
                                sumR += r * weight;
                                sumG += g * weight;
                                sumB += b * weight;
                                sumWeight += weight;
                            }
                        }
                        if (sumWeight > 0)
                        {
                            uint rr = (uint)Math.Clamp(sumR / sumWeight, 0, 255);
                            uint gg = (uint)Math.Clamp(sumG / sumWeight, 0, 255);
                            uint bb = (uint)Math.Clamp(sumB / sumWeight, 0, 255);
                            dstRow[px] = 0xFF000000u | (rr << 16) | (gg << 8) | bb;
                        }
                    }
                });
            }
            finally
            {
                for (int i = 0; i < bitmaps.Length; i++)
                    bitmaps[i]?.Dispose();
            }

            string permDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ExpertNormCAD_ГотовыеОртофото");
            Directory.CreateDirectory(permDir);
            string baseName = $"ortho_msk25_{DateTime.Now:yyyyMMdd_HHmmss}";
            string pngPath = Path.Combine(permDir, $"{baseName}.png");
            using (var img = SKImage.FromBitmap(orthoBmp))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 95))
            using (var fs = File.OpenWrite(pngPath))
                data.SaveTo(fs);
            File.WriteAllLines(Path.ChangeExtension(pngPath, ".pgw"), new[]
            {
                pxSize.ToString(CultureInfo.InvariantCulture), "0.0", "0.0",
                (-pxSize).ToString(CultureInfo.InvariantCulture),
                minE.ToString(CultureInfo.InvariantCulture),
                maxN.ToString(CultureInfo.InvariantCulture)
            });
            char q = '"';
            File.WriteAllLines(Path.ChangeExtension(pngPath, ".tab"), new[]
            {
                "!table", "!version 300", "!charset WindowsCyrillic", "",
                "Definition Table",
                $"  File {q}{baseName}.png{q}",
                $"  Type {q}RASTER{q}",
                $"  ({minE.ToString("F3", CultureInfo.InvariantCulture)},{maxN.ToString("F3", CultureInfo.InvariantCulture)}) (0,0) Label {q}СЗ{q},",
                $"  ({maxE.ToString("F3", CultureInfo.InvariantCulture)},{maxN.ToString("F3", CultureInfo.InvariantCulture)}) ({outW},0) Label {q}СВ{q},",
                $"  ({maxE.ToString("F3", CultureInfo.InvariantCulture)},{minN.ToString("F3", CultureInfo.InvariantCulture)}) ({outW},{outH}) Label {q}ЮВ{q},",
                $"  ({minE.ToString("F3", CultureInfo.InvariantCulture)},{minN.ToString("F3", CultureInfo.InvariantCulture)}) (0,{outH}) Label {q}ЮЗ{q}",
                $"  CoordSys NonEarth Units {q}m{q}",
                $"  Units {q}m{q}"
            });
            double spanMskE = maxE - minE;
            double spanMskN = maxN - minN;
            File.WriteAllLines(Path.ChangeExtension(pngPath, ".dxf"), new[]
            {
                "0", "SECTION", "2", "HEADER", "9", "$INSUNITS", "70", "6", "0", "ENDSEC",
                "0", "SECTION", "2", "ENTITIES",
                "0", "IMAGE", "8", "Ортофото_БПЛА_МСК25",
                "10", minE.ToString("F4", CultureInfo.InvariantCulture),
                "20", minN.ToString("F4", CultureInfo.InvariantCulture),
                "30", "0.0",
                "11", (spanMskE / outW).ToString("F8", CultureInfo.InvariantCulture),
                "21", "0.0", "31", "0.0",
                "12", "0.0",
                "22", (spanMskN / outH).ToString("F8", CultureInfo.InvariantCulture),
                "32", "0.0",
                "13", outW.ToString(CultureInfo.InvariantCulture),
                "23", outH.ToString(CultureInfo.InvariantCulture),
                "340", "1F", "70", "7",
                "0", "ENDSEC",
                "0", "SECTION", "2", "OBJECTS",
                "0", "IMAGEDEF", "5", "1F",
                "1", $"{baseName}.png",
                "10", outW.ToString(CultureInfo.InvariantCulture),
                "20", outH.ToString(CultureInfo.InvariantCulture),
                "0", "ENDSEC", "0", "EOF"
            });
            var layer = GeoAndRasterEngine.LoadOrthophotoWithWorldFile(pngPath);
            if (layer != null) BakedOrthophotos.Add(layer);
            HighResTerrainTexture?.Dispose();
            HighResTerrainTexture = orthoBmp;
            TerrainTextureBounds = (minE, maxE, minN, maxN);
            return true;
        }
        public static bool BuildRealPhotoTextureFromDxfAndDrones(UnifiedProjectModel project)
        {
            return HighResTerrainTexture != null;
        }

        private static string ResolveColmapExecutable(string? configuredPath)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
                return string.Empty;

            string fullPath;
            try { fullPath = Path.GetFullPath(configuredPath.Trim().Trim('"')); }
            catch { return string.Empty; }

            if (!File.Exists(fullPath))
                return string.Empty;

            string extension = Path.GetExtension(fullPath);
            if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
                string[] adjacentExecutables =
                {
                    Path.Combine(directory, "bin", "colmap.exe"),
                    Path.Combine(directory, "colmap.exe")
                };
                string? executable = adjacentExecutables.FirstOrDefault(File.Exists);
                // Prefer the native CLI beside its DLLs; retain the wrapper as a fallback.
                return executable ?? fullPath;
            }

            return fullPath;
        }

        private static (bool Ok, string Log) RunProcessSync(string exePath, string args)
        {
            if (_cancelRequested) return (false, "Остановлено.");
            bool isCommandScript =
                Path.GetExtension(exePath).Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(exePath).Equals(".cmd", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo
            {
                FileName = isCommandScript
                    ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                    : exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (isCommandScript)
            {
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/s");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add($"\\"{exePath}\\" {args}");
            }
            else
            {
                psi.Arguments = args;
            }
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Не удалось запустить процесс COLMAP.");
            _activeProcess = proc;
            ComputerPerformanceMonitor.RegisterHeavyChild(proc);

            var logLines = new ArrayList();
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    lock (logLines) { logLines.Add(e.Data); if (logLines.Count > 25) logLines.RemoveAt(0); }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    lock (logLines) { logLines.Add(e.Data); if (logLines.Count > 25) logLines.RemoveAt(0); }
            };

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();
            ComputerPerformanceMonitor.UnregisterHeavyChild(proc);
            _activeProcess = null;

            string tail = string.Join("\n", (string[])logLines.ToArray(typeof(string)));
            if (tail.Length > 450) tail = tail.Substring(tail.Length - 450);
            return (proc.ExitCode == 0, tail);
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
