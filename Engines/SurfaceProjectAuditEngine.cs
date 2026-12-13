using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Cross-checks the 2D project geometry against the independently derived 3D
    /// surface products. This audit is read-only: it never edits CAD entities or
    /// source observations.
    /// </summary>
    public static class SurfaceProjectAuditEngine
    {
        public static string BuildReport(UnifiedProjectModel project, DsmDtmBuildResult result)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (result == null) throw new ArgumentNullException(nameof(result));

            var entities = project.CadEntities.Where(e => e != null).ToList();
            int entityCount = entities.Count;
            int vertices2D = entities.Sum(e => e.Points?.Count ?? 0);
            int verticesWithZ = entities.Sum(e =>
                Math.Min(e.Points?.Count ?? 0, e.PointZ?.Count ?? 0));
            int singlePointEntities = entities.Count(e => e.Points?.Count == 1 && e.PointZ?.Count == 1);
            int multiVertexEntities = entities.Count(e => (e.Points?.Count ?? 0) > 1);

            int insideBoundary = 0, outsideBoundary = 0;
            foreach (var p in result.Original)
            {
                if (project.IsPointInsideProjectBoundary(p.X, p.Y)) insideBoundary++;
                else outsideBoundary++;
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

            var report = new StringBuilder();
            report.AppendLine("СВЯЗКА 2D ↔ ЦММ ↔ 3D — КОНТРОЛЬНЫЙ ОТЧЁТ");
            report.AppendLine($"Проект: {project.ProjectName}");
            report.AppendLine();
            report.AppendLine("2D-ГЕОМЕТРИЯ (только чтение):");
            report.AppendLine($"  Объектов CAD: {entityCount:N0}; вершин XY: {vertices2D:N0}; вершин с парной Z: {verticesWithZ:N0}");
            report.AppendLine($"  POINT XYZ: {singlePointEntities:N0}; многовершинных объектов: {multiVertexEntities:N0}");
            report.AppendLine("  Исходные DXF-полилинии не преобразуются и не перезаписываются этим аудитом.");
            report.AppendLine();
            report.AppendLine("ВХОД ЦММ:");
            report.AppendLine($"  Высотных наблюдений: {result.Original.Count:N0}; Ground: {ground.Count:N0}; AboveGround: {result.AboveGroundPointCount:N0}; Unknown: {result.UnclassifiedPointCount:N0}");
            report.AppendLine($"  В границе проекта: {insideBoundary:N0}; вне границы: {outsideBoundary:N0}");
            report.AppendLine($"  Подозрительных выбросов: {result.SuspectedOutliers.Count:N0}; конфликтных XY Ground: {result.GroundTinConflictingLocations:N0}");
            report.AppendLine();
            report.AppendLine("3D-ПОВЕРХНОСТИ:");
            report.AppendLine($"  DTM TIN: {(result.DtmTin == null ? "не построена" : result.DtmTin.TriangleCount.ToString("N0") + " треугольников")}; DTM raster: {(result.Dtm == null ? "нет" : result.Dtm.Columns + "×" + result.Dtm.Rows)}");
            report.AppendLine($"  DSM TIN: {(result.DsmTin == null ? "не построена" : result.DsmTin.TriangleCount.ToString("N0") + " треугольников")}; DSM raster: {(result.Dsm == null ? "нет" : result.Dsm.Columns + "×" + result.Dsm.Rows)}");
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
            if (result.DtmTin == null) warnings.Add("DTM TIN отсутствует — расчёты по грунтовой поверхности ограничены.");
            if (result.DsmTin == null) warnings.Add("DSM TIN отсутствует — верхняя 3D-поверхность недоступна.");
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
