using ExpertNormCAD.Core;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Извлекает независимые линейные кандидаты по яркостным границам снимка.
    /// Это не классификатор дорог и не автоматическая стыковка: исходные сегменты
    /// сохраняются в отдельном проверочном слое без изменения полевых/CAD-данных.
    /// </summary>
    public static class SatelliteLinearEdgeCandidateEngine
    {
        public sealed record Result(int Candidates, double PixelSizeMeters, double MinimumLengthMeters,
            double MaximumLengthMeters, string Summary);

        public static Result AddReviewCandidates(
            Mat bgrImage,
            Mat labelsFull,
            IReadOnlyCollection<int> allowedClusterIds,
            Mat invalidMask,
            Func<double, double, (double WX, double WY)> pixelToMsk,
            UnifiedProjectModel project,
            int stageId = 2,
            double minimumLengthMeters = 2.0,
            double maximumLineGapMeters = 0.75,
            int maximumCandidates = 3000)
        {
            if (bgrImage == null || bgrImage.Empty() ||
                labelsFull == null || labelsFull.Empty() ||
                bgrImage.Rows != labelsFull.Rows || bgrImage.Cols != labelsFull.Cols ||
                allowedClusterIds == null || allowedClusterIds.Count == 0)
                return new Result(0, 0, minimumLengthMeters, 0,
                    "Линейные кандидаты не построены: нет подходящего растра или маски.");

            var origin = pixelToMsk(0, 0);
            var pxX = pixelToMsk(1, 0);
            var pxY = pixelToMsk(0, 1);
            double gsdX = Math.Sqrt(Math.Pow(pxX.WX - origin.WX, 2) + Math.Pow(pxX.WY - origin.WY, 2));
            double gsdY = Math.Sqrt(Math.Pow(pxY.WX - origin.WX, 2) + Math.Pow(pxY.WY - origin.WY, 2));
            double pixelSize = (gsdX + gsdY) * 0.5;
            if (!double.IsFinite(pixelSize) || pixelSize <= 0)
                return new Result(0, 0, minimumLengthMeters, 0,
                    "Линейные кандидаты не построены: некорректная геопривязка растра.");

            string blockTag = "VISION_LINEAR_EDGE_STAGE_" + stageId;
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.Material, "RASTER_RAW_LINE", StringComparison.Ordinal) &&
                string.Equals(e.BlockName, blockTag, StringComparison.Ordinal));

            using var stageMask = new Mat(labelsFull.Rows, labelsFull.Cols, MatType.CV_8UC1, Scalar.Black);
            foreach (int clusterId in allowedClusterIds)
            {
                if (clusterId < 0 || clusterId >= 256) continue;
                using var clusterMask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), clusterMask);
                Cv2.BitwiseOr(stageMask, clusterMask, stageMask);
            }
            if (invalidMask != null && !invalidMask.Empty() &&
                invalidMask.Rows == stageMask.Rows && invalidMask.Cols == stageMask.Cols)
                stageMask.SetTo(Scalar.Black, invalidMask);

            using var gray = new Mat();
            using var blurred = new Mat();
            using var edges = new Mat();
            using var selectedEdges = new Mat();
            Cv2.CvtColor(bgrImage, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.GaussianBlur(gray, blurred, new Size(3, 3), 0);
            Cv2.Canny(blurred, edges, 45, 135);
            Cv2.BitwiseAnd(edges, stageMask, selectedEdges);

            int minLengthPx = Math.Clamp((int)Math.Ceiling(minimumLengthMeters / pixelSize), 5, 2000);
            int maxGapPx = Math.Clamp((int)Math.Round(maximumLineGapMeters / pixelSize), 1, 20);
            var detected = Cv2.HoughLinesP(selectedEdges, 1, Math.PI / 180.0,
                threshold: 18, minLineLength: minLengthPx, maxLineGap: maxGapPx);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            int added = 0;
            double minLength = double.PositiveInfinity;
            double maxLength = 0;

            foreach (var segment in detected
                .Select(line =>
                {
                    var a = pixelToMsk(line.P1.X, line.P1.Y);
                    var b = pixelToMsk(line.P2.X, line.P2.Y);
                    double length = Math.Sqrt(Math.Pow(b.WX - a.WX, 2) + Math.Pow(b.WY - a.WY, 2));
                    return (Line: line, A: a, B: b, Length: length);
                })
                .Where(x => double.IsFinite(x.Length) && x.Length >= minimumLengthMeters)
                .OrderByDescending(x => x.Length))
            {
                if (added >= maximumCandidates) break;

                // Hough может вернуть один и тот же участок с обратным порядком концов.
                // Квантование в 0,5 м подавляет точные дубликаты, не объединяя соседние линии.
                var ka = ((long)Math.Round(segment.A.WX * 2), (long)Math.Round(segment.A.WY * 2));
                var kb = ((long)Math.Round(segment.B.WX * 2), (long)Math.Round(segment.B.WY * 2));
                if (ka.CompareTo(kb) > 0) (ka, kb) = (kb, ka);
                string key = string.Format("{0}:{1}|{2}:{3}", ka.Item1, ka.Item2, kb.Item1, kb.Item2);
                if (!seen.Add(key)) continue;

                double angle = Math.Atan2(segment.B.WY - segment.A.WY,
                    segment.B.WX - segment.A.WX) * 180.0 / Math.PI;
                if (angle < 0) angle += 180.0;

                var entity = new CadPolylineEntity
                {
                    LayerName = "VISION_LINEAR_EDGE_REVIEW",
                    NetworkType = "Линейная граница спутникового растра — проверить",
                    Material = "RASTER_RAW_LINE",
                    BlockName = blockTag,
                    FieldSemantics = string.Format(
                        "RASTER|CANNY_HOUGH|STAGE={0}|LENGTH_M={1:F2}|ANGLE_DEG={2:F1}|GSD_M_PER_PX={3:F4}|CLASS=UNASSIGNED|REVIEW_REQUIRED=1",
                        stageId, segment.Length, angle, pixelSize),
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsVisible = true
                };
                entity.Points.Add((segment.A.WX, segment.A.WY));
                entity.PointZ.Add(0.0);
                entity.Points.Add((segment.B.WX, segment.B.WY));
                entity.PointZ.Add(0.0);
                project.CadEntities.Add(entity);

                minLength = Math.Min(minLength, segment.Length);
                maxLength = Math.Max(maxLength, segment.Length);
                added++;
            }

            if (removed > 0 || added > 0) project.RebuildLayerStatesFromEntities();
            string summary = added == 0
                ? string.Format("Линейные границы: кандидатов не найдено; GSD={0:F3} м/пикс.; порог длины={1:F1} м.", pixelSize, minimumLengthMeters)
                : string.Format("Линейные границы: {0} проверочных сегментов; GSD={1:F3} м/пикс.; длина {2:F1}…{3:F1} м. Это исходные края растра, не подтверждённые бордюры/дороги.",
                    added, pixelSize, minLength, maxLength);
            return new Result(added, pixelSize, minimumLengthMeters,
                double.IsFinite(maxLength) ? maxLength : 0, summary);
        }
    }
}
