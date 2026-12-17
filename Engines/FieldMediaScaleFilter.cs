using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Адаптивная фильтрация точек GoPro, панорам 360°, полётов БПЛА и колодцев по масштабу экрана:
    /// на общем плане оставляет опорные точки, при приближении раскрывает все кадры.
    /// </summary>
    public static class FieldMediaScaleFilter
    {
        /// <summary>Минимальный шаг между отображаемыми точками (м) для текущего масштаба.</summary>
        public static double GetAdaptiveMinStepMeters(double zoomPixelsPerMeter)
        {
            if (zoomPixelsPerMeter <= 0.15) return 50.0;
            if (zoomPixelsPerMeter <= 0.40) return 25.0;
            if (zoomPixelsPerMeter <= 1.00) return 10.0;
            if (zoomPixelsPerMeter <= 2.50) return 4.0;
            return 0.0;
        }

        public static List<FieldMediaItem> FilterMediaByScale(
            IReadOnlyList<FieldMediaItem> allItems,
            double zoomPixelsPerMeter,
            double visMinX, double visMinY, double visMaxX, double visMaxY)
        {
            var result = new List<FieldMediaItem>();
            if (allItems == null || allItems.Count == 0) return result;

            double minStepM = GetAdaptiveMinStepMeters(zoomPixelsPerMeter);
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            var occupiedDrone = new HashSet<(long, long)>();
            var occupiedGround = new HashSet<(long, long)>();

            foreach (var m in allItems)
            {
                double x = m.MskX + se;
                double y = m.MskY + sn;

                if (x < visMinX || x > visMaxX || y < visMinY || y > visMaxY)
                    continue;

                // Ground cameras (GoPro/Insta360) are the operator's individual photo stations.
                // Never collapse their orange map markers by scale: a dense corridor can place
                // hundreds of useful frames inside one 25–50 m cell and appear to have no GoPro.
                // Adaptive thinning remains limited to UAV markers, where overview decluttering is useful.
                bool isDrone = string.Equals(m.MediaType, "БПЛА", StringComparison.OrdinalIgnoreCase);
                if (isDrone && minStepM > 0.1)
                {
                    var cell = ((long)Math.Floor(x / minStepM), (long)Math.Floor(y / minStepM));
                    if (!occupiedDrone.Add(cell)) continue;
                }

                result.Add(m);
            }

            return result;
        }

        public static List<GroundPanoramaFrame> FilterPanoramasByScale(
            IReadOnlyList<GroundPanoramaFrame> allPanos,
            double zoomPixelsPerMeter,
            double visMinX, double visMinY, double visMaxX, double visMaxY)
        {
            var result = new List<GroundPanoramaFrame>();
            if (allPanos == null || allPanos.Count == 0) return result;

            double minStepM = GetAdaptiveMinStepMeters(zoomPixelsPerMeter);
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            var occupied = new HashSet<(long, long)>();

            // Сшитые объекты всегда в приоритете и показываются на любом масштабе
            foreach (var p in allPanos.OrderByDescending(x => x.IsLinearStripPanorama))
            {
                double x = p.MskE + se;
                double y = p.MskN + sn;

                if (x < visMinX || x > visMaxX || y < visMinY || y > visMaxY)
                    continue;

                if (!p.IsLinearStripPanorama && minStepM > 0.1)
                {
                    var cell = ((long)Math.Floor(x / minStepM), (long)Math.Floor(y / minStepM));
                    if (!occupied.Add(cell)) continue;
                }

                result.Add(p);
            }

            return result;
        }
    }
}
