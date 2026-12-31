using System;
using System.Collections.Generic;
using System.Linq;
using ExpertNormCAD.Core;
using SkiaSharp;

namespace ExpertNormCAD.Engines
{
    public static class CameralGostSymbolsRenderer
    {
        public static bool RenderEntity(
            SKCanvas canvas,
            CadPolylineEntity ent,
            ObjClassifierItem obj,
            CameralEditorSettingsV2 settings,
            float zoom,
            Func<double, double, (float SX, float SY)> worldToScreen,
            SKPath sharedPath)
        {
            bool isProjected = ent.WorkStatus == EngineeringWorkStatus.Projected ||
                               (ent.LayerName != null && ent.LayerName.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase));
            var strokeColor = isProjected ? new SKColor(244, 63, 94) : SKColor.Parse(obj.HexColor);
            float baseWidth = settings.ThinLinesMode ? 1.0f : (float)Math.Max(1.2, obj.LineWidth);

            // 1. ТОЧЕЧНЫЕ УСЛОВНЫЕ ЗНАКИ ГОСТ
            if (obj.GeomKind == ObjGeometryKind.Point)
            {
                var p = ent.Points[0];
                if (ent.Points.Count >= 2)
                    p = ((ent.Points[0].X + ent.Points[1].X) * 0.5, (ent.Points[0].Y + ent.Points[1].Y) * 0.5);
                var sp = worldToScreen(p.X, p.Y);
                DrawGostPointSymbol(canvas, sp.SX, sp.SY, ent, obj, strokeColor, baseWidth, settings);
                return true;
            }

            // 2. ПЛОЩАДНЫЕ (P) И ЛИНЕЙНЫЕ (L) ОБЪЕКТЫ
            bool isArea = obj.GeomKind == ObjGeometryKind.Polygon || obj.GeomKind == ObjGeometryKind.Rect90;
            sharedPath.Rewind();
            var screenPts = new List<(float SX, float SY)>(ent.Points.Count);
            for (int i = 0; i < ent.Points.Count; i++)
            {
                var sp = worldToScreen(ent.Points[i].X, ent.Points[i].Y);
                screenPts.Add(sp);
                if (i == 0) sharedPath.MoveTo(sp.SX, sp.SY);
                else sharedPath.LineTo(sp.SX, sp.SY);
            }
            if (isArea && screenPts.Count >= 3)
                sharedPath.Close();

            // Заливка и заполняющая штриховка ГОСТ внутри площадных объектов
            if (isArea && screenPts.Count >= 3)
            {
                if (settings.FillPolygons)
                {
                    using var fillPaint = new SKPaint
                    {
                        Style = SKPaintStyle.Fill,
                        Color = SKColor.Parse(obj.FillHex),
                        IsAntialias = true
                    };
                    canvas.DrawPath(sharedPath, fillPaint);
                }
                if (!settings.ThinLinesMode)
                    DrawAreaHatchPattern(canvas, sharedPath, screenPts, obj.Code, strokeColor);
            }

            // Контур / осевая линия
            using var linePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = strokeColor,
                StrokeWidth = baseWidth,
                IsAntialias = true
            };
            if (obj.IsDashed && !settings.ThinLinesMode)
                linePaint.PathEffect = SKPathEffect.CreateDash(new[] { 9f, 5f }, 0f);

            canvas.DrawPath(sharedPath, linePaint);

            // Специальные штрихи и буквенные разрывы вдоль линий по ГОСТ
            if (!settings.ThinLinesMode && screenPts.Count >= 2)
                DrawLineDecorations(canvas, screenPts, obj.Code, strokeColor, baseWidth);

            return true;
        }

        private static void DrawGostPointSymbol(
            SKCanvas canvas, float sx, float sy,
            CadPolylineEntity ent, ObjClassifierItem obj,
            SKColor color, float width, CameralEditorSettingsV2 settings)
        {
            using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, Color = color, StrokeWidth = width, IsAntialias = true };
            using var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = color, IsAntialias = true };

            if (obj.Code.StartsWith("111")) // Пункт ГГС — треугольник с точкой внутри
            {
                using var tri = new SKPath();
                tri.MoveTo(sx, sy - 7f);
                tri.LineTo(sx + 6.5f, sy + 5f);
                tri.LineTo(sx - 6.5f, sy + 5f);
                tri.Close();
                canvas.DrawPath(tri, stroke);
                canvas.DrawCircle(sx, sy + 1f, 1.8f, fill);
            }
            else if (obj.Code.StartsWith("112")) // Репер — квадрат с точкой
            {
                canvas.DrawRect(sx - 5f, sy - 5f, 10f, 10f, stroke);
                canvas.DrawCircle(sx, sy, 1.8f, fill);
            }
            else if (obj.Code.StartsWith("71400010")) // Колодец смотровой
            {
                canvas.DrawCircle(sx, sy, 5.2f, stroke);
                canvas.DrawCircle(sx, sy, 2.0f, stroke);
            }
            else if (obj.Code.StartsWith("71400020")) // Опора ЛЭП / связи
            {
                canvas.DrawCircle(sx, sy, 4.5f, stroke);
                canvas.DrawLine(sx - 7f, sy, sx + 7f, sy, stroke);
            }
            else if (obj.Code.StartsWith("91100040")) // Отдельное дерево
            {
                canvas.DrawCircle(sx, sy, 5.5f, stroke);
                canvas.DrawCircle(sx, sy, 1.5f, fill);
                canvas.DrawLine(sx, sy + 5.5f, sx + 4f, sy + 9f, stroke);
            }
            else // Пикеты, отметки высот, кресты
            {
                canvas.DrawCircle(sx, sy, 2.5f, fill);
                canvas.DrawLine(sx - 5f, sy, sx + 5f, sy, stroke);
                canvas.DrawLine(sx, sy - 5f, sx, sy + 5f, stroke);
            }

            // Вынос отметки Z или подписи рядом с точечным знаком
            if (settings.ShowAttributes && ent.PointZ.Count > 0 && Math.Abs(ent.PointZ[0]) > 1e-3)
            {
                float fontSize = (float)(10.5 * settings.FontScaleFactor);
                using var font = new SKFont(SKTypeface.Default, fontSize);
                using var txt = new SKPaint { Color = SKColors.WhiteSmoke, IsAntialias = true };
                canvas.DrawText(ent.PointZ[0].ToString("0.00"), sx + 7f, sy - 3f, SKTextAlign.Left, font, txt);
            }
        }

        private static void DrawLineDecorations(
            SKCanvas canvas, List<(float SX, float SY)> pts, string code, SKColor color, float width)
        {
            using var decPaint = new SKPaint { Style = SKPaintStyle.Stroke, Color = color, StrokeWidth = Math.Max(1.0f, width * 0.85f), IsAntialias = true };
            using var decFill = new SKPaint { Style = SKPaintStyle.Fill, Color = color, IsAntialias = true };

            string? netLetter = code switch
            {
                "71100010" => "В",
                "71100020" => "К",
                "71100030" => "КЛ",
                "71100040" => "Т",
                "71100050" => "Г",
                "71200010" => "Э",
                "71200020" => "СС",
                _ => null
            };

            double stepPx = netLetter != null ? 95.0 : (code.StartsWith("312") ? 14.0 : 18.0);
            double acc = stepPx * 0.5;
            int tickIdx = 0;

            for (int i = 0; i + 1 < pts.Count; i++)
            {
                float x1 = pts[i].SX, y1 = pts[i].SY;
                float x2 = pts[i + 1].SX, y2 = pts[i + 1].SY;
                double sdx = x2 - x1, sdy = y2 - y1;
                double segLen = Math.Sqrt(sdx * sdx + sdy * sdy);
                if (segLen < 2.0) continue;

                float ux = (float)(sdx / segLen), uy = (float)(sdy / segLen);
                float nx = -uy, ny = ux;

                while (acc < segLen)
                {
                    float px = (float)(x1 + ux * acc);
                    float py = (float)(y1 + uy * acc);

                    if (netLetter != null)
                    {
                        using var bg = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(14, 17, 23, 235) };
                        using var font = new SKFont(SKTypeface.Default, 10.5f);
                        canvas.DrawCircle(px, py, 8.5f, bg);
                        canvas.DrawText(netLetter, px, py + 3.5f, SKTextAlign.Center, font, decFill);
                    }
                    else if (code == "31200010" || code == "31200020")
                    {
                        float len = (tickIdx % 2 == 0) ? 9f : 4.5f;
                        canvas.DrawLine(px, py, px + nx * len, py + ny * len, decPaint);
                    }
                    else if (code == "31200040" || code == "31200050")
                    {
                        using var tooth = new SKPath();
                        tooth.MoveTo(px - ux * 3f, py - uy * 3f);
                        tooth.LineTo(px + ux * 3f, py + uy * 3f);
                        tooth.LineTo(px + nx * 7f, py + ny * 7f);
                        tooth.Close();
                        canvas.DrawPath(tooth, decFill);
                    }
                    else if (code.StartsWith("811"))
                    {
                        canvas.DrawLine(px - nx * 4.5f, py - ny * 4.5f, px + nx * 4.5f, py + ny * 4.5f, decPaint);
                    }
                    else if (code.StartsWith("921"))
                    {
                        canvas.DrawLine(px - nx * 3.5f, py - ny * 3.5f, px + nx * 3.5f, py + ny * 3.5f, decPaint);
                    }

                    tickIdx++;
                    acc += stepPx;
                }
                acc -= segLen;
            }
        }

        private static void DrawAreaHatchPattern(
            SKCanvas canvas, SKPath clipPoly, List<(float SX, float SY)> pts, string code, SKColor color)
        {
            bool isSwamp = code.StartsWith("611");
            bool isSandOrGravel = code.StartsWith("612");
            bool isForestOrBush = code.StartsWith("911");
            bool isMeadowOrOrchard = code.StartsWith("912");
            if (!isSwamp && !isSandOrGravel && !isForestOrBush && !isMeadowOrOrchard) return;

            float minX = pts.Min(p => p.SX), maxX = pts.Max(p => p.SX);
            float minY = pts.Min(p => p.SY), maxY = pts.Max(p => p.SY);
            if (maxX - minX < 14 || maxY - minY < 14 || maxX - minX > 2600 || maxY - minY > 2600) return;

            canvas.Save();
            canvas.ClipPath(clipPoly);

            using var hatchPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = color.WithAlpha(195),
                StrokeWidth = 1.15f,
                IsAntialias = true
            };

            float stepX = isSwamp ? 26f : (isSandOrGravel ? 15f : 28f);
            float stepY = isSwamp ? 14f : (isSandOrGravel ? 15f : 26f);
            int row = 0;

            for (float y = minY + 7f; y < maxY - 4f; y += stepY)
            {
                float offsetX = (row % 2 == 1) ? stepX * 0.5f : 0f;
                for (float x = minX + 7f + offsetX; x < maxX - 4f; x += stepX)
                {
                    if (isSwamp)
                    {
                        canvas.DrawLine(x - 7f, y, x + 7f, y, hatchPaint);
                        if (code == "61100010")
                            canvas.DrawLine(x - 5f, y + 3f, x + 5f, y + 3f, hatchPaint);
                        else if (code == "61100030")
                            canvas.DrawLine(x, y - 3f, x, y + 3f, hatchPaint);
                    }
                    else if (code == "91100010")
                    {
                        canvas.DrawCircle(x, y, 4.2f, hatchPaint);
                        canvas.DrawLine(x, y + 4.2f, x, y + 7.2f, hatchPaint);
                    }
                    else if (code == "91100020")
                    {
                        canvas.DrawCircle(x, y, 2.5f, hatchPaint);
                    }
                    else if (code == "91200010")
                    {
                        canvas.DrawLine(x - 2f, y + 3f, x - 2f, y - 3f, hatchPaint);
                        canvas.DrawLine(x + 2f, y + 3f, x + 2f, y - 3f, hatchPaint);
                    }
                    else if (code == "91200020")
                    {
                        canvas.DrawCircle(x, y, 3.2f, hatchPaint);
                    }
                    else if (code == "61200020")
                    {
                        canvas.DrawOval(new SKRect(x - 2.5f, y - 1.5f, x + 2.5f, y + 1.5f), hatchPaint);
                    }
                    else
                    {
                        canvas.DrawCircle(x, y, 1.0f, hatchPaint);
                    }
                }
                row++;
            }
            canvas.Restore();
        }
    }
}
