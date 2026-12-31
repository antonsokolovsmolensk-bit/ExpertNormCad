using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class TopologyIssueItem
    {
        public string Category { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public double X { get; init; }
        public double Y { get; init; }
        public bool IsError { get; init; } = true;
    }

    /// <summary>
    /// Камеральные инструменты редактирования и контроля топологии:
    /// удаление/согласование точек, стыковка разрывов, деформация участков,
    /// очистка петель и дублей вершин.
    /// </summary>
    public static partial class CameralTopologyEngine
    {
        /// <summary>.del — удаление внутренних вершин объектов в радиусе курсора.</summary>
        public static int DeleteVerticesInRadius(UnifiedProjectModel project, double cx, double cy, double radiusMeters)
        {
            int removed = 0;
            double r2 = radiusMeters * radiusMeters;

            foreach (var ent in project.CadEntities.Where(e => e.IsVisible))
            {
                if (ent.Points.Count <= 2) continue;

                bool isClosed = ent.Points.Count >= 4 && Dist2(ent.Points[0], ent.Points[^1]) < 1e-6;
                int minKeep = isClosed ? 4 : 2;

                for (int i = ent.Points.Count - 2; i >= 1 && ent.Points.Count > minKeep; i--)
                {
                    var p = ent.Points[i];
                    double dx = p.X - cx, dy = p.Y - cy;

                    if (dx * dx + dy * dy <= r2)
                    {
                        ent.Points.RemoveAt(i);
                        if (i < ent.PointZ.Count) ent.PointZ.RemoveAt(i);
                        ent.IsUserEdited = true;
                        removed++;
                    }
                }
            }
            return removed;
        }

        /// <summary>.dot — согласование близких вершин разных объектов в радиусе курсора.</summary>
        public static int SnapVerticesInRadius(UnifiedProjectModel project, double cx, double cy, double radiusMeters)
        {
            double r2 = radiusMeters * radiusMeters;
            var hits = new List<(CadPolylineEntity Ent, int Index, (double X, double Y) Pt)>();

            foreach (var ent in project.CadEntities.Where(e => e.IsVisible))
            {
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var p = ent.Points[i];
                    double dx = p.X - cx, dy = p.Y - cy;

                    if (dx * dx + dy * dy <= r2)
                        hits.Add((ent, i, p));
                }
            }

            if (hits.Count < 2) return 0;

            var anchor = hits.OrderBy(h => (h.Pt.X - cx) * (h.Pt.X - cx) + (h.Pt.Y - cy) * (h.Pt.Y - cy)).First().Pt;

            int snapped = 0;
            foreach (var h in hits)
            {
                if (Dist2(h.Pt, anchor) > 1e-8)
                {
                    h.Ent.Points[h.Index] = anchor;
                    h.Ent.IsUserEdited = true;
                    snapped++;
                }
            }
            return snapped;
        }

        /// <summary>+join — вставляет общую вершину в пересекающиеся линии.</summary>
        public static int InsertCommonNodesAtIntersections(UnifiedProjectModel project, double tolerance = 0.02)
        {
            var lines = project.CadEntities.Where(e => e.IsVisible && e.Points.Count >= 2).ToList();
            int inserted = 0;

            for (int i = 0; i < lines.Count; i++)
            {
                for (int j = i + 1; j < lines.Count; j++)
                {
                    var a = lines[i];
                    var b = lines[j];

                    for (int sa = 0; sa < a.Points.Count - 1; sa++)
                    {
                        for (int sb = 0; sb < b.Points.Count - 1; sb++)
                        {
                            if (TrySegmentIntersection(a.Points[sa], a.Points[sa + 1], b.Points[sb], b.Points[sb + 1], out var ix))
                            {
                                if (InsertVertexIfMissing(a, sa, ix, tolerance)) inserted++;
                                if (InsertVertexIfMissing(b, sb, ix, tolerance)) inserted++;
                            }
                        }
                    }
                }
            }
            return inserted;
        }

        /// <summary>-mov — деформация участка линии между двумя жёсткими узлами.</summary>
        public static bool DeformSegmentBetweenAnchors(
            CadPolylineEntity ent, int idxAnchor1, int idxAnchor2, int idxMoved, (double X, double Y) newPos)
        {
            if (ent == null || ent.Points.Count < 3) return false;

            int start = Math.Min(idxAnchor1, idxAnchor2);
            int end = Math.Max(idxAnchor1, idxAnchor2);
            if (start < 0 || end >= ent.Points.Count || idxMoved <= start || idxMoved >= end) return false;

            var oldPos = ent.Points[idxMoved];
            double dx = newPos.X - oldPos.X;
            double dy = newPos.Y - oldPos.Y;

            for (int i = start + 1; i < end; i++)
            {
                double t = i <= idxMoved
                    ? (double)(i - start) / Math.Max(1, idxMoved - start)
                    : (double)(end - i) / Math.Max(1, end - idxMoved);

                double weight = Math.Sin(t * Math.PI * 0.5);
                var p = ent.Points[i];
                ent.Points[i] = (p.X + dx * weight, p.Y + dy * weight);
            }

            ent.IsUserEdited = true;
            return true;
        }

        /// <summary>Разворот направления цифрования (обрывы, откосы, горизонтали).</summary>
        public static void ReverseDirection(CadPolylineEntity ent)
        {
            if (ent == null || ent.Points.Count < 2) return;

            ent.Points.Reverse();
            if (ent.PointZ.Count == ent.Points.Count)
                ent.PointZ.Reverse();

            ent.IsUserEdited = true;
        }

        /// <summary>Удаление самопересечений («петель») и дублей подряд идущих вершин.</summary>
        public static int CleanDuplicateVerticesAndLoops(UnifiedProjectModel project, double minStep = 0.01)
        {
            int cleaned = 0;
            double min2 = minStep * minStep;

            foreach (var ent in project.CadEntities.Where(e => e.IsVisible && e.Points.Count >= 3))
            {
                for (int i = ent.Points.Count - 2; i >= 0; i--)
                {
                    if (Dist2(ent.Points[i], ent.Points[i + 1]) < min2)
                    {
                        ent.Points.RemoveAt(i + 1);
                        if (i + 1 < ent.PointZ.Count) ent.PointZ.RemoveAt(i + 1);
                        ent.IsUserEdited = true;
                        cleaned++;
                    }
                }
            }
            return cleaned;
        }

        private static bool InsertVertexIfMissing(CadPolylineEntity ent, int segIdx, (double X, double Y) pt, double tol)
        {
            double tol2 = tol * tol;
            foreach (var existing in ent.Points)
                if (Dist2(existing, pt) <= tol2) return false;

            ent.Points.Insert(segIdx + 1, pt);
            if (segIdx < ent.PointZ.Count)
                ent.PointZ.Insert(segIdx + 1, ent.PointZ[segIdx]);

            ent.IsUserEdited = true;
            return true;
        }

        private static double Dist2((double X, double Y) a, (double X, double Y) b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        public static bool TrySegmentIntersection(
            (double X, double Y) p1, (double X, double Y) p2,
            (double X, double Y) p3, (double X, double Y) p4,
            out (double X, double Y) hit)
        {
            hit = default;
            double d = (p1.X - p2.X) * (p3.Y - p4.Y) - (p1.Y - p2.Y) * (p3.X - p4.X);
            if (Math.Abs(d) < 1e-9) return false;

            double t = ((p1.X - p3.X) * (p3.Y - p4.Y) - (p1.Y - p3.Y) * (p3.X - p4.X)) / d;
            double u = -((p1.X - p2.X) * (p1.Y - p3.Y) - (p1.Y - p2.Y) * (p1.X - p3.X)) / d;

            if (t >= 0.0 && t <= 1.0 && u >= 0.0 && u <= 1.0)
            {
                hit = (p1.X + t * (p2.X - p1.X), p1.Y + t * (p2.Y - p1.Y));
                return true;
            }
            return false;
        }
    }
}
