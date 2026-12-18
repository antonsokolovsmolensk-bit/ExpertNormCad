using ACadSharp;
using ACadSharp.Entities;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Documents;

namespace FrankenPlan
{
    public enum AuditIssueSeverity
    {
        Warning,
        Error
    }

    public class CadAuditIssue
    {
        public int Index { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public int PageNumber { get; set; }
        public string Category { get; set; } = "";
        public string Description { get; set; } = "";
        public AuditIssueSeverity Severity { get; set; }
    }

    public static class CadDataAuditor
    {
        private static readonly Regex NumberRegex = new(@"[-+]?\d+[.,]\d{2,3}", RegexOptions.Compiled);

        private static double Dist(double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        public static List<CadAuditIssue> Analyze(CadLayoutPlan plan)
        {
            var issues = new List<CadAuditIssue>();
            if (plan?.Document == null) return issues;

            var doc = plan.Document;
            double unitScale = plan.UnitToMm >= 500.0 ? 1.0 : 0.001;

            var spotHeights = new List<(double x, double y, double z, string raw)>();
            var pipeMarks = new List<(double x, double y, double z, string kind, string raw)>();
            var allTexts = new List<(double x, double y, string text)>();
            var netPolylines = new List<(string layer, List<(double x, double y)> pts)>();
            var nodePoints = new List<(double x, double y)>();

            foreach (var ent in doc.Entities)
            {
                string layer = (ent.Layer?.Name ?? "").ToLowerInvariant();
                bool isIgnoredLayer = layer.Contains("трав") || layer.Contains("раст") || layer.Contains("газон") ||
                                      layer.Contains("откос") || layer.Contains("рельеф") || layer.Contains("гориз") ||
                                      layer.Contains("границ") || layer.Contains("контур") || layer.Contains("рамк");


                bool isUtilityLayer = !isIgnoredLayer && (
                                      layer.Contains("кабел") || layer.Contains("водопров") || layer.Contains("канализ") ||
                                      layer.Contains("тепло") || layer.Contains("газопр") || layer.Contains("связ") ||
                                      layer.Contains("сеть") || layer.Contains("сети") || layer.Contains("ливнев") ||
                                      layer.Contains("дренаж") || layer.Contains("труб") || layer.Contains("кл-") || layer.Contains("вл-"));


                if (ent is TextEntity te && !string.IsNullOrWhiteSpace(te.Value))
                {
                    string clean = CleanText(te.Value);
                    allTexts.Add((te.InsertPoint.X, te.InsertPoint.Y, clean));
                    ClassifyElevationText(te.InsertPoint.X, te.InsertPoint.Y, clean, spotHeights, pipeMarks);
                }
                else if (ent is MText mte && !string.IsNullOrWhiteSpace(mte.Value))
                {
                    string clean = CleanText(mte.Value);
                    allTexts.Add((mte.InsertPoint.X, mte.InsertPoint.Y, clean));
                    ClassifyElevationText(mte.InsertPoint.X, mte.InsertPoint.Y, clean, spotHeights, pipeMarks);
                }
                else if (ent is Insert ins)
                {
                    nodePoints.Add((ins.InsertPoint.X, ins.InsertPoint.Y));
                }
                else if (ent is Circle c)
                {
                    nodePoints.Add((c.Center.X, c.Center.Y));
                }
                else if (ent is LwPolyline lw && lw.Vertices.Count >= 2 && isUtilityLayer)
                {
                    var pts = lw.Vertices.Select(v => (v.Location.X, v.Location.Y)).ToList();
                    if (lw.IsClosed && pts.Count > 2) pts.Add(pts.First());
                    netPolylines.Add((layer, pts));
                }
                else if (ent is Polyline2D p2 && p2.Vertices.Count >= 2 && isUtilityLayer)
                {
                    var pts = p2.Vertices.Select(v => (v.Location.X, v.Location.Y)).ToList();
                    if (p2.IsClosed && pts.Count > 2) pts.Add(pts.First());
                    netPolylines.Add((layer, pts));
                }
                else if (ent is Line ln && isUtilityLayer)
                {
                    netPolylines.Add((layer, new List<(double x, double y)>
                    {
                        (ln.StartPoint.X, ln.StartPoint.Y),
                        (ln.EndPoint.X, ln.EndPoint.Y)
                    }));
                }
            }

            // 1. Скачки отметок высот относительно ближайших соседей (18 м)
            double searchRadius = 18.0 / unitScale;
            foreach (var pt in spotHeights)
            {
                var neighbors = new List<double>();
                foreach (var other in spotHeights)
                {
                    if (Math.Abs(other.x - pt.x) < 1e-4 && Math.Abs(other.y - pt.y) < 1e-4) continue;
                    if (Dist(other.x, other.y, pt.x, pt.y) <= searchRadius)
                        neighbors.Add(other.z);
                }

                if (neighbors.Count >= 3)
                {
                    neighbors.Sort();
                    double median = neighbors[neighbors.Count / 2];
                    double diff = pt.z - median;
                    if (Math.Abs(diff) >= 4.5)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = pt.x,
                            Y = pt.y,
                            Category = "Скачок высоты",
                            Severity = Math.Abs(diff) >= 4.0 ? AuditIssueSeverity.Error : AuditIssueSeverity.Warning,
                            Description = $"Отметка {pt.z:F2} отличается на {diff:+0.00;-0.00} м от соседних пикетов (медиана {median:F2})."
                        });
                    }
                }
            }

            // 2. Согласованность отметок колодцев и труб (люк / верх трубы / лоток)
            double wellRadius = 2.8 / unitScale;
            for (int i = 0; i < pipeMarks.Count; i++)
            {
                var m1 = pipeMarks[i];
                for (int j = i + 1; j < pipeMarks.Count; j++)
                {
                    var m2 = pipeMarks[j];
                    if (Dist(m1.x, m1.y, m2.x, m2.y) > wellRadius) continue;

                    if (m1.kind == "люк" && (m2.kind == "в.тр" || m2.kind == "дно") && m1.z < m2.z)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = m1.x,
                            Y = m1.y,
                            Category = "Колодец / глубина",
                            Severity = AuditIssueSeverity.Error,
                            Description = $"Отметка люка ({m1.z:F2}) ниже отметки трубы/лотка ({m2.z:F2})."
                        });
                    }
                    else if (m2.kind == "люк" && (m1.kind == "в.тр" || m1.kind == "дно") && m2.z < m1.z)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = m2.x,
                            Y = m2.y,
                            Category = "Колодец / глубина",
                            Severity = AuditIssueSeverity.Error,
                            Description = $"Отметка люка ({m2.z:F2}) ниже отметки трубы/лотка ({m1.z:F2})."
                        });
                    }

                    if (m1.kind == "в.тр" && m2.kind == "дно" && m1.z < m2.z - 0.02)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = m1.x,
                            Y = m1.y,
                            Category = "Труба / лоток",
                            Severity = AuditIssueSeverity.Error,
                            Description = $"Верх трубы ({m1.z:F2}) ниже лотка/дна ({m2.z:F2}) в одном колодце."
                        });
                    }
                    else if (m2.kind == "в.тр" && m1.kind == "дно" && m2.z < m1.z - 0.02)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = m2.x,
                            Y = m2.y,
                            Category = "Труба / лоток",
                            Severity = AuditIssueSeverity.Error,
                            Description = $"Верх трубы ({m2.z:F2}) ниже лотка/дна ({m1.z:F2}) в одном колодце."
                        });
                    }

                    if (m1.kind == "люк" && m2.kind == "в.тр")
                    {
                        double depth = m1.z - m2.z;
                        if (depth >= 0 && (depth < 0.35 || depth > 9.0))
                        {
                            issues.Add(new CadAuditIssue
                            {
                                X = m1.x,
                                Y = m1.y,
                                Category = "Глубина заложения",
                                Severity = AuditIssueSeverity.Warning,
                                Description = $"Нетипичная глубина до верха трубы: {depth:F2} м (люк {m1.z:F2}, в.тр. {m2.z:F2})."
                            });
                        }
                    }
                }
            }

            // 3. Геометрия коммуникаций (острые шпильки и висячие обрывы)
            double minSegM = 0.8 / unitScale;
            double snapTol = 1.2 / unitScale;
            var allEndpoints = new List<(double x, double y, string layer)>();

            foreach (var net in netPolylines)
            {
                var pts = net.pts;
                if (pts.Count >= 2)
                {
                    var pFirst = pts.First();
                    var pLast = pts.Last();
                    bool isClosed = Dist(pFirst.x, pFirst.y, pLast.x, pLast.y) < 1e-3;
                    if (!isClosed)
                    {
                        allEndpoints.Add((pFirst.x, pFirst.y, net.layer));
                        allEndpoints.Add((pLast.x, pLast.y, net.layer));
                    }
                }
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    double dx1 = pts[i].x - pts[i - 1].x, dy1 = pts[i].y - pts[i - 1].y;
                    double dx2 = pts[i + 1].x - pts[i].x, dy2 = pts[i + 1].y - pts[i].y;
                    double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                    double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                    if (len1 < 1e-4 || len2 < 1e-4) continue;
                    double cosA = (dx1 * dx2 + dy1 * dy2) / (len1 * len2);
                    if (cosA < -0.82 && (len1 < minSegM * 3 || len2 < minSegM * 3))
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = pts[i].x,
                            Y = pts[i].y,
                            Category = "Излом сети",
                            Severity = AuditIssueSeverity.Warning,
                            Description = $"Резкий обратный излом линии коммуникации (слой «{net.layer}»)."
                        });
                    }
                }
            }
            double marginEdge = 12.0 / unitScale;
            for (int i = 0; i < allEndpoints.Count; i++)
            {
                var ep = allEndpoints[i];
                if (ep.x <= plan.WorldMinX + marginEdge || ep.x >= plan.WorldMaxX - marginEdge ||
                ep.y <= plan.WorldMinY + marginEdge || ep.y >= plan.WorldMaxY - marginEdge)
                    continue;
                bool connected = false;
                for (int j = 0; j < allEndpoints.Count; j++)
                {
                    if (i == j) continue;
                    if (Dist(ep.x, ep.y, allEndpoints[j].x, allEndpoints[j].y) <= snapTol)
                    {
                        connected = true;
                        break;
                    }
                }
                if (!connected)
                    connected = nodePoints.Any(np => Dist(ep.x, ep.y, np.x, np.y) <= snapTol * 1.5);
                if (!connected)
                {
                    issues.Add(new CadAuditIssue
                    {
                        X = ep.x,
                        Y = ep.y,
                        Category = "Обрыв коммуникации",
                        Severity = AuditIssueSeverity.Warning,
                        Description = $"Линия сети (слой «{ep.layer}») обрывается без колодца/опоры и стыковки."
                    });
                }
            }
            // 4. Дублирующиеся одинаковые отметки (< 0.15 м)
            double dupTol = 0.15 / unitScale;
            for (int i = 0; i < allTexts.Count; i++)
            {
                for (int j = i + 1; j < allTexts.Count; j++)
                {
                    if (allTexts[i].text == allTexts[j].text &&
                    Dist(allTexts[i].x, allTexts[i].y, allTexts[j].x, allTexts[j].y) <= dupTol)
                    {
                        issues.Add(new CadAuditIssue
                        {
                            X = allTexts[i].x,
                            Y = allTexts[i].y,
                            Category = "Дубль подписи",
                            Severity = AuditIssueSeverity.Warning,
                            Description = $"Задвоенная подпись «{allTexts[i].text}» в одной точке."
                        });
                        break;
                    }
                }
            }
            var finalIssues = new List<CadAuditIssue>();

            double clusterTol = 2.0 / unitScale;
            foreach (var rawIss in issues)
            {
                if (finalIssues.Any(f => f.Category == rawIss.Category && Dist(f.X, f.Y, rawIss.X, rawIss.Y) < clusterTol))
                    continue;
                var tile = plan.Tiles.FirstOrDefault(t =>
                rawIss.X >= t.MinX && rawIss.X <= t.MaxX &&
                rawIss.Y >= t.MinY && rawIss.Y <= t.MaxY);
                rawIss.PageNumber = tile?.PageNumber ?? 0;
                rawIss.Index = finalIssues.Count + 1;
                finalIssues.Add(rawIss);
            }
            return finalIssues;
        }
        public static void DrawAuditMarkers(SKCanvas canvas, List<CadAuditIssue> issues, Func<double, float> toX, Func<double, float> toY, float scaleFactor = 1.0f)
        {
            if (issues == null || issues.Count == 0) return;
            using var ringPaint = new SKPaint
            {
                Color = new SKColor(230, 20, 20, 235),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.4f * scaleFactor,
                IsAntialias = true
            };
            using var fillBadge = new SKPaint
            {
                Color = new SKColor(220, 20, 20, 240),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var txtWhite = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true
            };
            using var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), 10.5f * scaleFactor);
            foreach (var iss in issues)
            {
                float px = toX(iss.X);
                float py = toY(iss.Y);
                canvas.DrawCircle(px, py, 14f * scaleFactor, ringPaint);
                canvas.DrawCircle(px + 12f * scaleFactor, py - 12f * scaleFactor, 8.5f * scaleFactor, fillBadge);
                canvas.DrawText(iss.Index.ToString(), px + 12f * scaleFactor, py - 8.5f * scaleFactor, SKTextAlign.Center, font, txtWhite);
            }
        }

        public static void DrawManualQuestionMarkers(SKCanvas canvas, List<CadAuditIssue> questions, Func<double, float> toX, Func<double, float> toY, float scaleFactor = 1.0f)
        {
            if (questions == null || questions.Count == 0) return;

            using var ringPaint = new SKPaint
            {
                Color = new SKColor(20, 100, 230, 240),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.4f * scaleFactor,
                IsAntialias = true
            };
            using var fillBadge = new SKPaint
            {
                Color = new SKColor(20, 90, 220, 245),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var labelBg = new SKPaint
            {
                Color = new SKColor(15, 45, 110, 220),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var txtWhite = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true
            };
            using var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), 10.5f * scaleFactor);
            using var textFont = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Normal), 10.0f * scaleFactor);

            foreach (var q in questions)
            {
                float px = toX(q.X);
                float py = toY(q.Y);
                canvas.DrawCircle(px, py, 14f * scaleFactor, ringPaint);
                canvas.DrawCircle(px + 12f * scaleFactor, py - 12f * scaleFactor, 9.5f * scaleFactor, fillBadge);
                canvas.DrawText($"?{q.Index}", px + 12f * scaleFactor, py - 8.5f * scaleFactor, SKTextAlign.Center, font, txtWhite);

                if (!string.IsNullOrWhiteSpace(q.Description))
                {
                    float tx = px + 24f * scaleFactor;
                    float ty = py - 8.5f * scaleFactor;
                    float tw = textFont.MeasureText(q.Description);
                    float pad = 3.5f * scaleFactor;
                    canvas.DrawRoundRect(
                        new SKRect(tx - pad, ty - 10f * scaleFactor, tx + tw + pad, ty + pad),
                        3f * scaleFactor, 3f * scaleFactor, labelBg);
                    canvas.DrawText(q.Description, tx, ty, SKTextAlign.Left, textFont, txtWhite);
                }
            }
        }

        private static string CleanText(string raw)
        {
            string s = raw.Replace(@"\P", " ").Replace(@"\~", " ");
            s = Regex.Replace(s, @"\\U\+([0-9A-Fa-f]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
            s = Regex.Replace(s, @"\\[fFhHwWcCaAtTqQ][^;]*;", "");
            s = Regex.Replace(s, @"\\[LlOoKk]", "");

            return s.Replace("{", "").Replace("}", "").Trim();
        }
        private static void ClassifyElevationText(
    double x, double y, string text,
    List<(double x, double y, double z, string raw)> spotHeights,
    List<(double x, double y, double z, string kind, string raw)> pipeMarks)
        {
            if (text.Contains('+') || text.Contains("№") || text.Contains("ПК")) return;
            var m = NumberRegex.Match(text);
            if (!m.Success) return;

            if (!double.TryParse(m.Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double val))
                return;

            if (val < -5.0 || val > 350.0) return;

            string low = text.ToLowerInvariant();
            if (low.Contains("люк") || low.Contains("зем"))
                pipeMarks.Add((x, y, val, "люк", text));
            else if (low.Contains("в.тр") || low.Contains("н.тр") || low.Contains("верх"))
                pipeMarks.Add((x, y, val, "в.тр", text));
            else if (low.Contains("дно") || low.Contains("лот"))
                pipeMarks.Add((x, y, val, "дно", text));
            else if (low.Length <= 7 && (text.Contains('.') || text.Contains(',')))
                spotHeights.Add((x, y, val, text));
        }

    }
}
