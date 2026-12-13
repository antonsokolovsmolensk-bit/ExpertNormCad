using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        private void BtnOpenSurfaceWorkspace_Click(object sender, RoutedEventArgs e)
        {
            // Copy all finite XYZ observations from the active CAD project.
            // Classification and temporary filtering happen in the workspace only.
            var window = new SurfaceWorkspaceWindow(() =>
                _project.CadEntities
                    .Where(entity => entity != null)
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
                    }))
            { Owner = this };
            window.ShowDialog();
        }
    }
}
