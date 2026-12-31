using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ExpertNormCAD.Core;
using SkiaSharp;

namespace ExpertNormCAD.Engines
{
    public sealed class TopologyIssueMark
    {
        public Point WorldPt { get; set; }
        public string Message { get; set; } = "";
        public bool IsSelfIntersection { get; set; }
    }

    public static class CameralRealtimeTopologyGuard
    {
        public static List<TopologyIssueMark> InspectDraftAndEntity(
            IReadOnlyList<(double X, double Y)> pts,
            bool isClosed,
            double sharpAngleThresholdDeg)
        {
            var issues = new List<TopologyIssueMark>();
            if (pts == null || pts.Count < 3) return issues;

            var list = pts.ToList();
            if (isClosed && list.Count >= 3 &&
                Math.Sqrt(Math.Pow(list[0].X - list[^1].X, 2) + Math.Pow(list[0].Y - list[^1].Y, 2)) > 1e-4)
                list.Add(list[0]);

            // 1. Проверка острых углов между смежными рёбрами
            int vertexLimit = isClosed ? list.Count - 1 : list.Count - 1;
            for (int i = 1; i < vertexLimit; i++)
            {
                var prev = list[i - 1];
                var curr = list[i];
                var next = (i + 1 < list.Count) ? list[i + 1] : list[0];

                Vector v1 = new(prev.X - curr.X, prev.Y - curr.Y);
                Vector v2 = new(next.X - curr.X, next.Y - curr.Y);
                if (v1.Length < 1e-4 || v2.Length < 1e-4) continue;

                double deg = Math.Abs(Vector.AngleBetween(v1, v2));
                if (deg < sharpAngleThresholdDeg)
                {
                    issues.Add(new TopologyIssueMark
                    {
                        WorldPt = new Point(curr.X, curr.Y),
                        Message = $"Острый угол {deg:0.0}° (порог {sharpAngleThresholdDeg:0}°)",
                        IsSelfIntersection = false
                    });
                }
            }

            // 2. Проверка самопересечений несмежных рёбер
            int segCount = list.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                for (int j = i + 2; j < segCount; j++)
                {
                    if (isClosed && i == 0 && j == segCount - 1) continue;
                    if (TrySegmentIntersect(list[i], list[i + 1], list[j], list[j + 1], out var hit))
                    {
                        issues.Add(new TopologyIssueMark
                        {
                            WorldPt = hit,
                            Message = "Самопересечение контура!",
                            IsSelfIntersection = true
                        });
                    }
                }
            }
            return issues;
        }

        private static bool TrySegmentIntersect(
            (double X, double Y) a, (double X, double Y) b,
            (double X, double Y) c, (double X, double Y) d,
            out Point intersection)
        {
            intersection = new Point();
            double d1x = b.X - a.X, d1y = b.Y - a.Y;
            double d2x = d.X - c.X, d2y = d.Y - c.Y;
            double denom = d1x * d2y - d1y * d2x;
            if (Math.Abs(denom) < 1e-9) return false;

            double t = ((c.X - a.X) * d2y - (c.Y - a.Y) * d2x) / denom;
            double u = ((c.X - a.X) * d1y - (c.Y - a.Y) * d1x) / denom;
            if (t > 1e-4 && t < 1.0 - 1e-4 && u > 1e-4 && u < 1.0 - 1e-4)
            {
                intersection = new Point(a.X + t * d1x, a.Y + t * d1y);
                return true;
            }
            return false;
        }

        public static void DrawIssuesAndCursorTooltip(
            SKCanvas canvas,
            IReadOnlyList<TopologyIssueMark> issues,
            Point cursorScreen,
            string? hoverTooltipText,
            Func<double, double, (float SX, float SY)> worldToScreen)
        {
            if (issues != null && issues.Count > 0)
            {
                using var errStroke = new SKPaint { Style = SKPaintStyle.Stroke, Color = SKColors.OrangeRed, StrokeWidth = 2.4f, IsAntialias = true };
                using var errFill = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(239, 68, 68, 70), IsAntialias = true };

                foreach (var iss in issues)
                {
                    var sp = worldToScreen(iss.WorldPt.X, iss.WorldPt.Y);
                    canvas.DrawCircle(sp.SX, sp.SY, 10f, errFill);
                    canvas.DrawCircle(sp.SX, sp.SY, 10f, errStroke);
                    canvas.DrawLine(sp.SX - 6f, sp.SY - 6f, sp.SX + 6f, sp.SY + 6f, errStroke);
                    canvas.DrawLine(sp.SX - 6f, sp.SY + 6f, sp.SX + 6f, sp.SY - 6f, errStroke);
                }
            }

            if (!string.IsNullOrWhiteSpace(hoverTooltipText))
            {
                using var font = new SKFont(SKTypeface.Default, 11.5f);
                float textW = font.MeasureText(hoverTooltipText);
                float boxX = (float)cursorScreen.X + 16f;
                float boxY = (float)cursorScreen.Y + 16f;

                using var bg = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(15, 23, 42, 235), IsAntialias = true };
                using var bd = new SKPaint { Style = SKPaintStyle.Stroke, Color = new SKColor(56, 189, 248, 220), StrokeWidth = 1.2f, IsAntialias = true };
                using var fg = new SKPaint { Color = SKColors.WhiteSmoke, IsAntialias = true };

                var rect = new SKRect(boxX, boxY, boxX + textW + 14f, boxY + 24f);
                canvas.DrawRoundRect(rect, 4f, 4f, bg);
                canvas.DrawRoundRect(rect, 4f, 4f, bd);
                canvas.DrawText(hoverTooltipText, boxX + 7f, boxY + 16f, SKTextAlign.Left, font, fg);
            }
        }
    }
}
