using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    /// <summary>Additive export of explicitly selected project layers. Source project objects are never modified.</summary>
    public static class ProjectLayerExportEngine
    {
        public static (int GeometryCount, int LabelCount) ExportSelectedLayers(
            UnifiedProjectModel project, string outputPath, ISet<string> selectedLayers,
            bool includeHiddenObjects = false, bool includeTextLabels = true)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (selectedLayers == null || selectedLayers.Count == 0)
                throw new InvalidOperationException("Не выбрано ни одного слоя для экспорта.");

            int geometryCount = 0, labelCount = 0;
            using (var writer = new SimpleDxfWriter("0", selectedLayers))
            {
                foreach (var entity in project.CadEntities)
                {
                    string layer = string.IsNullOrWhiteSpace(entity.LayerName) ? "0" : entity.LayerName;
                    if (!selectedLayers.Contains(layer) || entity.Points.Count == 0) continue;
                    if (!includeHiddenObjects && !entity.IsVisible) continue;

                    var points = new List<(double X, double Y, double Z)>(entity.Points.Count);
                    for (int i = 0; i < entity.Points.Count; i++)
                    {
                        var p = entity.Points[i];
                        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                        double z = i < entity.PointZ.Count && double.IsFinite(entity.PointZ[i]) ? entity.PointZ[i] : 0.0;
                        points.Add((p.X, p.Y, z));
                    }
                    if (points.Count == 0) continue;
                    if (points.Count == 1) writer.Point(points[0].X, points[0].Y, points[0].Z, layer);
                    else
                    {
                        bool closed = points.Count > 2 && Math.Abs(points[0].X - points[^1].X) < 1e-6 && Math.Abs(points[0].Y - points[^1].Y) < 1e-6;
                        writer.Polyline3D(points, closed, layer);
                    }
                    geometryCount++;
                }

                if (includeTextLabels)
                {
                    foreach (var label in project.TextLabels)
                    {
                        string layer = string.IsNullOrWhiteSpace(label.LayerName) ? "0" : label.LayerName;
                        if (!selectedLayers.Contains(layer) || string.IsNullOrWhiteSpace(label.Text)) continue;
                        if (!includeHiddenObjects && !label.IsVisible) continue;
                        if (!double.IsFinite(label.X) || !double.IsFinite(label.Y)) continue;
                        double z = double.IsFinite(label.Z) ? label.Z : 0.0;
                        double height = double.IsFinite(label.Height) && label.Height > 0 ? label.Height : 1.0;
                        writer.Text3D(label.X, label.Y, z, height, label.Text, layer, double.IsFinite(label.RotationDeg) ? label.RotationDeg : 0.0);
                        labelCount++;
                    }
                }
                writer.Save(outputPath);
            }
            return (geometryCount, labelCount);
        }
    }
}
