using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public static partial class CameralTopologyEngine
    {
        /// <summary>
        /// Расстановка опор/столбов вдоль линии ЛЭП/связи по углам перегиба и шагу.
        /// </summary>
        public static int GeneratePolesAlongLine(UnifiedProjectModel project, CadPolylineEntity line,
            double stepMeters = 35.0, double minAngleDeg = 10.0)
        {
            if (line == null || line.Points.Count < 2) return 0;

            var polePoints = new List<(double X, double Y)> { line.Points[0] };
            double accDist = 0.0;

            for (int i = 1; i < line.Points.Count; i++)
            {
                var prev = line.Points[i - 1];
                var curr = line.Points[i];
                double segLen = Math.Sqrt(Math.Pow(curr.X - prev.X, 2) + Math.Pow(curr.Y - prev.Y, 2));

                while (accDist + segLen >= stepMeters && segLen > 0.1)
                {
                    double rem = stepMeters - accDist;
                    double t = rem / segLen;
                    var pt = (prev.X + (curr.X - prev.X) * t, prev.Y + (curr.Y - prev.Y) * t);
                    polePoints.Add(pt);

                    prev = pt;
                    segLen -= rem;
                    accDist = 0.0;
                }

                accDist += segLen;

                if (i < line.Points.Count - 1)
                {
                    var next = line.Points[i + 1];
                    double a1 = Math.Atan2(curr.Y - line.Points[i - 1].Y, curr.X - line.Points[i - 1].X);
                    double a2 = Math.Atan2(next.Y - curr.Y, next.X - curr.X);
                    double diffDeg = Math.Abs((a2 - a1) * 180.0 / Math.PI);
                    if (diffDeg > 180) diffDeg = 360 - diffDeg;

                    if (diffDeg >= minAngleDeg && Dist2(polePoints[^1], curr) > 1.0)
                    {
                        polePoints.Add(curr);
                        accDist = 0.0;
                    }
                }
            }

            if (Dist2(polePoints[^1], line.Points[^1]) > 0.5)
                polePoints.Add(line.Points[^1]);

            foreach (var p in polePoints)
            {
                var pole = new CadPolylineEntity
                {
                    LayerName = "Сети_Назем_Опоры",
                    Material = "51470000",
                    NetworkType = "ВЛ",
                    IsEngineeringNetwork = true,
                    IsUserEdited = true
                };

                pole.Points.Add((p.X - 0.35, p.Y - 0.35));
                pole.Points.Add((p.X + 0.35, p.Y + 0.35));

                project.CadEntities.Add(pole);
            }

            return polePoints.Count;
        }

        /// <summary>
        /// Создание водопропускных труб / мостов на пересечении дорог и водотоков.
        /// </summary>
        public static int CreateCulvertsAtRoadWaterIntersections(UnifiedProjectModel project)
        {
            var roads = project.CadEntities
                .Where(e => e.IsVisible && e.LayerName.StartsWith("Дороги_", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var waters = project.CadEntities
                .Where(e => e.IsVisible && e.LayerName.StartsWith("Гидро_", StringComparison.OrdinalIgnoreCase))
                .ToList();

            int created = 0;

            foreach (var r in roads)
            {
                foreach (var w in waters)
                {
                    for (int sr = 0; sr < r.Points.Count - 1; sr++)
                    {
                        for (int sw = 0; sw < w.Points.Count - 1; sw++)
                        {
                            if (!TrySegmentIntersection(r.Points[sr], r.Points[sr + 1], w.Points[sw], w.Points[sw + 1], out var ix))
                                continue;

                            double ang = Math.Atan2(w.Points[sw + 1].Y - w.Points[sw].Y, w.Points[sw + 1].X - w.Points[sw].X);
                            const double halfLen = 4.0;

                            var culvert = new CadPolylineEntity
                            {
                                LayerName = "Дороги_МостыТрубы",
                                Material = "62318000",
                                IsUserEdited = true
                            };

                            culvert.Points.Add((ix.X - Math.Cos(ang) * halfLen, ix.Y - Math.Sin(ang) * halfLen));
                            culvert.Points.Add((ix.X + Math.Cos(ang) * halfLen, ix.Y + Math.Sin(ang) * halfLen));

                            project.CadEntities.Add(culvert);
                            created++;
                        }
                    }
                }
            }
            return created;
        }

        /// <summary>
        /// Парный контроль топологии: общие узлы и пересечения/разрывы без общей точки.
        /// </summary>
        public static (List<TopologyIssueItem> Issues, List<(double X, double Y)> CommonNodes) RunPairTopologyAudit(
            UnifiedProjectModel project, double toleranceMeters = 0.05)
        {
            var issues = new List<TopologyIssueItem>();
            var commonNodes = new List<(double X, double Y)>();
            var ents = project.CadEntities.Where(e => e.IsVisible && e.Points.Count >= 2).ToList();
            double tol2 = toleranceMeters * toleranceMeters;

            for (int i = 0; i < ents.Count; i++)
            {
                for (int j = i + 1; j < ents.Count; j++)
                {
                    var a = ents[i];
                    var b = ents[j];

                    foreach (var pa in a.Points)
                        foreach (var pb in b.Points)
                            if (Dist2(pa, pb) <= tol2)
                                commonNodes.Add(pa);

                    for (int sa = 0; sa < a.Points.Count - 1; sa++)
                    {
                        for (int sb = 0; sb < b.Points.Count - 1; sb++)
                        {
                            if (!TrySegmentIntersection(a.Points[sa], a.Points[sa + 1], b.Points[sb], b.Points[sb + 1], out var ix))
                                continue;

                            bool hasNodeA = a.Points.Any(p => Dist2(p, ix) <= tol2);
                            bool hasNodeB = b.Points.Any(p => Dist2(p, ix) <= tol2);

                            if (!hasNodeA || !hasNodeB)
                            {
                                issues.Add(new TopologyIssueItem
                                {
                                    Category = "Пересечение без общей точки",
                                    Description = $"Слой «{a.LayerName}» × «{b.LayerName}» — нет общего узла",
                                    X = ix.X,
                                    Y = ix.Y
                                });
                            }
                        }
                    }
                }
            }
            return (issues, commonNodes);
        }

        /// <summary>
        /// Экспорт камерального слоя в MapInfo MIF/MID (МСК-25) с кодами классификатора.
        /// </summary>
        public static void ExportToMapInfoMifMid(UnifiedProjectModel project, string mifPath)
        {
            string midPath = Path.ChangeExtension(mifPath, ".mid");
            var mif = new StringBuilder();
            var mid = new StringBuilder();

            mif.AppendLine("Version 300");
            mif.AppendLine("Charset \"WindowsCyrillic\"");
            mif.AppendLine("Delimiter \";\"");
            mif.AppendLine("CoordSys NonEarth Units \"m\" Bounds (1000000, 4000000) (3000000, 6000000)");
            mif.AppendLine("Columns 4");
            mif.AppendLine("  OBJ_CODE Char(24)");
            mif.AppendLine("  OBJ_NAME Char(120)");
            mif.AppendLine("  GOST_LAYER Char(80)");
            mif.AppendLine("  NET_TYPE Char(40)");
            mif.AppendLine("Data");

            foreach (var ent in project.CadEntities.Where(e => e.IsVisible && e.Points.Count >= 2))
            {
                var item = CameralClassifierEngine.ResolveByCode(ent.Material);
                bool isPoly = ent.Points.Count >= 4 && Dist2(ent.Points[0], ent.Points[^1]) < 1e-4;

                if (isPoly)
                {
                    mif.AppendLine("Region 1");
                    mif.AppendLine($"  {ent.Points.Count}");
                }
                else
                {
                    mif.AppendLine($"Pline {ent.Points.Count}");
                }

                foreach (var p in ent.Points)
                    mif.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:F3} {1:F3}", p.X, p.Y));

                mid.AppendLine($"\"{item.Code}\";\"{item.Title}\";\"{ent.LayerName}\";\"{ent.NetworkType}\"");
            }

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var win1251 = Encoding.GetEncoding(1251);

            File.WriteAllText(mifPath, mif.ToString(), win1251);
            File.WriteAllText(midPath, mid.ToString(), win1251);
        }
    }
}
