using ExpertNormCAD.Core;
using ExpertNormCAD.Shared;
using SkiaSharp;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Создаёт временный пакет передачи проекта из главного окна в отдельный процесс ScanMergeCAD.
    /// Геометрию раскладывает ScanMergeCAD; этот класс только переносит исходный CAD и тайлы
    /// текущего спутникового провайдера ExpertNormCAD.
    /// </summary>
    public static class ScanMergeTransferEngine
    {
        public static async Task<string> CreateJobAsync(
            string cadSourcePath,
            string projectName,
            double minX,
            double minY,
            double maxX,
            double maxY,
            System.Collections.Generic.IReadOnlyList<ScanMergeBoundaryPoint> boundary,
            bool includeSatellite,
            int requestedZoom)
        {
            if (string.IsNullOrWhiteSpace(cadSourcePath) || !File.Exists(cadSourcePath))
                throw new FileNotFoundException("Исходный DWG/DXF из открытого проекта не найден.", cadSourcePath);

            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss_fff");
            string jobDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ExpertNormCAD", "ScanMergeJobs", stamp);
            Directory.CreateDirectory(jobDirectory);

            string cadDirectory = Path.Combine(jobDirectory, "cad");
            Directory.CreateDirectory(cadDirectory);
            string cadCopy = Path.Combine(cadDirectory, "source" + Path.GetExtension(cadSourcePath).ToLowerInvariant());
            File.Copy(cadSourcePath, cadCopy, overwrite: true);

            var manifest = new ScanMergeJobManifest
            {
                ProjectName = string.IsNullOrWhiteSpace(projectName) ? Path.GetFileNameWithoutExtension(cadSourcePath) : projectName,
                CadFile = cadCopy,
                WorldMinX = minX,
                WorldMinY = minY,
                WorldMaxX = maxX,
                WorldMaxY = maxY,
                Boundary = boundary?.ToList() ?? new()
            };

            if (includeSatellite && GeoAndRasterEngine.IsSatelliteEnabled)
            {
                var provider = GeoAndRasterEngine.CurrentProvider;
                var providerShift = GeoAndRasterEngine.GetCurrentProviderShift();
                double shiftE = GeoAndRasterEngine.MskParams.UserShiftE + providerShift.ShiftE;
                double shiftN = GeoAndRasterEngine.MskParams.UserShiftN + providerShift.ShiftN;

                var geoCorners = new[]
                {
                    GeoAndRasterEngine.Msk25ToWgs84(minX - shiftE, minY - shiftN),
                    GeoAndRasterEngine.Msk25ToWgs84(minX - shiftE, maxY - shiftN),
                    GeoAndRasterEngine.Msk25ToWgs84(maxX - shiftE, minY - shiftN),
                    GeoAndRasterEngine.Msk25ToWgs84(maxX - shiftE, maxY - shiftN)
                };
                if (geoCorners.Any(p => double.IsNaN(p.Lat) || double.IsNaN(p.Lon)))
                    throw new InvalidOperationException("Не удалось преобразовать границы проекта в WGS-84 для передачи спутниковой подложки.");

                int zoom = Math.Clamp(requestedZoom, 10, 21);
                int x0, x1, y0, y1;
                void CalculateTileRange(int z)
                {
                    var indices = geoCorners.Select(p => GeoAndRasterEngine.LatLonToTile(p.Lat, p.Lon, z)).ToList();
                    int maxTile = (1 << z) - 1;
                    x0 = Math.Clamp((int)Math.Floor(indices.Min(p => p.TileX)), 0, maxTile);
                    x1 = Math.Clamp((int)Math.Floor(indices.Max(p => p.TileX)), 0, maxTile);
                    y0 = Math.Clamp((int)Math.Floor(indices.Min(p => p.TileY)), 0, maxTile);
                    y1 = Math.Clamp((int)Math.Floor(indices.Max(p => p.TileY)), 0, maxTile);
                }

                CalculateTileRange(zoom);
                while ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > 500 && zoom > 10)
                {
                    zoom--;
                    CalculateTileRange(zoom);
                }

                string imageryDirectory = Path.Combine(jobDirectory, "imagery");
                Directory.CreateDirectory(imageryDirectory);
                var package = new ScanMergeSatellitePackage
                {
                    Provider = provider.ToString(),
                    Zoom = zoom,
                    SourceDescription = $"ExpertNormCAD / {provider} / zoom {zoom}"
                };

                int total = (x1 - x0 + 1) * (y1 - y0 + 1);
                int completed = 0;
                int missing = 0;

                // Важно: проходим ВСЕ X/Y-ячейки без пропуска рядов.
                for (int tx = x0; tx <= x1; tx++)
                {
                    for (int ty = y0; ty <= y1; ty++)
                    {
                        var bitmap = await GeoAndRasterEngine.GetSatelliteTileAsync(zoom, tx, ty);
                        completed++;
                        if (bitmap == null)
                        {
                            missing++;
                            continue;
                        }

                        string fileName = $"z{zoom}_{tx}_{ty}.png";
                        string fullPath = Path.Combine(imageryDirectory, fileName);
                        using (var image = SKImage.FromBitmap(bitmap))
                        using (var data = image.Encode(SKEncodedImageFormat.Png, 92))
                        using (var output = File.Create(fullPath))
                            data.SaveTo(output);

                        var nw = GeoAndRasterEngine.TileToLatLon(tx, ty, zoom);
                        var se = GeoAndRasterEngine.TileToLatLon(tx + 1, ty + 1, zoom);
                        var cadNw = GeoAndRasterEngine.Wgs84ToMsk25(nw.Lat, nw.Lon);
                        var cadSe = GeoAndRasterEngine.Wgs84ToMsk25(se.Lat, se.Lon);
                        package.Tiles.Add(new ScanMergeSatelliteTile
                        {
                            RelativePath = Path.Combine("imagery", fileName).Replace('\\', '/'),
                            MinX = Math.Min(cadNw.CadX, cadSe.CadX) + shiftE,
                            MinY = Math.Min(cadNw.CadY, cadSe.CadY) + shiftN,
                            MaxX = Math.Max(cadNw.CadX, cadSe.CadX) + shiftE,
                            MaxY = Math.Max(cadNw.CadY, cadSe.CadY) + shiftN
                        });
                    }
                }

                if (package.Tiles.Count == 0)
                    throw new InvalidOperationException($"Главное окно не смогло получить ни одного спутникового тайла ({provider}). Проверьте подключение и источник.");

                if (missing > 0)
                    package.SourceDescription += $"; тайлов получено {package.Tiles.Count}/{total}, недоступно {missing}";

                manifest.Satellite = package;
            }

            string manifestPath = Path.Combine(jobDirectory, "scanmerge-job.json");
            var options = new JsonSerializerOptions { WriteIndented = true };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, options));
            return manifestPath;
        }
    }
}
