using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        private readonly ProjectSurfaceModel _projectSurfaceModel = new();
        private DsmDtmBuildResult? _lastSurfaceBuildResult;
        private string _surface3DDisplayMode = "DTM";

        private static string SurfaceSourceLayerKey(string? source)
        {
            string value = (source ?? string.Empty).Trim();
            int separator = value.LastIndexOf('|');
            if (separator >= 0) value = value[(separator + 1)..].Trim();
            return value.ToUpperInvariant();
        }

        private static (long X, long Y, long Z, string Layer) SurfaceObservationKey(
            double x, double y, double z, string? source) =>
            ((long)Math.Round(x * 1_000_000.0),
             (long)Math.Round(y * 1_000_000.0),
             (long)Math.Round(z * 1_000_000.0),
             SurfaceSourceLayerKey(source));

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
