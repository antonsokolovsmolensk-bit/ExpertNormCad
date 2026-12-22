using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Read-only integration audit: verifies imported survey POINT XYZ coverage and
    /// whether the active 2D CAD vertices/segments can be draped onto the derived DTM.
    /// It never edits CAD entities or source observations.
    /// </summary>
    public static class SurfaceProjectAuditEngine
    {
        private static bool HasUsablePointElevation(CadPolylineEntity entity)
        {
            if (!entity.IsSurveyPoint || entity.Points?.Count != 1 || entity.PointZ?.Count != 1) return false;
            // Do not impose an arbitrary elevation ceiling: valid projects may use
            // local engineering datums or elevations above 800 m.
            double z = entity.PointZ[0];
            return double.IsFinite(z) &&
                   entity.PointZIsExplicit.Count > 0 && entity.PointZIsExplicit[0];
        }

        // Match the exact imported measurement, consistently with the surface
        // workspace. Micrometre rounding can falsely match distinct survey points.
        private static (long X, long Y, long Z) PointKey(double x, double y, double z) =>
            (Bits(x), Bits(y), Bits(z));

        private static long Bits(double value) =>
            BitConverter.DoubleToInt64Bits(value == 0d ? 0d : value);

        private static bool TrySampleDtm(DsmDtmBuildResult result, double x, double y, out double z)
        {
            if (result.DtmTin != null && result.DtmTin.TrySampleZ(x, y, out z)) return true;
            if (result.Dtm != null && result.Dtm.TrySample(x, y, out z)) return true;
            z = double.NaN;
            return false;
        }

        public static string BuildReport(UnifiedProjectModel project, DsmDtmBuildResult result)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (result == null) throw new ArgumentNullException(nameof(result));

            var entities = project.CadEntities.Where(e => e != null).ToList();
            int entityCount = entities.Count;
            int vertices2D = entities.Sum(e => e.Points?.Count ?? 0);
            int verticesWithZ = entities.Sum(e => Math.Min(e.Points?.Count ?? 0, e.PointZ?.Count ?? 0));
            int singlePointEntities = entities.Count(e => e.Points?.Count == 1 && e.PointZ?.Count == 1);
            int multiVertexEntities = entities.Count(e => (e.Points?.Count ?? 0) > 1);

            // Import audit is keyed by XYZ, not source filename: duplicate exports of
            // the same survey are not counted twice, but every source POINT is checked.
            var importedKeys = new HashSet<(long X, long Y, long Z)>(
                result.Original.Select(p => PointKey(p.X, p.Y, p.Z)));
            var cadPointCandidates = entities.Where(HasUsablePointElevation).ToList();
            int importedCadPoints = cadPointCandidates.Count(e =>
                importedKeys.Contains(PointKey(e.Points[0].X, e.Points[0].Y, e.PointZ[0])));
            int missingCadPoints = cadPointCandidates.Count - importedCadPoints;

            int insideBoundary = 0, outsideBoundary = 0;
            foreach (var p in result.Original)
            {
                if (project.IsPointInsideProjectBoundary(p.X, p.Y)) insideBoundary++;
                else outsideBoundary++;
            }

            // A 2D object is actually draped only where the DTM can provide a height.
            // Check vertices and regularly spaced samples along every CAD segment.
            // Midpoint-only checks can miss a narrow DTM hole between two valid ends.
            int cadVertices = 0, drapedVertices = 0;
            int cadSegments = 0, drapedSegments = 0;
            foreach (var entity in entities)
            {
                var points = entity.Points;
                if (points == null || points.Count == 0) continue;
                foreach (var point in points)
                {
                    if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                    cadVertices++;
                    if (TrySampleDtm(result, point.X, point.Y, out _)) drapedVertices++;
                }

                for (int i = 0; i + 1 < points.Count; i++)
                {
                    var a = points[i];
                    var b = points[i + 1];
                    if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) ||
                        !double.IsFinite(b.X) || !double.IsFinite(b.Y)) continue;
                    cadSegments++;
                    double length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                    int samples = Math.Clamp((int)Math.Ceiling(length / 2.0), 1, 4096);
                    bool segmentCovered = true;
                    for (int sample = 0; sample <= samples; sample++)
                    {
                        double t = sample / (double)samples;
                        if (TrySampleDtm(result, a.X + (b.X - a.X) * t,
                            a.Y + (b.Y - a.Y) * t, out _)) continue;
                        segmentCovered = false;
                        break;
                    }
                    if (segmentCovered) drapedSegments++;
                }
            }

            var ground = result.Original.Where(p => p.Class == SurfacePointClass.Ground).ToList();
            int sampledGround = 0;
            double sumAbs = 0, sumSq = 0, maxAbs = 0;
            if (result.DtmTin != null)
            {
                foreach (var p in ground)
                {
                    if (!result.DtmTin.TrySampleZ(p.X, p.Y, out double z)) continue;
                    double error = Math.Abs(z - p.Z);
                    sampledGround++;
                    sumAbs += error;
                    sumSq += error * error;
                    if (error > maxAbs) maxAbs = error;
                }
            }

            double meanAbs = sampledGround > 0 ? sumAbs / sampledGround : double.NaN;
            double rmse = sampledGround > 0 ? Math.Sqrt(sumSq / sampledGround) : double.NaN;
            double coverage = ground.Count > 0 ? (double)sampledGround / ground.Count * 100.0 : 0.0;
            double vertexCoverage = cadVertices > 0 ? (double)drapedVertices / cadVertices * 100.0 : 0.0;
            double segmentCoverage = cadSegments > 0 ? (double)drapedSegments / cadSegments * 100.0 : 0.0;
            double importCoverage = cadPointCandidates.Count > 0 ? (double)importedCadPoints / cadPointCandidates.Count * 100.0 : 100.0;

            var report = new StringBuilder();
            report.AppendLine("СВЯЗКА 2D ↔ ЦММ ↔ 3D — КОНТРОЛЬНЫЙ ОТЧЁТ");
            report.AppendLine($"Проект: {project.ProjectName}");
            report.AppendLine();
            report.AppendLine("2D-ГЕОМЕТРИЯ (только чтение):");
            report.AppendLine($"  Объектов CAD: {entityCount:N0}; вершин XY: {vertices2D:N0}; вершин с парной Z: {verticesWithZ:N0}");
            report.AppendLine($"  POINT XYZ в чертеже: {cadPointCandidates.Count:N0}; найдено в наборе ЦММ: {importedCadPoints:N0}; не найдено: {missingCadPoints:N0} ({importCoverage:F1}%)");
            report.AppendLine($"  Всего POINT-сущностей: {singlePointEntities:N0}; многовершинных объектов: {multiVertexEntities:N0}");
            report.AppendLine("  Исходные DXF-полилинии не преобразуются и не перезаписываются этим аудитом.");
            report.AppendLine();
            report.AppendLine("ВХОД ЦММ:");
            report.AppendLine($"  Высотных наблюдений: {result.Original.Count:N0}; Ground: {result.GroundPointCount:N0}; AboveGround: {result.AboveGroundPointCount:N0}; Unknown: {result.UnclassifiedPointCount:N0}");
            report.AppendLine($"  В границе проекта: {insideBoundary:N0}; вне границы: {outsideBoundary:N0}");
            report.AppendLine($"  Подозрительных выбросов: {result.SuspectedOutliers.Count:N0}; конфликтных XY Ground: {result.GroundTinConflictingLocations:N0}");
            report.AppendLine();
            report.AppendLine("3D-ПОВЕРХНОСТИ:");
            report.AppendLine($"  DTM TIN: {(result.DtmTin == null ? "не построена" : result.DtmTin.TriangleCount.ToString("N0") + " треугольников")}; DTM raster: {(result.Dtm == null ? "нет" : result.Dtm.Columns + "×" + result.Dtm.Rows)}");
            report.AppendLine($"  DSM TIN: {(result.DsmTin == null ? "не построена" : result.DsmTin.TriangleCount.ToString("N0") + " треугольников")}; DSM raster: {(result.Dsm == null ? "нет" : result.Dsm.Columns + "×" + result.Dsm.Rows)}");
            report.AppendLine();
            report.AppendLine("ПЕРЕДАЧА 2D-ГЕОМЕТРИИ НА 3D-ПОВЕРХНОСТЬ DTM:");
            report.AppendLine($"  Вершины CAD с доступной высотой: {drapedVertices:N0}/{cadVertices:N0} ({vertexCoverage:F1}%)");
            report.AppendLine($"  Сегменты с полным покрытием DTM (шаг проверки до 2 м): {drapedSegments:N0}/{cadSegments:N0} ({segmentCoverage:F1}%)");
            report.AppendLine("  Проверка высоты выполняется через тот же DTM TIN/растр, который использует 3D-проекция чертежа.");
            report.AppendLine();
            report.AppendLine("СВЕРКА ИЗМЕРЕННЫХ GROUND С DTM TIN:");
            if (sampledGround > 0)
            {
                report.AppendLine($"  Покрытие опорных точек: {coverage:F1}% ({sampledGround:N0}/{ground.Count:N0})");
                report.AppendLine($"  MAE: {meanAbs:F4} м; RMSE: {rmse:F4} м; максимум: {maxAbs:F4} м");
                report.AppendLine("  Примечание: это контроль воспроизведения исходных точек TIN, а не независимая оценка точности поверхности.");
            }
            else
            {
                report.AppendLine("  Нет доступных точек для сравнения: проверьте классификацию Ground и построение DTM.");
            }

            report.AppendLine();
            report.AppendLine("РЕЗУЛЬТАТ:");
            var warnings = new List<string>();
            if (missingCadPoints > 0) warnings.Add($"Не все POINT XYZ вошли в набор ЦММ: отсутствует {missingCadPoints:N0}.");
            if (result.DtmTin == null) warnings.Add("DTM TIN отсутствует — расчёты по грунтовой поверхности ограничены.");
            if (result.DsmTin == null) warnings.Add("DSM TIN отсутствует — верхняя 3D-поверхность недоступна.");
            if (cadVertices > 0 && drapedVertices < cadVertices) warnings.Add($"Часть вершин 2D-геометрии не покрыта DTM: {cadVertices - drapedVertices:N0}.");
            if (cadSegments > 0 && drapedSegments < cadSegments) warnings.Add($"Есть сегменты 2D-геометрии без высотной опоры в середине: {cadSegments - drapedSegments:N0}.");
            if (outsideBoundary > 0) warnings.Add("Есть высотные наблюдения вне границы проекта — проверьте систему координат и границу.");
            if (result.GroundTinConflictingLocations > 0) warnings.Add("Есть конфликтующие XY Ground — требуется ручная проверка исходных отметок.");
            if (result.SuspectedOutliers.Count > 0) warnings.Add("Выбросы отмечены для проверки; исходные наблюдения сохранены.");
            report.AppendLine(warnings.Count == 0
                ? "Критичных несогласованностей по выполненным проверкам не обнаружено."
                : string.Join(Environment.NewLine, warnings.Select(w => "  • " + w)));
            report.AppendLine();
            report.AppendLine("Аудит не изменяет 2D-геометрию, исходные POINT XYZ и ручную классификацию.");
            return report.ToString();
        }
    }
}
