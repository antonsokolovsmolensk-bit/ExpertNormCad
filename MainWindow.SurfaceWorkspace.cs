using ExpertNormCAD.Core;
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

        private static string SurfaceSourceLayerKey(string? source)
        {
            string value = (source ?? string.Empty).Trim();
            int separator = value.LastIndexOf('|');
            if (separator >= 0) value = value[(separator + 1)..].Trim();
            return value.ToUpperInvariant();
        }

        private void PersistSurfaceObservations(System.Collections.Generic.IReadOnlyList<SurfaceObservation> observations)
        {
            // Merge rather than replace: removing a row in the workspace is explicitly temporary.
            // Existing saved observations keep their class; new/edited observations update the project model.
            foreach (var observation in observations)
            {
                var existing = _project.SurfaceObservations.FirstOrDefault(p =>
                    Math.Round(p.X, 6) == Math.Round(observation.X, 6) &&
                    Math.Round(p.Y, 6) == Math.Round(observation.Y, 6) &&
                    Math.Round(p.Z, 6) == Math.Round(observation.Z, 6) &&
                    string.Equals(SurfaceSourceLayerKey(p.Source), SurfaceSourceLayerKey(observation.Source),
                        StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    _project.SurfaceObservations.Add(new ProjectSurfaceObservation
                    {
                        X = observation.X, Y = observation.Y, Z = observation.Z,
                        ClassName = observation.Class.ToString(), Source = observation.Source
                    });
                }
                else
                {
                    existing.ClassName = observation.Class.ToString();
                    existing.Source = observation.Source;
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
                                entity.Points[i].X, entity.Points[i].Y, entity.PointZ[i],
                                SurfacePointClass.Unknown, $"{entity.SourceFileName} | {entity.LayerName}"));
                    });
                return saved.Concat(cadPoints).ToList();
            },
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
                        "3D-сцена и расчёт трасс используют DTM в пределах её покрытия.";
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
            },
            PersistSurfaceObservations)
            { Owner = this };
            window.ShowDialog();
        }
    }
}
