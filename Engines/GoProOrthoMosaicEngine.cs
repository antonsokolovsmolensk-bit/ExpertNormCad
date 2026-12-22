using ExpertNormCAD.Core;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Автономный конвейер сшивки нарезанных проекций панорам GoPro/Insta360 за один выезд
    /// в единую геопривязанную фотоподложку объекта (МСК-25).
    /// Надирный конвейер БПЛА не затрагивается.
    /// </summary>
    public static partial class GoProOrthoMosaicEngine
    {
        public static (bool Ok, OrthophotoLayer? Ortho, string Message) BuildObjectOrthoFromGoProSession(
            string sessionFolder,
            UnifiedProjectModel project,
            ProgressCallback? onProgress = null)
        {
            if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder))
                return (false, null, "Папка выезда GoPro / Insta360 не найдена.");

            int gpsTracksLoaded = GroundMediaEngine.LoadExternalGpsTracksFromFolder(sessionFolder);
            onProgress?.Invoke($"Поиск панорам 360° (GPX/CSV загружено: {gpsTracksLoaded}) за один выезд и привязка к МСК-25...");

            var sourcePaths = Directory.EnumerateFiles(sessionFolder, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is not (".jpg" or ".jpeg" or ".insp")) return false;
                    string low = Path.GetFileName(f).ToLowerInvariant();
                    if (low.Contains("dji") || low.Contains("ortho_") || low.StartsWith("gopro_ortho_"))
                        return false;
                    try { return new FileInfo(f).Length > 250_000; } catch { return false; }
                })
                .ToList();

            var panos = new List<GroundPanoramaFrame>();
            foreach (string sourcePath in sourcePaths)
            {
                string imagePath = sourcePath;
                if (Path.GetExtension(sourcePath).Equals(".insp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string cacheDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "ConvertedInsta360", Path.GetFileName(sessionFolder));
                        imagePath = Insta360ToGoProPanoConverter.ConvertInspToGoProJpg(sourcePath, cacheDir, true);
                    }
                    catch (Exception ex)
                    {
                        SessionBlackBoxLogger.Log("GoPro", $"Не удалось преобразовать Insta360 .insp {Path.GetFileName(sourcePath)}: {ex.Message}");
                        continue;
                    }
                }

                var meta = GroundMediaEngine.ReadPanoramaOrPhotoMetadata(imagePath, GroundMediaEngine.Tracks);
                if (meta != null && meta.IsEquirectangular360 &&
                    Math.Abs(meta.MskE) > 1000 && Math.Abs(meta.MskN) > 1000)
                    panos.Add(meta);
            }

            SessionBlackBoxLogger.Log("GoPro", $"Объектный мозаичный слой: найдено панорам с координатами {panos.Count} из {sourcePaths.Count}; GPX/CSV-треков загружено {gpsTracksLoaded}.");
            if (panos.Count < 2)
                return (false, null,
                    $"Для геопривязанного объектного плана найдено только {panos.Count} панорам с координатами из {sourcePaths.Count} файлов. GPX/CSV-треков загружено: {gpsTracksLoaded}. Проверьте время съёмки и GPS-трек.");

            // Фильтр строго одного дня выезда
            var dayGroup = panos
                .GroupBy(p => p.CapturedAtUtc.ToLocalTime().Date)
                .OrderByDescending(g => g.Count())
                .First();

            DateTime targetDay = dayGroup.Key;
            var frames = dayGroup.OrderBy(p => p.CapturedAtUtc).ToList();

            // Прореживаем стоянки (шаг не менее 2.5 м)
            var route = new List<GroundPanoramaFrame>();
            foreach (var f in frames)
            {
                if (route.Count == 0)
                {
                    route.Add(f);
                    continue;
                }

                double dx = f.MskE - route[^1].MskE;
                double dy = f.MskN - route[^1].MskN;
                if (Math.Sqrt(dx * dx + dy * dy) >= 2.5)
                    route.Add(f);
            }

            if (route.Count < 2) route = frames.Take(40).ToList();
            if (route.Count > 50)
            {
                int step = (int)Math.Ceiling(route.Count / 50.0);
                route = route.Where((_, idx) => idx % step == 0).ToList();
            }

            // Габариты единого растра в МСК-25 (буфер ±14 м вокруг каждой точки съёмки)
            const double patchRadiusM = 14.0;
            const double pixelSizeM = 0.08; // 8 см/пиксель

            var (shiftE, shiftN) = FieldMediaEngine.GpsOffsetMsk25;
            double minE = route.Min(p => p.MskE + shiftE) - patchRadiusM;
            double maxE = route.Max(p => p.MskE + shiftE) + patchRadiusM;
            double minN = route.Min(p => p.MskN + shiftN) - patchRadiusM;
            double maxN = route.Max(p => p.MskN + shiftN) + patchRadiusM;

            int outW = Math.Clamp((int)Math.Ceiling((maxE - minE) / pixelSizeM), 256, 8192);
            int outH = Math.Clamp((int)Math.Ceiling((maxN - minN) / pixelSizeM), 256, 8192);
            double actualPxM = Math.Max((maxE - minE) / outW, (maxN - minN) / outH);

            using var accumBgr = new Mat(outH, outW, MatType.CV_32FC3, Scalar.All(0));
            using var accumWeight = new Mat(outH, outW, MatType.CV_32FC1, Scalar.All(0));

            int patchPx = Math.Max(32, (int)Math.Round((patchRadiusM * 2.0) / actualPxM));

            for (int i = 0; i < route.Count; i++)
            {
                var frame = route[i];
                onProgress?.Invoke($"Нарезка 360° и сшивка в план объекта ({i + 1}/{route.Count}): {frame.FileName}...");

                using var patch = ProjectEquirectToTopDownPatch(frame.FilePath, frame.PoseHeadingDeg, patchPx);
                if (patch == null || patch.Empty()) continue;

                double cx = frame.MskE + shiftE;
                double cy = frame.MskN + shiftN;
                int x0 = (int)Math.Round((cx - patchRadiusM - minE) / actualPxM);
                int y0 = (int)Math.Round((maxN - (cy + patchRadiusM)) / actualPxM);

                BlendPatchIntoCanvas(accumBgr, accumWeight, patch, x0, y0);
            }

            onProgress?.Invoke("Финальная нормализация швов и сохранение геопривязки МСК-25 (.pgw)...");

            using var resultBgr = NormalizeMosaicCanvas(accumBgr, accumWeight);
            string outDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "GoPro_Ortho_Msk25");
            Directory.CreateDirectory(outDir);
            string baseName = $"GoPro_Ortho_{targetDay:yyyyMMdd}_{DateTime.Now:HHmmss}";
            string pngPath = Path.Combine(outDir, baseName + ".png");
            string pgwPath = Path.Combine(outDir, baseName + ".pgw");

            Cv2.ImWrite(pngPath, resultBgr);
            File.WriteAllLines(pgwPath, new[]
            {
                actualPxM.ToString("F6", CultureInfo.InvariantCulture),
                "0.0",
                "0.0",
                (-actualPxM).ToString("F6", CultureInfo.InvariantCulture),
                minE.ToString("F4", CultureInfo.InvariantCulture),
                maxN.ToString("F4", CultureInfo.InvariantCulture)
            });

            var ortho = new OrthophotoLayer
            {
                Name = $"[GoPro-План {targetDay:dd.MM.yyyy}] {Path.GetFileName(sessionFolder)}",
                FilePath = pngPath,
                TopLeftX = minE,
                TopLeftY = maxN,
                PixelSizeX = actualPxM,
                PixelSizeY = -actualPxM,
                IsVisible = true
            };

            project.Orthophotos.RemoveAll(o => o.Name.StartsWith("[GoPro-План", StringComparison.Ordinal));
            project.Orthophotos.Add(ortho);

            return (true, ortho, $"Сшит общий снимок объекта GoPro в МСК-25 из {route.Count} панорам ({outW}×{outH} px).");
        }

        /// <summary>
        /// Проецирует 4 перекрывающихся сектора (0°, 90°, 180°, 270° вокруг камеры с наклоном на покрытие)
        /// в единый ориентированный по Северу (МСК-25) плановый патч вокруг точки съёмки.
        /// </summary>
        private static unsafe Mat? ProjectEquirectToTopDownPatch(string equirectPath, double headingDeg, int sizePx)
        {
            using var src = Cv2.ImRead(equirectPath, ImreadModes.Color);
            if (src.Empty() || src.Width < 200 || src.Height < 100) return null;

            var patch = new Mat(sizePx, sizePx, MatType.CV_8UC4, Scalar.All(0));
            int srcW = src.Width;
            int srcH = src.Height;
            int srcStep = (int)src.Step();
            int dstStep = (int)patch.Step();

            byte* sPtr = (byte*)src.Data.ToPointer();
            byte* dPtr = (byte*)patch.Data.ToPointer();

            double yawRad = headingDeg * Math.PI / 180.0;
            double cosH = Math.Cos(yawRad);
            double sinH = Math.Sin(yawRad);
            double half = sizePx * 0.5;
            const double camHeightM = 2.35; // средняя высота камеры (на авто / в руках)

            for (int py = 0; py < sizePx; py++)
            {
                double dy = (half - py) / half; // +1 на север, -1 на юг
                byte* dstRow = dPtr + py * dstStep;

                for (int px = 0; px < sizePx; px++)
                {
                    double dx = (px - half) / half; // +1 на восток, -1 на запад
                    double rNorm = Math.Sqrt(dx * dx + dy * dy);
                    if (rNorm > 1.0) continue; // круговая маска для плавного перекрытия

                    // Поворот из координат МСК-25 в систему координат камеры с учётом курса
                    double worldE = dx * 14.0;
                    double worldN = dy * 14.0;
                    double camRight = worldE * cosH - worldN * sinH;
                    double camFwd = worldE * sinH + worldN * cosH;

                    double horizDist = Math.Sqrt(camRight * camRight + camFwd * camFwd);
                    double theta = Math.Atan2(camRight, camFwd); // азимут [-pi..pi]
                    double phi = -Math.Atan2(camHeightM, Math.Max(0.25, horizDist)); // угол наклона вниз

                    // Отсекаем самую близкую зону под штативом/машиной (r < 1.6 м)
                    if (horizDist < 1.6) continue;

                    int sx = Math.Clamp((int)(((theta + Math.PI) / (2.0 * Math.PI)) * srcW), 0, srcW - 1);
                    int sy = Math.Clamp((int)(((0.5 * Math.PI - phi) / Math.PI) * srcH), 0, srcH - 1);

                    byte* sPx = sPtr + sy * srcStep + sx * 3;
                    byte* dPx = dstRow + px * 4;

                    // Плавное затухание веса к краям круга (Feathering)
                    double fade = Math.Clamp((1.0 - rNorm) * 3.5, 0.0, 1.0);
                    double innerFade = Math.Clamp((horizDist - 1.6) / 1.2, 0.0, 1.0);
                    byte alpha = (byte)(fade * innerFade * 255.0);

                    dPx[0] = sPx[0];
                    dPx[1] = sPx[1];
                    dPx[2] = sPx[2];
                    dPx[3] = alpha;
                }
            }

            return patch;
        }

        private static unsafe void BlendPatchIntoCanvas(Mat accumBgr, Mat accumWeight, Mat patchBgra, int x0, int y0)
        {
            int cw = accumBgr.Width, ch = accumBgr.Height;
            int pw = patchBgra.Width, ph = patchBgra.Height;

            int pStep = (int)patchBgra.Step();
            int bStep = (int)accumBgr.Step();
            int wStep = (int)accumWeight.Step();

            byte* pBase = (byte*)patchBgra.Data.ToPointer();
            byte* bBase = (byte*)accumBgr.Data.ToPointer();
            byte* wBase = (byte*)accumWeight.Data.ToPointer();

            for (int py = 0; py < ph; py++)
            {
                int cy = y0 + py;
                if (cy < 0 || cy >= ch) continue;

                byte* pRow = pBase + py * pStep;
                float* bRow = (float*)(bBase + cy * bStep);
                float* wRow = (float*)(wBase + cy * wStep);

                for (int px = 0; px < pw; px++)
                {
                    int cx = x0 + px;
                    if (cx < 0 || cx >= cw) continue;

                    byte a = pRow[px * 4 + 3];
                    if (a == 0) continue;

                    float w = a / 255.0f;
                    int idx3 = cx * 3;
                    bRow[idx3 + 0] += pRow[px * 4 + 0] * w;
                    bRow[idx3 + 1] += pRow[px * 4 + 1] * w;
                    bRow[idx3 + 2] += pRow[px * 4 + 2] * w;
                    wRow[cx] += w;
                }
            }
        }

        private static unsafe Mat NormalizeMosaicCanvas(Mat accumBgr, Mat accumWeight)
        {
            int w = accumBgr.Width, h = accumBgr.Height;
            var outImg = new Mat(h, w, MatType.CV_8UC3, Scalar.All(0));

            int bStep = (int)accumBgr.Step();
            int wStep = (int)accumWeight.Step();
            int oStep = (int)outImg.Step();

            byte* bBase = (byte*)accumBgr.Data.ToPointer();
            byte* wBase = (byte*)accumWeight.Data.ToPointer();
            byte* oBase = (byte*)outImg.Data.ToPointer();

            for (int y = 0; y < h; y++)
            {
                float* bRow = (float*)(bBase + y * bStep);
                float* wRow = (float*)(wBase + y * wStep);
                byte* oRow = oBase + y * oStep;

                for (int x = 0; x < w; x++)
                {
                    float weight = wRow[x];
                    if (weight <= 0.001f) continue;

                    int idx3 = x * 3;
                    oRow[idx3 + 0] = (byte)Math.Clamp(bRow[idx3 + 0] / weight, 0f, 255f);
                    oRow[idx3 + 1] = (byte)Math.Clamp(bRow[idx3 + 1] / weight, 0f, 255f);
                    oRow[idx3 + 2] = (byte)Math.Clamp(bRow[idx3 + 2] / weight, 0f, 255f);
                }
            }

            return outImg;
        }
    }
}
