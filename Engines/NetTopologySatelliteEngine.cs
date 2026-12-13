using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Valid;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Геометрическая проверка и отдельное предложение ремонта через NTS.
    /// Не удаляет и не перезаписывает исходную CAD-геометрию.
    /// </summary>
    public sealed class NetTopologySatelliteEngine
    {
        private readonly GeometryFactory _factory = new(new PrecisionModel(), 0);

        public SatelliteTopologyReport ValidateRing(IEnumerable<(double X, double Y)> source)
        {
            if (source == null)
                return new SatelliteTopologyReport(false, "Координаты не переданы.", 0, 0);

            var points = source.ToList();
            if (points.Count < 4)
                return new SatelliteTopologyReport(false, "Для замкнутого контура требуется не менее четырёх координат.", 0, points.Count);

            if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
                return new SatelliteTopologyReport(false, "Контур содержит нечисловые координаты.", 0, points.Count);

            if (points[0] != points[^1])
                points.Add(points[0]);

            if (points.Distinct().Count() < 4)
                return new SatelliteTopologyReport(false, "Недостаточно различных вершин для полигона.", 0, points.Count);

            try
            {
                var ring = _factory.CreateLinearRing(points.Select(p => new Coordinate(p.X, p.Y)).ToArray());
                var polygon = _factory.CreatePolygon(ring);
                var validation = new IsValidOp(polygon);
                return new SatelliteTopologyReport(
                    validation.IsValid,
                    validation.ValidationError?.Message ?? "Топология контура корректна.",
                    polygon.Area,
                    points.Count);
            }
            catch (Exception ex)
            {
                return new SatelliteTopologyReport(false, $"Не удалось построить полигон: {ex.Message}", 0, points.Count);
            }
        }

        /// <summary>
        /// Предлагает отдельный исправленный вариант. Buffer(0) используется
        /// только как консервативная попытка ремонта; MultiPolygon и пустые
        /// результаты отклоняются, исходник остаётся у вызывающего кода.
        /// </summary>
        public SatelliteTopologyRepair TryCreateRepairCandidate(
            IEnumerable<(double X, double Y)> source)
        {
            if (source == null)
                return new SatelliteTopologyRepair(false, "Координаты не переданы.", Array.Empty<(double, double)>());

            var points = source.ToList();
            if (points.Count < 4)
                return new SatelliteTopologyRepair(false, "Недостаточно координат.", Array.Empty<(double, double)>());

            if (points[0] != points[^1])
                points.Add(points[0]);

            try
            {
                var ring = _factory.CreateLinearRing(points.Select(p => new Coordinate(p.X, p.Y)).ToArray());
                var polygon = _factory.CreatePolygon(ring);
                var repaired = polygon.IsValid ? polygon : polygon.Buffer(0);

                if (repaired.IsEmpty || repaired is not Polygon repairedPolygon ||
                    !repairedPolygon.IsValid || repairedPolygon.Area <= 0)
                    return new SatelliteTopologyRepair(false,
                        "Ремонт не дал единственного корректного полигона; требуется ручная проверка.",
                        Array.Empty<(double, double)>());

                var result = repairedPolygon.ExteriorRing.Coordinates
                    .Select(c => (c.X, c.Y)).ToArray();
                return new SatelliteTopologyRepair(true,
                    "Создан отдельный кандидат ремонта; исходная геометрия не изменялась.", result);
            }
            catch (Exception ex)
            {
                return new SatelliteTopologyRepair(false,
                    $"Ремонт не выполнен: {ex.Message}", Array.Empty<(double, double)>());
            }
        }
    }
}
