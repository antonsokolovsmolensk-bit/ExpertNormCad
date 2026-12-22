using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// База правил создания цифровой карты М 1:500 (ГОСТ 21.204-2020 (проектный режим), топографические условные знаки 1:500 (существующая ситуация), ГОСТ 22268-76,
    /// требования Роскартографии к цифровым топографическим планам). Правила применяются кодом,
    /// а не «на глаз»: длины рёбер, допуски привязки, замкнутость контуров и служебные слои.
    /// </summary>
    public static class DigitalMapRules
    {
        // Точность плана М 1:500: предельная погрешность положения контура — 0,10 м от точки съёмки
        public const double PlanAccuracyM = 0.10;

        // Максимальная длина ребра по типам объектов (м) — длиннее считается «прыжком» и не рисуется
        public const double MaxEdgeBuildingM = 22.0;
        public const double MaxEdgeRoadM = 15.0;
        public const double MaxEdgeCurbM = 8.0;
        public const double MaxEdgeFenceM = 6.0;
        public const double MaxEdgeReliefM = 12.0;

        // Привязка к полевым пикетам
        public const double SnapRadiusM = 2.0;      // посадка вершины контура растра на пикет
        public const double CorridorM = 2.5;        // коридор поиска пикетов вокруг контура
        public const double ArcToleranceM = 0.08;   // допуск дуги поворота (ГОСТ: плавное сопряжение)

        // Минимальные длины
        public const double MinSegmentM = 0.35;     // короче — дубль вершины
        public const int MinRingVertices = 3;       // замкнутый контур не может иметь меньше 3 вершин
        public const int MinLineVertices = 2;

        /// <summary>Служебные слои распознавания — НЕ входят в готовый чертёж и в экспорт.</summary>
        public static readonly string[] ServiceLayers =
        {
            "VISION_UNDERLAY_GUIDE"
        };

        /// <summary>Служебные материалы (подсказки/маркеры) — НЕ входят в готовый чертёж и в экспорт.</summary>
        public static readonly string[] ServiceMaterials =
        {
            "RASTER_RAW_CONTOUR",
            "NEEDS_REVIEW_Q"
        };

        public static bool IsServiceEntity(CadPolylineEntity? e)
        {
            if (e == null) return true;

            var layer = e.LayerName ?? string.Empty;
            foreach (var s in ServiceLayers)
                if (string.Equals(layer, s, StringComparison.OrdinalIgnoreCase)) return true;

            var mat = e.Material ?? string.Empty;
            foreach (var s in ServiceMaterials)
                if (string.Equals(mat, s, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        /// <summary>Предел длины ребра для кода объекта.</summary>
        public static double MaxEdgeForCode(string? normalizedCode) => normalizedCode switch
        {
            "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП" => MaxEdgeBuildingM,
            "БР" => MaxEdgeCurbM,
            "ЗАБ" or "ВОРОТА" => MaxEdgeFenceM,
            "ДОР_МАГ" or "ДОР_КВ" or "ДОР_ГР" or "ПЛИТА" => MaxEdgeRoadM,
            "31200010" or "ПОДОШ" or "ПОД_СТ" or "ПРОМОИН" or "ЛЕСТН" => MaxEdgeReliefM,
            _ => MaxEdgeRoadM
        };

        /// <summary>Краткая сводка правил для плашки/лога.</summary>
        public static string Summary() =>
            $"Правила М 1:500: точность {PlanAccuracyM:F2} м; рёбра ≤ дом {MaxEdgeBuildingM:F0} / дорога {MaxEdgeRoadM:F0} / " +
            $"бордюр {MaxEdgeCurbM:F0} / забор {MaxEdgeFenceM:F0} / рельеф {MaxEdgeReliefM:F0} м; " +
            $"привязка к пикету ≤ {SnapRadiusM:F1} м, коридор {CorridorM:F1} м, дуга {ArcToleranceM:F2} м.";
    }
}
