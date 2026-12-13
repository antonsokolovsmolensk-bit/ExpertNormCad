using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        private SurfaceRaster? _surfaceDtmRaster;
        private SurfaceRaster? _surfaceDsmRaster;
        private TerrainSurface? _surfaceDtmTin;

        private void BtnOpenSurfaceWorkspace_Click(object sender, RoutedEventArgs e)
        {
            // Copy only single-vertex CAD POINT observations. Multi-vertex polylines from automatic
            // vectorization are deliberately excluded from TIN/DSM/DTM input.
            // Classification and temporary filtering happen in the workspace only.
            var window = new SurfaceWorkspaceWindow(() =>
                _project.CadEntities
                    .Where(entity => entity != null && entity.Points.Count == 1 && entity.PointZ.Count == 1)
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
                                entity.Points[i].X,
                                entity.Points[i].Y,
                                entity.PointZ[i],
                                SurfacePointClass.Unknown,
                                $"{entity.SourceFileName} | {entity.LayerName}"));
                    }),
                result =>
                {
                    if (result.Dsm != null) _surfaceDsmRaster = result.Dsm;
                    if (result.Dtm != null) _surfaceDtmRaster = result.Dtm;
                    _surfaceDtmTin = result.DtmTin;
                    if (result.Dtm != null)
                    {
                        _terrainGrid.Clear();
                        ComputeBaseElevationZ();
                        TxtStatus.Text =
                            $"DTM подключена к 3D-рельефу: {_surfaceDtmRaster.Columns}×{_surfaceDtmRaster.Rows} ячеек; " +
                            $"DSM: {_surfaceDsmRaster?.Columns ?? 0}×{_surfaceDsmRaster?.Rows ?? 0}. " +
                            "3D-сцена и расчёт трасс теперь используют построенную DTM в пределах её покрытия.";
                        CadCanvas.InvalidateVisual();
                    }
                    else
                    {
                        TxtStatus.Text =
                            $"DSM построена ({_surfaceDsmRaster?.Columns ?? 0}×{_surfaceDsmRaster?.Rows ?? 0}), " +
                            (_surfaceDtmRaster == null
                                ? "но DTM пока не построена: назначьте проверенные точки Ground и перестройте поверхность."
                                : "новая DTM не построена; ранее подключённая DTM сохранена в 3D-сцене.");
                    }
                })
            { Owner = this };
            window.ShowDialog();
        }
    }
}
