using SkiaSharp;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        // Exact IEEE-754 identity avoids merging distinct surveyed XYZ observations.
        // Normalize signed zero because -0.0 and +0.0 represent the same coordinate.
        private static string SurfaceObservationKey(double x, double y, double z, string? source)
        {
            static long Bits(double value) => BitConverter.DoubleToInt64Bits(value == 0d ? 0d : value);
            string semanticSource = (source ?? string.Empty).Trim().ToUpperInvariant();
            return string.Concat(
                Bits(x).ToString("X16", System.Globalization.CultureInfo.InvariantCulture), ":",
                Bits(y).ToString("X16", System.Globalization.CultureInfo.InvariantCulture), ":",
                Bits(z).ToString("X16", System.Globalization.CultureInfo.InvariantCulture), ":",
                semanticSource);
        }

        private readonly ProjectSurfaceModel _projectSurfaceModel = new();
        private DsmDtmBuildResult? _lastSurfaceBuildResult;
        private string _surface3DDisplayMode = "DTM";
        private bool _showHypsometric = true;
        private double _hypsometricIntervalM = 0.5;
        private string _hypsometricPalette = "Topographic";
        private void BtnToggleHypsometric_Click(object sender, RoutedEventArgs e)
        {
            _showHypsometric = !_showHypsometric;
            if (sender is System.Windows.Controls.Button b) b.Content = _showHypsometric ? "🌈 Гипсометрия: ВКЛ" : "🌈 Гипсометрия: ВЫКЛ";
            TxtStatus.Text = _showHypsometric ? "Гипсометрическая окраска включена; исходные XYZ и TIN не изменяются." : "Гипсометрическая окраска выключена.";
            CadCanvas?.InvalidateVisual();
        }
        private void BtnHypsometricStep_Click(object sender, RoutedEventArgs e)
        {
            _hypsometricIntervalM = _hypsometricIntervalM switch { 0.5 => 1.0, 1.0 => 2.0, 2.0 => 5.0, _ => 0.5 };
            if (sender is System.Windows.Controls.Button b) b.Content = "Шаг: " + _hypsometricIntervalM.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " м";
            TxtStatus.Text = "Шаг цветовых классов: " + _hypsometricIntervalM.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " м.";
            CadCanvas?.InvalidateVisual();
        }
        private void BtnHypsometricPalette_Click(object sender, RoutedEventArgs e)
        {
            _hypsometricPalette = _hypsometricPalette switch { "Topographic" => "Blue", "Blue" => "Neutral", _ => "Topographic" };
            string name = _hypsometricPalette == "Blue" ? "синяя" : _hypsometricPalette == "Neutral" ? "нейтральная" : "топографическая";
            if (sender is System.Windows.Controls.Button b) b.Content = "Палитра: " + name;
            TxtStatus.Text = "Палитра гипсометрии: " + name;
            CadCanvas?.InvalidateVisual();
        }
        private void Draw2DHypsometricSurface(SKCanvas canvas)
        {
            if (!_showHypsometric || _project.Is3DViewMode) return;
            var tin = _projectSurfaceModel.DtmTin ?? _terrainResult?.Surface;
            if (tin != null && tin.TriangleCount > 0) DrawHypsometricTin(canvas, tin, 0, 165, true);
        }
        private void DrawHypsometricTin(SKCanvas canvas, TerrainSurface tin, double zOffset, byte alpha, bool drawLegend)
        {
            static List<(double X, double Y, double Z)> ClipHeight(
                List<(double X, double Y, double Z)> polygon, double level, bool keepAbove)
            {
                var output = new List<(double X, double Y, double Z)>(6);
                if (polygon.Count == 0) return output;
                var previous = polygon[polygon.Count - 1];
                bool previousInside = keepAbove ? previous.Z >= level : previous.Z <= level;
                foreach (var current in polygon)
                {
                    bool currentInside = keepAbove ? current.Z >= level : current.Z <= level;
                    if (currentInside != previousInside)
                    {
                        double dz = current.Z - previous.Z;
                        if (Math.Abs(dz) > 1e-12)
                        {
                            double t = Math.Clamp((level - previous.Z) / dz, 0.0, 1.0);
                            output.Add((
                                previous.X + (current.X - previous.X) * t,
                                previous.Y + (current.Y - previous.Y) * t,
                                level));
                        }
                    }
                    if (currentInside) output.Add(current);
                    previous = current;
                    previousInside = currentInside;
                }
                return output;
            }

            var indices = tin.TriangleIndices;
            var points = tin.Points;
            var paths = new System.Collections.Generic.Dictionary<int, SKPath>();
            double step = Math.Clamp(_hypsometricIntervalM, 0.05, 1000.0);
            int firstBand = (int)Math.Floor(tin.MinZ / step);

            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                if ((uint)ia >= (uint)points.Count || (uint)ib >= (uint)points.Count || (uint)ic >= (uint)points.Count) continue;
                var a = points[ia]; var b = points[ib]; var d = points[ic];
                int lowBand = (int)Math.Floor(Math.Min(a.Z, Math.Min(b.Z, d.Z)) / step);
                int highBand = (int)Math.Floor(Math.Max(a.Z, Math.Max(b.Z, d.Z)) / step);

                for (int actualBand = lowBand; actualBand <= highBand; actualBand++)
                {
                    double low = actualBand * step, high = (actualBand + 1) * step;
                    var polygon = new List<(double X, double Y, double Z)>(3)
                    {
                        (a.X, a.Y, a.Z), (b.X, b.Y, b.Z), (d.X, d.Y, d.Z)
                    };
                    polygon = ClipHeight(polygon, low, true);
                    polygon = ClipHeight(polygon, high, false);
                    if (polygon.Count < 3) continue;

                    int band = actualBand - firstBand;
                    if (!paths.TryGetValue(band, out var path)) paths[band] = path = new SKPath();
                    for (int p = 0; p < polygon.Count; p++)
                    {
                        var v = polygon[p];
                        var screen = WorldToScreen(v.X, v.Y, v.Z - zOffset);
                        if (p == 0) path.MoveTo(screen.SX, screen.SY);
                        else path.LineTo(screen.SX, screen.SY);
                    }
                    path.Close();
                }
            }

            foreach (var pair in paths)
            {
                using var paint = new SKPaint
                {
                    Color = HypsometricColorEngine.GetBandColor(pair.Key, tin.MinZ, tin.MaxZ, step, _hypsometricPalette, alpha),
                    Style = SKPaintStyle.Fill, IsAntialias = false
                };
                canvas.DrawPath(pair.Value, paint);
                pair.Value.Dispose();
            }

            if (!drawLegend) return;
            using var bg = new SKPaint { Color = new SKColor(15, 23, 42, 220), Style = SKPaintStyle.Fill };
            using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 11);
            float x = 14, y = 24, sw = 18, sh = 10;
            canvas.DrawRoundRect(new SKRect(x - 7, y - 15, x + 250, y + 34), 5, 5, bg);
            canvas.DrawText("ВЫСОТА · шаг " + step.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " м", x, y, font, txt);
            int totalBands = Math.Max(1, (int)(Math.Floor(tin.MaxZ / step) - Math.Floor(tin.MinZ / step) + 1));
            int swatches = Math.Min(10, totalBands);
            for (int k = 0; k < swatches; k++)
            {
                int representativeBand = swatches == 1 ? 0 : (int)Math.Round(k * (totalBands - 1.0) / (swatches - 1));
                using var swatch = new SKPaint { Color = HypsometricColorEngine.GetBandColor(representativeBand, tin.MinZ, tin.MaxZ, step, _hypsometricPalette, 255) };
                canvas.DrawRect(x + k * (sw + 2), y + 7, sw, sh, swatch);
            }
            canvas.DrawText(tin.MinZ.ToString("F2") + " — " + tin.MaxZ.ToString("F2") + " м", x + swatches * (sw + 2) + 5, y + 16, font, txt);
        }

        /// <summary>
        /// Rebuilds the session surface model after opening an existing project.
        /// Only previously classified observations are reused; Unknown points are never
        /// silently promoted to Ground. Original CAD entities and XYZ remain untouched.
        /// </summary>
        private async Task RestoreLoadedSurfaceModelAsync()
        {
            var observations = _project.SurfaceObservations
                .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z))
                .Select(p => new SurfaceObservation(
                    p.X, p.Y, p.Z,
                    Enum.TryParse<SurfacePointClass>(p.ClassName, true, out var cls)
                        ? cls : SurfacePointClass.Unknown,
                    p.Source))
                .ToList();

            _projectSurfaceModel.Clear();
            _lastSurfaceBuildResult = null;
            if (observations.Count < 3)
            {
                ComputeBaseElevationZ();
                CadCanvas?.InvalidateVisual();
                TxtStatus.Text = "Проект открыт. Для автоматической высотной реконструкции пока недостаточно сохранённых XYZ-наблюдений.";
                return;
            }

            try
            {
                int cellSize = Math.Clamp(AppSettingsManager.Current.TerrainStep3DMeters, 1, 100);
                var result = await Task.Run(() => DsmDtmEngine.Build(
                    observations,
                    new SurfaceGridOptions(
                        CellSize: cellSize,
                        SearchRadius: Math.Max(3.0, cellSize * 2.0),
                        SpikeRadius: 2.0,
                        SpikeThreshold: 3.0,
                        MinimumNeighbours: 3)));

                _lastSurfaceBuildResult = result;
                _projectSurfaceModel.Apply(result);
                ComputeBaseElevationZ();
                CadCanvas?.InvalidateVisual();

                string dtmState = result.DtmTin != null
                    ? $"DTM TIN: {result.DtmTin.TriangleCount:N0} треугольников"
                    : "DTM не построена: в сохранённых наблюдениях нет минимум трёх проверенных точек Ground";
                string dsmState = result.DsmTin != null
                    ? $"DSM TIN: {result.DsmTin.TriangleCount:N0} треугольников"
                    : "DSM TIN пока недоступна";
                TxtStatus.Text = $"3D-поверхности восстановлены при открытии проекта. {dtmState}; {dsmState}. Исходные CAD XYZ не изменялись.";
            }
            catch (Exception ex)
            {
                _projectSurfaceModel.Clear();
                _lastSurfaceBuildResult = null;
                ComputeBaseElevationZ();
                TxtStatus.Text = "Проект открыт; автоматическое восстановление 3D-поверхности не выполнено: " + ex.Message;
                SessionBlackBoxLogger.LogError("Восстановление 3D-поверхности", "Ошибка при открытии сохранённого проекта", ex);
            }
        }

        private void PersistSurfaceObservations(System.Collections.Generic.IReadOnlyList<SurfaceObservation> observations)
        {
            // Merge rather than replace: removing a row in the workspace is explicitly temporary.
            // Index by normalized XYZ + semantic layer so bulk classification stays linear, not quadratic.
            var index = _project.SurfaceObservations
                .GroupBy(p => SurfaceObservationKey(p.X, p.Y, p.Z, p.Source))
                .ToDictionary(group => group.Key, group => group.First());

            foreach (var observation in observations)
            {
                var key = SurfaceObservationKey(observation.X, observation.Y, observation.Z, observation.Source);
                if (index.TryGetValue(key, out var existing))
                {
                    existing.ClassName = observation.Class.ToString();
                    existing.Source = observation.Source;
                }
                else
                {
                    var saved = new ProjectSurfaceObservation
                    {
                        X = observation.X, Y = observation.Y, Z = observation.Z,
                        ClassName = observation.Class.ToString(), Source = observation.Source
                    };
                    _project.SurfaceObservations.Add(saved);
                    index[key] = saved;
                }
            }
        }

        private void BtnOpenSurfaceWorkspace_Click(object sender, RoutedEventArgs e)
        {
            // Only single-vertex CAD POINT observations enter the surface workflow.
            // Multi-vertex automatically generated polylines are deliberately excluded.
            var window = new SurfaceWorkspaceWindow(() =>
            {
                var saved = _project.SurfaceObservations
                    .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z))
                    .Select(p => new SurfaceObservation(
                        p.X, p.Y, p.Z,
                        Enum.TryParse<SurfacePointClass>(p.ClassName, true, out var cls) ? cls : SurfacePointClass.Unknown,
                        p.Source));

                var cadPoints = _project.CadEntities
                    .Where(entity => entity != null && entity.IsSurveyPoint && entity.Points.Count == 1 && entity.PointZ.Count == 1)
                    .SelectMany(entity =>
                    {
                        int count = Math.Min(entity.Points.Count, entity.PointZ.Count);
                        return Enumerable.Range(0, count)
                            .Where(i => double.IsFinite(entity.Points[i].X) &&
                                        double.IsFinite(entity.Points[i].Y) &&
                                        double.IsFinite(entity.PointZ[i]) &&
                                        (Math.Abs(entity.PointZ[i]) > 1e-6 ||
                                         (i < entity.PointZIsExplicit.Count && entity.PointZIsExplicit[i])))
                            .Select(i => new SurfaceObservation(
                                entity.Points[i].X, entity.Points[i].Y, entity.PointZ[i],
                                SurfacePointClass.Unknown, $"{entity.SourceFileName} | {entity.LayerName}"));
                    });
                return saved.Concat(cadPoints).ToList();
            },
            result =>
            {
                _lastSurfaceBuildResult = result;
                _projectSurfaceModel.Apply(result);
                // One read-only audit joins the 2D CAD drawing and the derived 3D surfaces.
                // The report is shown in the existing terrain workspace; source geometry is untouched.
                string integratedAudit = SurfaceProjectAuditEngine.BuildReport(_project, result);
                if (TxtTerrainSummary != null)
                    TxtTerrainSummary.Text = integratedAudit;
                if (result.Dtm != null)
                {
                    _terrainGrid.Clear();
                    ComputeBaseElevationZ();
                    TxtStatus.Text =
                        $"Единая модель обновлена: DTM {result.Dtm.Columns}×{result.Dtm.Rows}, " +
                        $"TIN {result.GroundTinTriangleCount:N0} треугольников; " +
                        $"DSM {result.Dsm?.Columns ?? 0}×{result.Dsm?.Rows ?? 0}, " +
                        $"DSM TIN {result.DsmTinTriangleCount:N0} треугольников. " +
                        "Высота объектов и трасс берётся из DTM; отображение поверхности переключается отдельно.";
                    CadCanvas.InvalidateVisual();
                }
                else
                {
                    TxtStatus.Text =
                        $"DSM обновлена: {result.Dsm?.Columns ?? 0}×{result.Dsm?.Rows ?? 0}, " +
                        $"TIN {result.DsmTinTriangleCount:N0} треугольников. " +
                        (_projectSurfaceModel.DtmTin == null && _projectSurfaceModel.DtmRaster == null
                            ? "DTM пока нет: назначьте проверенные точки Ground."
                            : "Предыдущая DTM сохранена; расчёты продолжают использовать грунтовую поверхность.");
                    CadCanvas.InvalidateVisual();
                }
            },
            PersistSurfaceObservations)
            { Owner = this };
            window.ShowDialog();
        }

        private void BtnRunSurfaceProjectAudit_Click(object sender, RoutedEventArgs e)
        {
            if (_lastSurfaceBuildResult == null)
            {
                TxtTerrainSummary.Text =
                    "Сначала откройте «DSM / DTM», загрузите высотные точки и выполните построение. " +
                    "После этого здесь будет доступна сверка 2D-геометрии и 3D-поверхностей.";
                TabTerrain.IsSelected = true;
                return;
            }

            TxtTerrainSummary.Text = SurfaceProjectAuditEngine.BuildReport(_project, _lastSurfaceBuildResult);
            TabTerrain.IsSelected = true;
            TxtStatus.Text = "Выполнена read-only сверка 2D ↔ ЦММ ↔ 3D. Исходная геометрия не изменялась.";
        }

        private void BtnToggleSurface3D_Click(object sender, RoutedEventArgs e)
        {
            string targetMode = string.Equals(_surface3DDisplayMode, "DTM", StringComparison.OrdinalIgnoreCase)
                ? "DSM" : "DTM";
            bool available = targetMode == "DSM"
                ? _projectSurfaceModel.DsmTin != null || _projectSurfaceModel.DsmRaster != null
                : _projectSurfaceModel.DtmTin != null || _projectSurfaceModel.DtmRaster != null ||
                  _terrainResult?.Surface != null;
            if (!available)
            {
                TxtStatus.Text = targetMode == "DTM"
                    ? "DTM отсутствует: в «DSM / DTM» нажмите «Автокласс по слоям», проверьте точки Ground и затем «Построить DSM / DTM»."
                    : "DSM отсутствует: откройте «DSM / DTM» и нажмите «Построить DSM / DTM».";
                return;
            }

            _surface3DDisplayMode = targetMode;
            if (BtnToggleSurface3D != null)
                BtnToggleSurface3D.Content = $"Поверхность: {_surface3DDisplayMode}";
            TxtStatus.Text = $"В 3D отображается {_surface3DDisplayMode}.";
            CadCanvas?.InvalidateVisual();
        }
    }
}
