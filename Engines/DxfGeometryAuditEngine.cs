using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    public sealed class DxfAuditFinding
    {
        public string FileName { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public string DefectType { get; set; } = string.Empty;
        public string CoordinatesMsk25 { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Recommendation { get; set; } = string.Empty;
        public ExpertiseRiskLevel Risk { get; set; }
    }

    public static class DxfGeometryAuditEngine
    {
        private sealed class RawDxfPoly
        {
            public string Layer = string.Empty;
            public bool IsClosed;
            public List<(double X, double Y, double Z)> Vertices = new();
        }

        private sealed class RawDxfPoint
        {
            public string Layer = string.Empty;
            public double X, Y, Z;
        }

        static DxfGeometryAuditEngine()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public static List<DxfAuditFinding> AuditDxfFiles(
            IEnumerable<string> dxfPaths,
            CancellationToken ct)
        {
            var allFindings = new List<DxfAuditFinding>();
            foreach (var path in dxfPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(path)) continue;
                try
                {
                    var fileFindings = AuditSingleDxf(path, ct);
                    allFindings.AddRange(fileFindings);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    allFindings.Add(new DxfAuditFinding
                    {
                        FileName = Path.GetFileName(path),
                        LayerName = "Файл DXF",
                        DefectType = "Ошибка разбора DXF",
                        Description = $"Не удалось прочитать геометрию чертежа: {ex.Message}",
                        Recommendation = "Проверьте сохранение файла в формате AutoCAD 2013/2018 DXF (ASCII).",
                        Risk = ExpertiseRiskLevel.BorderlineMargin
                    });
                }
            }
            return allFindings;
        }

        private static List<DxfAuditFinding> AuditSingleDxf(string path, CancellationToken ct)
        {
            var findings = new List<DxfAuditFinding>();
            string fileName = Path.GetFileName(path);

            var polys = new List<RawDxfPoly>();
            var points = new List<RawDxfPoint>();

            using var sr = new StreamReader(path, Encoding.GetEncoding(1251), detectEncodingFromByteOrderMarks: true);
            string? entityType = null;
            RawDxfPoly? curPoly = null;
            RawDxfPoint? curPt = null;
            double curX = 0, curY = 0, curZ = 0, constElev = 0;
            bool hasX = false, hasY = false;

            void FlushEntity()
            {
                if (curPoly != null)
                {
                    if (hasX && hasY) curPoly.Vertices.Add((curX, curY, curZ != 0 ? curZ : constElev));
                    if (curPoly.Vertices.Count >= 2) polys.Add(curPoly);
                    curPoly = null;
                }
                if (curPt != null)
                {
                    points.Add(curPt);
                    curPt = null;
                }
                hasX = hasY = false;
                curZ = constElev = 0;
            }

            string? codeLine;
            int lineCounter = 0;
            while ((codeLine = sr.ReadLine()) != null)
            {
                if ((++lineCounter & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                string? valLine = sr.ReadLine();
                if (valLine == null) break;

                string code = codeLine.Trim();
                string val = valLine.Trim();

                if (code == "0")
                {
                    FlushEntity();
                    entityType = val;
                    if (entityType is "LWPOLYLINE" or "POLYLINE" or "LINE")
                        curPoly = new RawDxfPoly();
                    else if (entityType is "POINT" or "INSERT" or "CIRCLE")
                        curPt = new RawDxfPoint();
                    continue;
                }

                if (curPoly != null)
                {
                    if (code == "8") curPoly.Layer = val;
                    else if (code == "70" && int.TryParse(val, out int flg)) curPoly.IsClosed = (flg & 1) == 1;
                    else if (code == "38" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double el)) constElev = el;
                    else if (code == "10" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double x))
                    {
                        if (hasX && hasY) { curPoly.Vertices.Add((curX, curY, curZ != 0 ? curZ : constElev)); curZ = 0; }
                        curX = x; hasX = true;
                    }
                    else if (code == "20" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double y))
                    {
                        curY = y; hasY = true;
                    }
                    else if (code == "30" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double z))
                    {
                        curZ = z;
                    }
                    else if (code == "11" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double x2))
                    {
                        if (hasX && hasY) curPoly.Vertices.Add((curX, curY, curZ));
                        curX = x2; hasX = true; hasY = false;
                    }
                    else if (code == "21" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double y2))
                    {
                        curY = y2; hasY = true;
                    }
                    else if (code == "31" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double z2))
                    {
                        curZ = z2;
                    }
                }
                else if (curPt != null)
                {
                    if (code == "8") curPt.Layer = val;
                    else if (code == "10" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double px)) curPt.X = px;
                    else if (code == "20" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double py)) curPt.Y = py;
                    else if (code == "30" && double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double pz)) curPt.Z = pz;
                }
            }
            FlushEntity();

            AnalyzeProjectedGeometry(fileName, polys, points, findings);
            return findings;
        }
        private static bool IsOurProjectedLayer(string layer)
        {
            if (string.IsNullOrWhiteSpace(layer)) return false;
            string low = layer.ToLowerInvariant();
            if (low.Contains("сущ") || low.Contains("exist") || low.Contains("подоснов") || low.Contains("планшет"))
                return false;
            return low.StartsWith("пр_") || low.StartsWith("сеть_") ||
                   low.Contains("проект") || low.Contains("переклад") ||
                   low.Contains("переустр") || low.Contains("proekt") || low.Contains("new_");
        }

        private static bool IsNetworkLayer(string layer)
        {
            string low = layer.ToLowerInvariant();
            return low.Contains("сеть") || low.Contains("водо") || low.Contains("канал") ||
                   low.Contains("ливн") || low.Contains("тепл") || low.Contains("электр") ||
                   low.Contains("каб") || low.Contains("связ") || low.Contains("газ") ||
                   low.Contains("нвк") || low.Contains("лк") || low.Contains("тс") || low.Contains("эн");
        }

        private static bool IsRoadLayer(string layer)
        {
            string low = layer.ToLowerInvariant();
            return low.Contains("дорог") || low.Contains("трасс") || low.Contains("ось") ||
                   low.Contains("кромк") || low.Contains("проезж") || low.Contains("удс");
        }

        private static void AnalyzeProjectedGeometry(
            string fileName,
            List<RawDxfPoly> polys,
            List<RawDxfPoint> points,
            List<DxfAuditFinding> findings)
        {
            var ourPolys = polys.Where(p => IsOurProjectedLayer(p.Layer)).ToList();
            if (ourPolys.Count == 0) return;

            var ourNetworks = ourPolys.Where(p => IsNetworkLayer(p.Layer) && !p.IsClosed).ToList();
            var allRoads = polys.Where(p => IsRoadLayer(p.Layer)).ToList();
            var existingPolys = polys.Where(p => !IsOurProjectedLayer(p.Layer)).ToList();

            // 1. Виртуальная сборка ниток по слоям и поиск тупиков «в пустоту» (не разрушая исходный чертёж)
            foreach (var grp in ourNetworks.GroupBy(p => p.Layer, StringComparer.OrdinalIgnoreCase))
            {
                var segs = grp.ToList();
                var endpoints = new List<(double X, double Y, int SegIdx)>();
                for (int i = 0; i < segs.Count; i++)
                {
                    endpoints.Add((segs[i].Vertices[0].X, segs[i].Vertices[0].Y, i));
                    endpoints.Add((segs[i].Vertices[^1].X, segs[i].Vertices[^1].Y, i));
                }

                int deadEndsCount = 0;
                var sampleCoords = new List<string>();

                for (int i = 0; i < endpoints.Count; i++)
                {
                    var ep = endpoints[i];
                    bool connectedToOur = false;
                    for (int idx = 0; idx < endpoints.Count; idx++)
                    {
                        if (idx == i) continue;
                        var other = endpoints[idx];
                        if (Math.Sqrt((other.X - ep.X) * (other.X - ep.X) + (other.Y - ep.Y) * (other.Y - ep.Y)) <= 0.25) { connectedToOur = true; break; }
                    }
                    if (connectedToOur) continue;

                    bool hasNode = points.Any(pt => Math.Sqrt((pt.X - ep.X) * (pt.X - ep.X) + (pt.Y - ep.Y) * (pt.Y - ep.Y)) <= 0.60);
                    if (hasNode) continue;

                    bool tiedToExisting = existingPolys.Any(ex =>
                        ex.Vertices.Any(v => Math.Sqrt((v.X - ep.X) * (v.X - ep.X) + (v.Y - ep.Y) * (v.Y - ep.Y)) <= 0.35));
                    if (tiedToExisting) continue;

                    deadEndsCount++;
                    if (sampleCoords.Count < 4)
                        sampleCoords.Add($"E={ep.X:F2}, N={ep.Y:F2}");
                }

                if (deadEndsCount > 0)
                {
                    findings.Add(new DxfAuditFinding
                    {
                        FileName = fileName,
                        LayerName = grp.Key,
                        DefectType = $"Трасса «уходит в пустоту» ({deadEndsCount} висячих концов)",
                        CoordinatesMsk25 = string.Join("; ", sampleCoords),
                        Description = $"В проектируемом слое «{grp.Key}» обнаружено {deadEndsCount} крайних концов нитки без колодца, камеры или врезки в существующую сеть.",
                        Recommendation = "Замкнуть трассу на проектный колодец/камеру или дотянуть узел до точки подключения на существующей сети (с привязкой 0.00 м).",
                        Risk = ExpertiseRiskLevel.CriticalRefusal
                    });
                }
            }

            // 2. Проверка пересечений наших сетей с дорогами (острый угол < 60° по СП 42.13330)
            int acuteCrossings = 0;
            string firstAcuteCoord = string.Empty;
            foreach (var net in ourNetworks)
            {
                for (int i = 1; i < net.Vertices.Count; i++)
                {
                    var a1 = (net.Vertices[i - 1].X, net.Vertices[i - 1].Y);
                    var a2 = (net.Vertices[i].X, net.Vertices[i].Y);
                    foreach (var rd in allRoads)
                    {
                        for (int j = 1; j < rd.Vertices.Count; j++)
                        {
                            var b1 = (rd.Vertices[j - 1].X, rd.Vertices[j - 1].Y);
                            var b2 = (rd.Vertices[j].X, rd.Vertices[j].Y);
                            if (TryIntersect2D(a1, a2, b1, b2, out var hit))
                            {
                                double ang = AngleBetweenSegmentsDeg(a1, a2, b1, b2);
                                if (ang < 60.0)
                                {
                                    acuteCrossings++;
                                    if (string.IsNullOrEmpty(firstAcuteCoord))
                                        firstAcuteCoord = $"E={hit.X:F2}, N={hit.Y:F2} (угол {ang:F1}°)";
                                }
                            }
                        }
                    }
                }
            }

            if (acuteCrossings > 0)
            {
                findings.Add(new DxfAuditFinding
                {
                    FileName = fileName,
                    LayerName = "Проектируемые сети / Дороги",
                    DefectType = $"Пересечение сети с дорогой под острым углом ({acuteCrossings} шт.)",
                    CoordinatesMsk25 = firstAcuteCoord,
                    Description = $"Проектируемая сеть пересекает ось/кромку дороги под углом меньше 60° ({firstAcuteCoord}).",
                    Recommendation = "По СП 42.13330.2016 (п. 12.33) пересечение инженерных сетей с проезжей частью должно выполняться под углом 90° (в стеснённых условиях — не менее 60°) с укладкой в защитный футляр.",
                    Risk = ExpertiseRiskLevel.CriticalRefusal
                });
            }

            // 3. Проверка провалов высоты Z = 0 на проектируемых осях и профильных сетях
            foreach (var grp in ourPolys.GroupBy(p => p.Layer, StringComparer.OrdinalIgnoreCase))
            {
                var allZ = grp.SelectMany(p => p.Vertices.Select(v => v.Z)).ToList();
                int nonZero = allZ.Count(z => Math.Abs(z) > 0.1);
                int zeroCount = allZ.Count(z => Math.Abs(z) <= 0.1);
                if (nonZero > 3 && zeroCount > 0)
                {
                    findings.Add(new DxfAuditFinding
                    {
                        FileName = fileName,
                        LayerName = grp.Key,
                        DefectType = $"Нулевые провалы отметки Z = 0 ({zeroCount} вершин)",
                        CoordinatesMsk25 = "По слою " + grp.Key,
                        Description = $"В 3D-геометрии проектируемого слоя «{grp.Key}» наряду с рабочими отметками есть {zeroCount} вершин с Z = 0.",
                        Recommendation = "Протянуть отметки Z по рельефу или проектному профилю, чтобы исключить вертикальные провалы на профилях и в 3D-модели.",
                        Risk = ExpertiseRiskLevel.BorderlineMargin
                    });
                }
            }
        }

        private static bool TryIntersect2D(
            (double X, double Y) a1, (double X, double Y) a2,
            (double X, double Y) b1, (double X, double Y) b2,
            out (double X, double Y) hit)
        {
            hit = (0, 0);
            double d = (a2.X - a1.X) * (b2.Y - b1.Y) - (a2.Y - a1.Y) * (b2.X - b1.X);
            if (Math.Abs(d) < 1e-9) return false;
            double u = ((b1.X - a1.X) * (b2.Y - b1.Y) - (b1.Y - a1.Y) * (b2.X - b1.X)) / d;
            double v = ((b1.X - a1.X) * (a2.Y - a1.Y) - (b1.Y - a1.Y) * (a2.X - a1.X)) / d;
            if (u >= 0.0 && u <= 1.0 && v >= 0.0 && v <= 1.0)
            {
                hit = (a1.X + u * (a2.X - a1.X), a1.Y + u * (a2.Y - a1.Y));
                return true;
            }
            return false;
        }

        private static double AngleBetweenSegmentsDeg(
            (double X, double Y) a1, (double X, double Y) a2,
            (double X, double Y) b1, (double X, double Y) b2)
        {
            double ux = a2.X - a1.X, uy = a2.Y - a1.Y;
            double vx = b2.X - b1.X, vy = b2.Y - b1.Y;
            double lu = Math.Sqrt(ux * ux + uy * uy), lv = Math.Sqrt(vx * vx + vy * vy);
            if (lu < 1e-6 || lv < 1e-6) return 90.0;
            double cos = Math.Clamp(Math.Abs(ux * vx + uy * vy) / (lu * lv), 0.0, 1.0);
            return Math.Acos(cos) * 180.0 / Math.PI;
        }
    }
}

