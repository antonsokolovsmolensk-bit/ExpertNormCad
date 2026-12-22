using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public enum GeometryStatus { Measured, Inferred, NeedsReview }
    public enum GeometryKind { Point, Line, Polygon }
    public enum DrainageOffsetSide { Left, Right }

    public readonly record struct Point2D(double X, double Y)
    {
        public static Point2D operator +(Point2D a, Point2D b) => new(a.X + b.X, a.Y + b.Y);
        public static Point2D operator -(Point2D a, Point2D b) => new(a.X - b.X, a.Y - b.Y);
        public static Point2D operator *(Point2D a, double k) => new(a.X * k, a.Y * k);
        public double Length => Math.Sqrt(X * X + Y * Y);
    }

    public sealed record FieldPoint(
        int Id,
        string Code,
        double X,
        double Y,
        double? Z = null);

    public sealed record SmartGeometryResult(
        string FeatureType,
        string LayerName,
        string MaterialCode,
        GeometryKind Kind,
        IReadOnlyList<Point2D> Coordinates,
        IReadOnlyList<double> ElevationsZ,
        GeometryStatus Status,
        string Note);

    public static class SmartGeometryEngine
    {
        private static readonly Dictionary<string, string> CodeAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["АСФАЛЬТ"] = "ASPHALT", ["АСФ"] = "ASPHALT", ["ДОР_МАГ"] = "ASPHALT", ["ДОР_КВ"] = "ASPHALT",
            ["ДОР.ГРУН"] = "DIRT_ROAD", ["ДОР_ГР"] = "DIRT_ROAD", ["ЩЕБЕНЬ"] = "GRAVEL", ["ЩЕБ"] = "GRAVEL",
            ["БОРД"] = "CURB", ["БОРДЮР"] = "CURB", ["БР"] = "CURB",
            ["ПЛИТКА"] = "PAVING", ["ПЛИТА"] = "PAVING", ["БЕТ.ПЛИТ"] = "CONCRETE_TILE", ["БЕТ.ПЛОЩ"] = "CONCRETE_AREA",
            ["ЗДАН"] = "BUILDING", ["ЗДАНИЕ"] = "BUILDING", ["ДОМ"] = "BUILDING",
            ["ГАРАЖ"] = "GARAGE",
            ["МЕТ.ПАВИЛ"] = "METAL_PAVILION", ["ПАВИЛЬОН"] = "METAL_PAVILION",
            ["ЛИВН"] = "DRAINAGE", ["ЛИВНЕВКА"] = "DRAINAGE",
            ["ОТБОЙН"] = "BARRIER", ["ОТБОЙНИК"] = "BARRIER", ["МЕТ_ОТБ"] = "BARRIER",
            ["ПОД.СТ"] = "RETAINING_WALL", ["ПОДПОРНАЯ СТЕНКА"] = "RETAINING_WALL", ["ПОД_СТ"] = "RETAINING_WALL",
            ["ЛЕСТ"] = "STAIR", ["ЛЕСТНИЦА"] = "STAIR", ["ЛЕСТН"] = "STAIR",
            ["ОТМ"] = "ELEVATION",
            ["ОТКОС"] = "SLOPE", ["31200010"] = "SLOPE",
            ["ПОДОШВА"] = "SLOPE", ["ПОДОШ"] = "SLOPE",
            ["ЗАБОР"] = "FENCE", ["ЗАБ"] = "FENCE",
            ["ВОРОТА"] = "GATE"
        };

        public static string NormalizeCode(string code)
        {
            var key = (code ?? string.Empty).Trim();
            return CodeAliases.TryGetValue(key, out var norm) ? norm : "UNKNOWN:" + key;
        }

        public static bool MustRemainSeparate(string typeA, string typeB)
        {
            var pair = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { typeA, typeB };
            if (pair.Contains("BUILDING") && pair.Contains("METAL_PAVILION")) return true;
            if (pair.Contains("BUILDING") && pair.Contains("GARAGE")) return true;
            if (pair.Contains("BUILDING") && pair.Contains("BARRIER")) return true;
            return false;
        }

        public static List<Point2D> EnsureClosed(IReadOnlyList<Point2D> pts)
        {
            var res = pts.ToList();
            if (res.Count >= 3 && Distance(res[0], res[^1]) > 0.005)
                res.Add(res[0]);
            return res;
        }

        /// <summary>
        /// Плавное скругление угла примыкания на перекрёстке дугой (полукругом) заданного радиуса.
        /// </summary>
        public static List<Point2D> ApplyIntersectionFillets(IReadOnlyList<Point2D> poly, double filletRadiusM = 4.5, int arcSegments = 6)
        {
            if (poly.Count < 3 || filletRadiusM <= 0.2) return poly.ToList();

            bool isClosed = Distance(poly[0], poly[^1]) < 0.01;
            int coreCount = isClosed ? poly.Count - 1 : poly.Count;
            if (coreCount < 3) return poly.ToList();

            var result = new List<Point2D>();
            for (int i = 0; i < coreCount; i++)
            {
                if (!isClosed && (i == 0 || i == coreCount - 1))
                {
                    result.Add(poly[i]);
                    continue;
                }

                var prev = poly[(i - 1 + coreCount) % coreCount];
                var curr = poly[i];
                var next = poly[(i + 1) % coreCount];

                var v1 = prev - curr;
                var v2 = next - curr;
                double l1 = v1.Length, l2 = v2.Length;
                if (l1 < 0.8 || l2 < 0.8) { result.Add(curr); continue; }

                var u1 = Normalize(v1);
                var u2 = Normalize(v2);
                double dot = Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -0.999, 0.999);
                double angle = Math.Acos(dot);

                // Скругляем выраженные примыкания и повороты (от 35° до 145°)
                if (angle < 35.0 * Math.PI / 180.0 || angle > 145.0 * Math.PI / 180.0)
                {
                    result.Add(curr);
                    continue;
                }

                double tanHalf = Math.Tan(angle * 0.5);
                double maxTrim = Math.Min(l1, l2) * 0.42;
                double trim = Math.Min(filletRadiusM / Math.Max(0.15, tanHalf), maxTrim);
                double actualR = trim * tanHalf;
                if (actualR < 0.5) { result.Add(curr); continue; }

                var pStart = curr + u1 * trim;
                var pEnd = curr + u2 * trim;
                var bisector = Normalize(u1 + u2);
                double centerDist = actualR / Math.Max(0.15, Math.Sin(angle * 0.5));
                var center = curr + bisector * centerDist;

                double a0 = Math.Atan2(pStart.Y - center.Y, pStart.X - center.X);
                double a1 = Math.Atan2(pEnd.Y - center.Y, pEnd.X - center.X);
                double diff = a1 - a0;
                while (diff > Math.PI) diff -= 2.0 * Math.PI;
                while (diff < -Math.PI) diff += 2.0 * Math.PI;

                for (int s = 0; s <= arcSegments; s++)
                {
                    double a = a0 + diff * ((double)s / arcSegments);
                    result.Add(new Point2D(center.X + actualR * Math.Cos(a), center.Y + actualR * Math.Sin(a)));
                }
            }

            return isClosed ? EnsureClosed(result) : result;
        }
        /// <summary>
        /// Этап 2: Построение тротуаров в отлёте до 2,2 м от построенной дороги/бордюров.
        /// Собирает полигон между двумя бордюрами и определяет тип покрытия по пикетам внутри.
        /// </summary>
        public static List<SmartGeometryResult> BuildSidewalksFromRoadCurbs(
            IReadOnlyList<IReadOnlyList<Point2D>> curbLines,
            IReadOnlyList<FieldPoint> surveyPoints,
            HashSet<int> consumedPointIds,
            double maxSidewalkWidthM = 2.2)
        {
            var results = new List<SmartGeometryResult>();
            var usedCurbs = new HashSet<int>();

            for (int i = 0; i < curbLines.Count; i++)
            {
                if (usedCurbs.Contains(i) || curbLines[i].Count < 2) continue;

                int bestPartner = -1;
                double bestAvgDist = maxSidewalkWidthM;

                for (int j = i + 1; j < curbLines.Count; j++)
                {
                    if (usedCurbs.Contains(j) || curbLines[j].Count < 2) continue;

                    double dAvg = AveragePolylineDistance(curbLines[i], curbLines[j]);
                    if (dAvg >= 0.65 && dAvg <= bestAvgDist)
                    {
                        bestAvgDist = dAvg;
                        bestPartner = j;
                    }
                }

                if (bestPartner < 0) continue;

                var cA = curbLines[i].ToList();
                var cB = curbLines[bestPartner].ToList();

                // Согласуем направление обхода, чтобы не перекрутить полигон тротуара
                if (Distance(cA[0], cB[^1]) < Distance(cA[0], cB[0]))
                    cB.Reverse();

                var ring = new List<Point2D>(cA);
                for (int k = cB.Count - 1; k >= 0; k--) ring.Add(cB[k]);
                var closed = EnsureClosed(ring);

                // Определяем материал покрытия по пикетам, попавшим внутрь полигона тротуара
                var insidePts = surveyPoints
                    .Where(p => PointInPolygon(closed, new Point2D(p.X, p.Y)))
                    .ToList();

                string matCode = "ПЛИТКА";
                string layerName = "Дороги_Тротуары_Плитка";

                if (insidePts.Any(p => NormalizeCode(p.Code) == "ASPHALT"))
                {
                    matCode = "АСФАЛЬТ";
                    layerName = "Дороги_Тротуары_Асфальт";
                }
                else if (insidePts.Any(p => NormalizeCode(p.Code) == "CONCRETE_TILE"))
                {
                    matCode = "БЕТ.ПЛИТ";
                    layerName = "Дороги_Тротуары_Плитка";
                }

                foreach (var pt in insidePts)
                    consumedPointIds.Add(pt.Id);

                usedCurbs.Add(i);
                usedCurbs.Add(bestPartner);

                var zList = closed.Select(v => FindNearestZ(v, surveyPoints)).ToList();
                results.Add(new SmartGeometryResult(
                    "SIDEWALK", layerName, matCode, GeometryKind.Polygon,
                    closed, zList, GeometryStatus.Measured,
                    $"Тротуар (ширина ~{bestAvgDist:F2} м между бордюрами, материал: {matCode})."));
            }

            return results;
        }

        /// <summary>
        /// Ливнёвка: первые 2 точки задают поперечную ширину. Если снята одна сторона —
        /// вторая строится параллельным офсетом и маркируется как Inferred.
        /// </summary>
        public static SmartGeometryResult BuildDrainageFromPoints(
            IReadOnlyList<FieldPoint> pts,
            DrainageOffsetSide? sideHint = null)
        {
            var coords = pts.Select(p => new Point2D(p.X, p.Y)).ToList();
            var zs = pts.Select(p => p.Z ?? double.NaN).ToList();

            if (pts.Count < 3)
                return new SmartGeometryResult("DRAINAGE", "Подземные_Ливневка", "ЛИВН", GeometryKind.Line,
                    coords, zs, GeometryStatus.NeedsReview, "Недостаточно точек для контура ливнёвки.");

            double width = Distance(coords[0], coords[1]);
            if (width < 0.08 || width > 4.5)
                return new SmartGeometryResult("DRAINAGE", "Подземные_Ливневка", "ЛИВН", GeometryKind.Line,
                    coords, zs, GeometryStatus.NeedsReview, $"Ширина по первым 2 точкам ({width:F2} м) вне допуска.");

            var edgeA = coords.Skip(1).ToList();
            var dir0 = Normalize(edgeA[1] - edgeA[0]);
            var crossVec = coords[0] - coords[1];
            double sideCross = dir0.X * crossVec.Y - dir0.Y * crossVec.X;
            var autoSide = sideHint ?? (sideCross >= 0 ? DrainageOffsetSide.Left : DrainageOffsetSide.Right);

            var edgeB = OffsetPolyline(edgeA, width, autoSide);
            var ring = new List<Point2D>(edgeA);
            for (int i = edgeB.Count - 1; i >= 0; i--) ring.Add(edgeB[i]);
            var closed = EnsureClosed(ring);
            var ringZ = closed.Select(v => FindNearestZ(v, pts)).ToList();

            return new SmartGeometryResult(
                "DRAINAGE", "Подземные_Ливневка", "ЛИВН", GeometryKind.Polygon,
                closed, ringZ, GeometryStatus.Inferred,
                $"Ливнёвка: ширина {width:F2} м по первым 2 точкам, второй край достроен расчётно ({autoSide}).");
        }

        private sealed record ConcreteSlabStandard(string Mark, double LengthM, double WidthM);

        private static readonly ConcreteSlabStandard[] GostConcreteSlabs =
        {
            new("1П30.18 (ГОСТ 21924.0-84)", 3.00, 1.75),
            new("1П30.15 (ГОСТ 21924.0-84)", 3.00, 1.50),
            new("ПАГ-14 / 1П60.20 (ГОСТ 25912)", 6.00, 2.00),
            new("1П60.18 (ГОСТ 21924.0-84)", 6.00, 1.75),
            new("1П18.15 (доборная)", 1.75, 1.50),
            new("ПД-1.5x1.5 (квадратная)", 1.50, 1.50)
        };

        /// <summary>
        /// Построение бетонной плиты (БЕТ.ПЛИТ) по видимому углу (3 точки) или видимой грани (2 точки)
        /// с автоподбором типоразмера по ГОСТ 21924.0-84 / 25912-2015, если часть плиты скрыта под асфальтом.
        /// Измеренные точки не сдвигаются.
        /// </summary>
        public static SmartGeometryResult BuildStandardConcreteSlab(
            IReadOnlyList<FieldPoint> visiblePts,
            DrainageOffsetSide sideWhenTwoPts = DrainageOffsetSide.Left)
        {
            var coords = visiblePts.Select(p => new Point2D(p.X, p.Y)).ToList();
            var zs = visiblePts.Select(p => p.Z ?? double.NaN).ToList();

            if (coords.Count < 2)
                return new SmartGeometryResult("CONCRETE_TILE", "Дороги_Бетонные_площадки", "БЕТ.ПЛИТ",
                    GeometryKind.Line, coords, zs, GeometryStatus.NeedsReview, "Недостаточно точек для плиты.");

            // Если сняты все 4 угла (полная плита) — возвращаем измеренный контур без изменений
            if (coords.Count >= 4)
            {
                var closedFull = EnsureClosed(coords.Take(4).ToList());
                return new SmartGeometryResult("CONCRETE_TILE", "Дороги_Бетонные_площадки", "БЕТ.ПЛИТ",
                    GeometryKind.Polygon, closedFull, closedFull.Select(v => FindNearestZ(v, visiblePts)).ToList(),
                    GeometryStatus.Measured, "Бетонная плита снята полностью (4 угла).");
            }

            // Случай 1: снят видимый угол из 3 точек (A -> B -> C), часть сторон ушла под асфальт
            if (coords.Count == 3)
            {
                // Находим вершину с углом, ближайшим к 90°
                int cornerIdx = 1;
                double bestRightDiff = double.MaxValue;

                for (int i = 0; i < 3; i++)
                {
                    var prev = coords[(i + 2) % 3];
                    var curr = coords[i];
                    var next = coords[(i + 1) % 3];
                    var u1 = Normalize(prev - curr);
                    var u2 = Normalize(next - curr);
                    double angDeg = Math.Acos(Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1.0, 1.0)) * 180.0 / Math.PI;
                    double diff = Math.Abs(angDeg - 90.0);
                    if (diff < bestRightDiff) { bestRightDiff = diff; cornerIdx = i; }
                }

                var b = coords[cornerIdx];
                var a = coords[(cornerIdx + 2) % 3];
                var c = coords[(cornerIdx + 1) % 3];

                double lenBA = Distance(b, a);
                double lenBC = Distance(b, c);
                var std = MatchConcreteSlabStandard(lenBA, lenBC, out bool baIsLongSide);

                double targetBA = baIsLongSide ? std.LengthM : std.WidthM;
                double targetBC = baIsLongSide ? std.WidthM : std.LengthM;

                var dirBA = Normalize(a - b);
                // Строим ортогональное направление для второй стороны с сохранением полуплоскости точки C
                var perpLeft = new Point2D(-dirBA.Y, dirBA.X);
                var perpRight = new Point2D(dirBA.Y, -dirBA.X);
                var rawBC = c - b;
                var dirBC = (perpLeft.X * rawBC.X + perpLeft.Y * rawBC.Y) >= 0 ? perpLeft : perpRight;

                var pA = b + dirBA * targetBA;
                var pC = b + dirBC * targetBC;
                var pD = b + dirBA * targetBA + dirBC * targetBC;

                var rect = EnsureClosed(new List<Point2D> { b, pA, pD, pC });
                var rectZ = rect.Select(v => FindNearestZ(v, visiblePts)).ToList();

                return new SmartGeometryResult("CONCRETE_TILE", "Дороги_Бетонные_площадки", "БЕТ.ПЛИТ",
                    GeometryKind.Polygon, rect, rectZ, GeometryStatus.Inferred,
                    $"Плита {std.Mark} ({std.LengthM:F2}×{std.WidthM:F2} м) достроена по видимому углу 90°.");
            }

            // Случай 2: снята только одна видимая грань из 2 точек (A -> B)
            var p0 = coords[0];
            var p1 = coords[1];
            double edgeLen = Distance(p0, p1);
            var std2 = MatchConcreteSlabStandard(edgeLen, 0.0, out bool edgeIsLong);
            double fullEdge = edgeIsLong ? std2.LengthM : std2.WidthM;
            double otherEdge = edgeIsLong ? std2.WidthM : std2.LengthM;

            var uEdge = Normalize(p1 - p0);
            var uNorm = sideWhenTwoPts == DrainageOffsetSide.Left
                ? new Point2D(-uEdge.Y, uEdge.X)
                : new Point2D(uEdge.Y, -uEdge.X);

            var q1 = p0 + uEdge * fullEdge;
            var q2 = q1 + uNorm * otherEdge;
            var q3 = p0 + uNorm * otherEdge;

            var poly2 = EnsureClosed(new List<Point2D> { p0, q1, q2, q3 });
            return new SmartGeometryResult("CONCRETE_TILE", "Дороги_Бетонные_площадки", "БЕТ.ПЛИТ",
                GeometryKind.Polygon, poly2, poly2.Select(v => FindNearestZ(v, visiblePts)).ToList(),
                GeometryStatus.Inferred,
                $"Плита {std2.Mark} ({std2.LengthM:F2}×{std2.WidthM:F2} м) достроена от видимой грани.");
        }

        private static ConcreteSlabStandard MatchConcreteSlabStandard(double visA, double visB, out bool firstIsLong)
        {
            double maxVis = Math.Max(visA, visB);
            double minVis = Math.Min(visA, visB);

            ConcreteSlabStandard best = GostConcreteSlabs[0];
            double bestScore = double.MaxValue;

            foreach (var s in GostConcreteSlabs)
            {
                // Видимый размер не должен превышать стандарт более чем на 0.25 м (если часть скрыта под асфальтом — он меньше стандарта)
                if (maxVis > s.LengthM + 0.25 || minVis > s.WidthM + 0.25) continue;

                double score = Math.Abs(s.LengthM - maxVis) + (minVis > 0.1 ? Math.Abs(s.WidthM - minVis) : 0.5);
                if (score < bestScore) { bestScore = score; best = s; }
            }

            firstIsLong = visA >= visB;
            return best;
        }

        /// <summary>
        /// Построение контура отдельного гаража (ГАРАЖ) по 2, 3 или 4 точкам:
        /// - 4 точки: измеренный замкнутый контур;
        /// - 3 точки (угол фасад + глубина): достройка 4-го угла D = A + C - B (статус Inferred);
        /// - 2 точки (только лицевой фасад): достройка прямоугольника со стандартной глубиной 6.0 м (Inferred).
        /// </summary>
        public static SmartGeometryResult BuildGarageOrBoxContour(
            IReadOnlyList<FieldPoint> pts,
            DrainageOffsetSide defaultDepthSide = DrainageOffsetSide.Left)
        {
            var coords = pts.Select(p => new Point2D(p.X, p.Y)).ToList();
            var zs = pts.Select(p => p.Z ?? double.NaN).ToList();

            if (coords.Count < 2)
                return new SmartGeometryResult("GARAGE", "Здания_Гаражи", "ГАРАЖ",
                    GeometryKind.Line, coords, zs, GeometryStatus.NeedsReview, "Недостаточно точек для гаража.");

            if (coords.Count >= 4)
            {
                var ring4 = EnsureClosed(coords.Take(4).ToList());
                return new SmartGeometryResult("GARAGE", "Здания_Гаражи", "ГАРАЖ",
                    GeometryKind.Polygon, ring4, ring4.Select(v => FindNearestZ(v, pts)).ToList(),
                    GeometryStatus.Measured, "Гараж снят по всем 4 углам.");
            }

            if (coords.Count == 3)
            {
                // Находим вершину B с углом, ближайшим к 90°
                int cornerIdx = 1;
                double bestDiff = double.MaxValue;

                for (int i = 0; i < 3; i++)
                {
                    var prev = coords[(i + 2) % 3];
                    var curr = coords[i];
                    var next = coords[(i + 1) % 3];
                    var u1 = Normalize(prev - curr);
                    var u2 = Normalize(next - curr);
                    double angDeg = Math.Acos(Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1.0, 1.0)) * 180.0 / Math.PI;
                    double diff = Math.Abs(angDeg - 90.0);
                    if (diff < bestDiff) { bestDiff = diff; cornerIdx = i; }
                }

                var b = coords[cornerIdx];
                var a = coords[(cornerIdx + 2) % 3];
                var c = coords[(cornerIdx + 1) % 3];

                // Достраиваем 4-й угол параллелограмма/прямоугольника D = A + C - B (снятые A, B, C не сдвигаем!)
                var d = new Point2D(a.X + c.X - b.X, a.Y + c.Y - b.Y);
                double side1 = Distance(b, a);
                double side2 = Distance(b, c);

                var rect3 = EnsureClosed(new List<Point2D> { a, b, c, d });
                return new SmartGeometryResult("GARAGE", "Здания_Гаражи", "ГАРАЖ",
                    GeometryKind.Polygon, rect3, rect3.Select(v => FindNearestZ(v, pts)).ToList(),
                    GeometryStatus.Inferred,
                    $"Гараж ({Math.Min(side1, side2):F2}×{Math.Max(side1, side2):F2} м): 4-й угол достроен по 3 точкам.");
            }

            // 2 точки — только лицевой фасад; достраиваем стандартную глубину бокса 6.0 м
            var p0 = coords[0];
            var p1 = coords[1];
            double facadeW = Distance(p0, p1);
            double stdDepth = 6.0;

            var uFac = Normalize(p1 - p0);
            var uDepth = defaultDepthSide == DrainageOffsetSide.Left
                ? new Point2D(-uFac.Y, uFac.X)
                : new Point2D(uFac.Y, -uFac.X);

            var q2 = p1 + uDepth * stdDepth;
            var q3 = p0 + uDepth * stdDepth;
            var rect2 = EnsureClosed(new List<Point2D> { p0, p1, q2, q3 });

            return new SmartGeometryResult("GARAGE", "Здания_Гаражи", "ГАРАЖ",
                GeometryKind.Polygon, rect2, rect2.Select(v => FindNearestZ(v, pts)).ToList(),
                GeometryStatus.Inferred,
                $"Гаражный бокс ({facadeW:F2}×{stdDepth:F1} м): достроен по 2 лицевым точкам.");
        }

        /// <summary>
        /// Разбивает плотный ряд/блок гаражей (ГСК) на самостоятельные боксы по тройкам углов (75°..105°),
        /// чтобы соседние гаражи не склеивались в одну ломаную линию.
        /// </summary>
        public static List<SmartGeometryResult> ExtractGarageBoxes(IReadOnlyList<FieldPoint> allGaragePts)
        {
            var results = new List<SmartGeometryResult>();
            var free = allGaragePts.ToList();

            while (free.Count >= 3)
            {
                bool foundBox = false;

                for (int i = 0; i < free.Count; i++)
                {
                    var b = free[i];
                    var b2 = new Point2D(b.X, b.Y);

                    var neighbors = free
                        .Where(p => p != b)
                        .Select(p => (Pt: p, Vec: new Point2D(p.X - b.X, p.Y - b.Y), Dist: Distance(b2, new Point2D(p.X, p.Y))))
                        .Where(x => x.Dist >= 2.4 && x.Dist <= 8.5)
                        .OrderBy(x => x.Dist)
                        .Take(5)
                        .ToList();

                    for (int m = 0; m < neighbors.Count; m++)
                    {
                        for (int n = m + 1; n < neighbors.Count; n++)
                        {
                            var u1 = Normalize(neighbors[m].Vec);
                            var u2 = Normalize(neighbors[n].Vec);
                            double angDeg = Math.Acos(Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1.0, 1.0)) * 180.0 / Math.PI;

                            // Ищем характерный угол бокса (75°..105°), где одна сторона ~2.5..5.5 м, вторая ~4.5..8.5 м
                            if (angDeg >= 75.0 && angDeg <= 105.0)
                            {
                                double minS = Math.Min(neighbors[m].Dist, neighbors[n].Dist);
                                double maxS = Math.Max(neighbors[m].Dist, neighbors[n].Dist);

                                if (minS <= 6.2 && maxS >= 4.2)
                                {
                                    var boxPts = new List<FieldPoint> { neighbors[m].Pt, b, neighbors[n].Pt };
                                    results.Add(BuildGarageOrBoxContour(boxPts));

                                    free.Remove(neighbors[m].Pt);
                                    free.Remove(b);
                                    free.Remove(neighbors[n].Pt);
                                    foundBox = true;
                                    break;
                                }
                            }
                        }
                        if (foundBox) break;
                    }
                    if (foundBox) break;
                }

                if (!foundBox) break;
            }

            // Оставшиеся точки гаражей (если сняты полные 4-угольники или одиночные парные фасады)
            while (free.Count >= 2)
            {
                var p0 = free[0];
                var p1 = free
                    .Skip(1)
                    .OrderBy(p => Distance(new Point2D(p0.X, p0.Y), new Point2D(p.X, p.Y)))
                    .First();

                double d = Distance(new Point2D(p0.X, p0.Y), new Point2D(p1.X, p1.Y));
                if (d >= 2.4 && d <= 8.5)
                {
                    results.Add(BuildGarageOrBoxContour(new List<FieldPoint> { p0, p1 }));
                    free.Remove(p0);
                    free.Remove(p1);
                }
                else
                {
                    free.RemoveAt(0);
                }
            }

            return results;
        }

        public sealed record FenceSegmentResult(
            string FeatureType,   // "FENCE" или "GATE"
            string LayerName,     // "Границы_Ограждения" или "Границы_Ворота"
            string MaterialCode,  // "ЗАБ" или "ВОРОТА"
            IReadOnlyList<Point2D> Coordinates,
            IReadOnlyList<double> ElevationsZ,
            GeometryStatus Status,
            string Note);

        /// <summary>
        /// Собирает единую цепь ограждения: Забор -> Ворота -> Забор (без перелёта забора поверх ворот)
        /// и дотягивает свободные концы (в радиусе <= 0.85 м) до углов или стен зданий, павильонов,
        /// гаражей, подпорных стенок и других заборов (с сохранением снятого пикета забора).
        /// </summary>
        public static List<FenceSegmentResult> BuildFenceWithGatesAndAttachments(
            IReadOnlyList<FieldPoint> fenceAndGatePts,
            IReadOnlyList<(string TargetType, IReadOnlyList<Point2D> Polyline)> attachmentTargets,
            double maxStepM = 16.0,
            double attachRadiusM = 0.85)
        {
            var results = new List<FenceSegmentResult>();
            if (fenceAndGatePts.Count < 2) return results;

            var unvisited = fenceAndGatePts.ToList();

            while (unvisited.Count >= 2)
            {
                // Стартуем с крайнего пикета (у которого меньше всего соседей в радиусе maxStepM)
                var start = unvisited
                    .OrderBy(p => unvisited.Count(o => o != p && Distance(new Point2D(p.X, p.Y), new Point2D(o.X, o.Y)) <= maxStepM))
                    .ThenBy(p => p.Id)
                    .First();

                unvisited.Remove(start);
                var chain = new List<FieldPoint> { start };

                // Наращиваем оба конца цепи (хвост и голову), объединяя ЗАБ и ВОРОТА в единую нитку
                for (int pass = 0; pass < 2; pass++)
                {
                    bool atTail = pass == 0;
                    while (unvisited.Count > 0)
                    {
                        var anchor = atTail ? chain[^1] : chain[0];
                        var a2 = new Point2D(anchor.X, anchor.Y);

                        var next = unvisited
                            .Select(p => (Pt: p, Dist: Distance(a2, new Point2D(p.X, p.Y))))
                            .Where(x => x.Dist >= 0.12 && x.Dist <= maxStepM)
                            .OrderBy(x => x.Dist)
                            .FirstOrDefault().Pt;

                        if (next == null) break;

                        if (atTail) chain.Add(next);
                        else chain.Insert(0, next);
                        unvisited.Remove(next);
                    }
                }

                if (chain.Count < 2) continue;

                // Разбиваем единую цепь на стыкующиеся узел-в-узел участки ЗАБ и ВОРОТА
                var currentSeg = new List<FieldPoint> { chain[0] };
                bool currentIsGate = NormalizeCode(chain[0].Code) == "GATE";

                for (int i = 1; i < chain.Count; i++)
                {
                    var pt = chain[i];
                    bool ptIsGate = NormalizeCode(pt.Code) == "GATE";

                    if (currentIsGate && ptIsGate)
                    {
                        // Продолжение створок ворот (Столб 1 -> Столб 2)
                        currentSeg.Add(pt);
                    }
                    else if (!currentIsGate && ptIsGate)
                    {
                        // Забор подошёл к первому столбу ворот: заканчиваем участок забора прямо в столбе ворот
                        currentSeg.Add(pt);
                        results.Add(CreateFenceSegment(currentSeg, isGate: false, GeometryStatus.Measured, "Участок забора до ворот"));
                        currentSeg = new List<FieldPoint> { pt };
                        currentIsGate = true;
                    }
                    else if (currentIsGate && !ptIsGate)
                    {
                        // Ворота закончились: если в воротах был только 1 пикет калитки, тянем проём до следующей точки забора
                        if (currentSeg.Count == 1)
                        {
                            currentSeg.Add(pt);
                            results.Add(CreateFenceSegment(currentSeg, isGate: true, GeometryStatus.Measured, "Калитка / ворота в линии забора"));
                            currentSeg = new List<FieldPoint> { pt };
                            currentIsGate = false;
                        }
                        else
                        {
                            // 2 столба ворот уже есть — закрываем ворота и начинаем новый участок забора от 2-го столба
                            results.Add(CreateFenceSegment(currentSeg, isGate: true, GeometryStatus.Measured, "Ворота в линии забора"));
                            currentSeg = new List<FieldPoint> { currentSeg[^1], pt };
                            currentIsGate = false;
                        }
                    }
                    else
                    {
                        currentSeg.Add(pt);
                    }
                }

                if (currentSeg.Count >= 2)
                {
                    results.Add(CreateFenceSegment(currentSeg, currentIsGate, GeometryStatus.Measured,
                        currentIsGate ? "Ворота в линии забора" : "Участок забора"));
                }
            }

            // Примыкание свободных концов забора к зданиям, павильонам, гаражам, стенкам и другим заборам (<= 0.85 м)
            var allBuiltFences = results.Select(r => (TargetType: "FENCE", Polyline: r.Coordinates)).ToList();
            var combinedTargets = attachmentTargets.Concat(allBuiltFences).ToList();

            for (int idx = 0; idx < results.Count; idx++)
            {
                var seg = results[idx];
                if (seg.FeatureType != "FENCE" || seg.Coordinates.Count < 2) continue;

                var coords = seg.Coordinates.ToList();
                var zs = seg.ElevationsZ.ToList();
                bool attached = false;

                // Проверяем начало (0) и конец (^1) линии забора
                var startSnap = FindNearestAttachmentPoint(coords[0], coords, combinedTargets, attachRadiusM);
                if (startSnap.HasValue && Distance(coords[0], startSnap.Value.Pt) > 0.03)
                {
                    coords.Insert(0, startSnap.Value.Pt);
                    zs.Insert(0, zs[0]);
                    attached = true;
                }

                var endSnap = FindNearestAttachmentPoint(coords[^1], coords, combinedTargets, attachRadiusM);
                if (endSnap.HasValue && Distance(coords[^1], endSnap.Value.Pt) > 0.03)
                {
                    coords.Add(endSnap.Value.Pt);
                    zs.Add(zs[^1]);
                    attached = true;
                }

                if (attached)
                {
                    results[idx] = seg with
                    {
                        Coordinates = coords,
                        ElevationsZ = zs,
                        Status = GeometryStatus.Inferred,
                        Note = seg.Note + " (примыкание к стене/павильону/забору)"
                    };
                }
            }

            return results;
        }

        private static FenceSegmentResult CreateFenceSegment(List<FieldPoint> pts, bool isGate, GeometryStatus status, string note)
        {
            return new FenceSegmentResult(
                isGate ? "GATE" : "FENCE",
                isGate ? "Границы_Ворота" : "Границы_Ограждения",
                isGate ? "ВОРОТА" : "ЗАБ",
                pts.Select(p => new Point2D(p.X, p.Y)).ToList(),
                pts.Select(p => p.Z ?? double.NaN).ToList(),
                status,
                note);
        }

        private static (Point2D Pt, string TargetType)? FindNearestAttachmentPoint(
            Point2D endpoint,
            IReadOnlyList<Point2D> ownLine,
            IReadOnlyList<(string TargetType, IReadOnlyList<Point2D> Polyline)> targets,
            double maxDist)
        {
            Point2D? bestPt = null;
            string bestType = string.Empty;
            double bestDist = maxDist;

            foreach (var (tType, poly) in targets)
            {
                if (poly.Count < 2) continue;

                // Не примыкаем к самому себе
                if (poly.Count == ownLine.Count && Distance(poly[0], ownLine[0]) < 0.01 && Distance(poly[^1], ownLine[^1]) < 0.01)
                    continue;

                // Проверяем проекцию на каждое ребро целевого контура (стена дома, павильон, другой забор)
                for (int i = 0; i < poly.Count - 1; i++)
                {
                    var a = poly[i];
                    var b = poly[i + 1];
                    var ab = b - a;
                    double len2 = ab.X * ab.X + ab.Y * ab.Y;
                    double t = len2 < 1e-12 ? 0.0 : Math.Clamp(((endpoint.X - a.X) * ab.X + (endpoint.Y - a.Y) * ab.Y) / len2, 0.0, 1.0);
                    var proj = a + ab * t;
                    double d = Distance(endpoint, proj);

                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestPt = proj;
                        bestType = tType;
                    }
                }
            }

            return bestPt.HasValue ? (bestPt.Value, bestType) : null;
        }

        public static List<Point2D> OffsetPolyline(IReadOnlyList<Point2D> line, double dist, DrainageOffsetSide side)
        {
            var res = new List<Point2D>(line.Count);
            for (int i = 0; i < line.Count; i++)
            {
                Point2D t = i == 0 ? line[1] - line[0]
                    : i == line.Count - 1 ? line[^1] - line[^2]
                    : Normalize(line[i] - line[i - 1]) + Normalize(line[i + 1] - line[i]);

                t = Normalize(t);
                if (t.Length < 1e-9) t = new Point2D(1, 0);
                var n = side == DrainageOffsetSide.Left ? new Point2D(-t.Y, t.X) : new Point2D(t.Y, -t.X);
                res.Add(line[i] + n * dist);
            }
            return res;
        }

        public static bool PointInPolygon(IReadOnlyList<Point2D> poly, Point2D p)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                    p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X)
                    inside = !inside;
            }
            return inside;
        }

        public static double DistanceToPolyline(Point2D p, IReadOnlyList<Point2D> line)
        {
            double best = double.PositiveInfinity;
            for (int i = 0; i < line.Count - 1; i++)
            {
                var ab = line[i + 1] - line[i];
                double len2 = ab.X * ab.X + ab.Y * ab.Y;
                double t = len2 < 1e-12 ? 0 : Math.Clamp(((p.X - line[i].X) * ab.X + (p.Y - line[i].Y) * ab.Y) / len2, 0.0, 1.0);
                best = Math.Min(best, Distance(p, line[i] + ab * t));
            }
            return best;
        }

        private static double AveragePolylineDistance(IReadOnlyList<Point2D> a, IReadOnlyList<Point2D> b)
            => a.Average(pt => DistanceToPolyline(pt, b));

        private static double FindNearestZ(Point2D p, IReadOnlyList<FieldPoint> pts)
        {
            // Отсутствующая высота остаётся неизвестной: ноль не является допустимой
            // заменой измеренной отметки и создаёт ложные вертикальные провалы в 3D.
            var nearest = pts
                .Where(x => x.Z.HasValue && double.IsFinite(x.Z.Value))
                .OrderBy(x => (x.X - p.X) * (x.X - p.X) + (x.Y - p.Y) * (x.Y - p.Y))
                .FirstOrDefault();
            return nearest?.Z ?? double.NaN;
        }

        /// <summary>Пересечение двух отрезков (строгое, без касания в концах).</summary>
        public static bool SegmentsIntersect(Point2D a, Point2D b, Point2D c, Point2D d)
        {
            static double Cross(Point2D p, Point2D q, Point2D r) =>
                (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);

            double c1 = Cross(a, b, c), c2 = Cross(a, b, d);
            double c3 = Cross(c, d, a), c4 = Cross(c, d, b);
            return c1 * c2 < -1e-7 && c3 * c4 < -1e-7;
        }

        public static double Distance(Point2D a, Point2D b) => (a - b).Length;
        public static Point2D Normalize(Point2D p) => p.Length < 1e-9 ? new Point2D(0, 0) : new Point2D(p.X / p.Length, p.Y / p.Length);
        /// <summary>
        /// Гарантированно убирает любые самопересечения замкнутого контура (алгоритм 2-opt).
        /// Координаты исходных вершин не сдвигаются — исправляется только порядок обхода.
        /// </summary>
        public static List<Point2D> UntangleSimplePolygon(IReadOnlyList<Point2D> poly)
        {
            if (poly.Count < 4) return poly.ToList();
            bool isClosed = Distance(poly[0], poly[^1]) < 0.01;
            var pts = (isClosed ? poly.Take(poly.Count - 1) : poly).ToList();
            int n = pts.Count;
            if (n < 4) return poly.ToList();

            bool changed = true;
            int guard = 0;
            while (changed && guard++ < 250)
            {
                changed = false;
                for (int i = 0; i < n; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % n];
                    for (int j = i + 2; j < n; j++)
                    {
                        if (i == 0 && j == n - 1) continue;
                        var c = pts[j];
                        var d = pts[(j + 1) % n];

                        if (SegmentsIntersectStrict(a, b, c, d))
                        {
                            // Разворачиваем участок от i+1 до j, чтобы убрать крестообразный перехлёст
                            int l = i + 1, r = j;
                            while (l < r)
                            {
                                (pts[l], pts[r]) = (pts[r], pts[l]);
                                l++; r--;
                            }
                            changed = true;
                            break;
                        }
                    }
                    if (changed) break;
                }
            }

            return isClosed ? EnsureClosed(pts) : pts;
        }

        private static bool SegmentsIntersectStrict(Point2D a, Point2D b, Point2D c, Point2D d)
        {
            static double Cross(Point2D p, Point2D q, Point2D r) =>
                (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);

            double c1 = Cross(a, b, c), c2 = Cross(a, b, d);
            double c3 = Cross(c, d, a), c4 = Cross(c, d, b);
            return c1 * c2 < -1e-7 && c3 * c4 < -1e-7;
        }

        /// <summary>
        /// Построение гаражных боксов в ряду без выезда на дорогу и без взаимного перекрытия.
        /// Глубина 6.0 м откладывается строго в ту полуплоскость, которая НЕ попадает в roadPolygons.
        /// </summary>
        public static List<SmartGeometryResult> ExtractGarageBoxesSafe(
            IReadOnlyList<FieldPoint> allGaragePts,
            IReadOnlyList<IReadOnlyList<Point2D>> roadPolygons)
        {
            var results = new List<SmartGeometryResult>();
            var builtBoxes = new List<List<Point2D>>();
            var free = allGaragePts.ToList();

            bool OverlapsRoadOrBuilt(List<Point2D> candidatePoly)
            {
                var mid = new Point2D(candidatePoly.Take(4).Average(p => p.X), candidatePoly.Take(4).Average(p => p.Y));
                if (roadPolygons.Any(rp => rp.Count >= 3 && PointInPolygon(rp, mid))) return true;
                if (builtBoxes.Any(bp => PointInPolygon(bp, mid))) return true;

                for (int i = 0; i < candidatePoly.Count - 1; i++)
                {
                    var a = candidatePoly[i];
                    var b = candidatePoly[i + 1];
                    foreach (var bp in builtBoxes)
                    {
                        for (int k = 0; k < bp.Count - 1; k++)
                        {
                            if (SegmentsIntersectStrict(a, b, bp[k], bp[k + 1])) return true;
                        }
                    }
                }
                return false;
            }

            // 1. Сначала собираем чёткие L-углы (3 точки: фасад + глубина 75°..105°) без промежуточных пикетов на грани
            while (free.Count >= 3)
            {
                bool found = false;
                for (int i = 0; i < free.Count; i++)
                {
                    var b = free[i];
                    var b2 = new Point2D(b.X, b.Y);
                    var near = free.Where(p => p != b)
                        .Select(p => (Pt: p, Vec: new Point2D(p.X - b.X, p.Y - b.Y), Dist: Distance(b2, new Point2D(p.X, p.Y))))
                        .Where(x => x.Dist >= 2.5 && x.Dist <= 7.8)
                        .OrderBy(x => x.Dist)
                        .Take(4).ToList();

                    for (int m = 0; m < near.Count; m++)
                    {
                        for (int n = m + 1; n < near.Count; n++)
                        {
                            var u1 = Normalize(near[m].Vec);
                            var u2 = Normalize(near[n].Vec);
                            double ang = Math.Acos(Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1.0, 1.0)) * 180.0 / Math.PI;
                            if (ang < 75.0 || ang > 105.0) continue;

                            double minS = Math.Min(near[m].Dist, near[n].Dist);
                            double maxS = Math.Max(near[m].Dist, near[n].Dist);
                            if (minS > 5.5 || maxS < 4.5) continue;

                            var res3 = BuildGarageOrBoxContour(new List<FieldPoint> { near[m].Pt, b, near[n].Pt });
                            var cleanPoly = UntangleSimplePolygon(res3.Coordinates);
                            if (OverlapsRoadOrBuilt(cleanPoly)) continue;

                            results.Add(res3 with { Coordinates = cleanPoly });
                            builtBoxes.Add(cleanPoly);
                            free.Remove(near[m].Pt); free.Remove(b); free.Remove(near[n].Pt);
                            found = true; break;
                        }
                        if (found) break;
                    }
                    if (found) break;
                }
                if (!found) break;
            }

            // 2. Оставшиеся пары лицевых точек (ширина бокса 2.8..5.5 м) — строим глубину 6.0 м строго В ПРОТИВОПОЛОЖНУЮ ОТ ДОРОГИ СТОРОНУ
            while (free.Count >= 2)
            {
                var p0 = free[0];
                var p1 = free.Skip(1)
                    .Select(p => (Pt: p, Dist: Distance(new Point2D(p0.X, p0.Y), new Point2D(p.X, p.Y))))
                    .Where(x => x.Dist >= 2.8 && x.Dist <= 5.5)
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault().Pt;

                if (p1 == null) { free.RemoveAt(0); continue; }

                var leftTry = BuildGarageOrBoxContour(new List<FieldPoint> { p0, p1 }, DrainageOffsetSide.Left);
                var rightTry = BuildGarageOrBoxContour(new List<FieldPoint> { p0, p1 }, DrainageOffsetSide.Right);

                SmartGeometryResult? chosen = !OverlapsRoadOrBuilt(leftTry.Coordinates.ToList()) ? leftTry
                    : !OverlapsRoadOrBuilt(rightTry.Coordinates.ToList()) ? rightTry
                    : null;

                if (chosen != null)
                {
                    results.Add(chosen);
                    builtBoxes.Add(chosen.Coordinates.ToList());
                }

                free.Remove(p0);
                free.Remove(p1);
            }

            return results;
        }

        /// <summary>
        /// Строит чистую геометрию по условной эскизной траектории руки:
        /// 1) сглаживает дрожание руки;
        /// 2) подтягивает ТОЛЬКО пикеты нужного слоя (игнорируя соседние тротуары/асфальт);
        /// 3) блокирует резкие боковые скачки и формирует плавную дугу на повороте перекрёстка.
        /// Координаты самих полевых пикетов не изменяются.
        /// </summary>
        public static List<Point2D> BuildCleanLineFromRoughHandSketch(
            IReadOnlyList<Point2D> roughHandPoints,
            IReadOnlyList<Point2D> targetLayerPoints,
            double corridorRadiusM = 4.5,
            bool smoothCornerArc = true)
        {
            if (roughHandPoints.Count < 2 || targetLayerPoints.Count < 2)
                return new List<Point2D>();

            // 1. Убираем дрожание руки (сглаживание эскизной траектории)
            var smoothGuide = SmoothHandSketch(roughHandPoints, passes: 2);

            // 2. Проецируем пикеты ТОЛЬКО целевого слоя на сглаженную траекторию
            var projected = new List<(Point2D Pt, double Station, double Offset, double AbsDist)>();
            foreach (var pt in targetLayerPoints)
            {
                var (station, signedOffset, dist) = ProjectPointOntoPolyline(pt, smoothGuide);
                if (dist <= corridorRadiusM)
                    projected.Add((pt, station, signedOffset, dist));
            }

            if (projected.Count < 2) return new List<Point2D>();

            // Определяем, с какой стороны от руки идёт основной ряд пикетов (чтобы не зацепить противоположную обочину)
            double medianSide = projected.Select(x => x.Offset).OrderBy(v => v).ElementAt(projected.Count / 2);
            var sameSide = projected
                .Where(x => Math.Abs(x.Offset - medianSide) <= 2.8)
                .OrderBy(x => x.Station)
                .ToList();

            if (sameSide.Count < 2)
                sameSide = projected.OrderBy(x => x.Station).ToList();

            // 3. Отсекаем резкие боковые выбросы и убираем дубли ближе 0.35 м
            var cleanChain = new List<Point2D> { sameSide[0].Pt };
            for (int i = 1; i < sameSide.Count; i++)
            {
                var prev = cleanChain[^1];
                var cand = sameSide[i].Pt;
                double step = Distance(prev, cand);
                if (step < 0.35) continue;

                // Защита от резкого "выстрела" в сторону от хода линии
                if (cleanChain.Count >= 2)
                {
                    var dirPrev = Normalize(prev - cleanChain[^2]);
                    var dirNext = Normalize(cand - prev);
                    double dot = dirPrev.X * dirNext.X + dirPrev.Y * dirNext.Y;
                    if (dot < -0.55 && step > 3.5) continue;
                }

                cleanChain.Add(cand);
            }

            if (cleanChain.Count < 2) return new List<Point2D>();

            // 4. Формируем плавную геометрию перекрёстка (дугу сопряжения), если это бордюр/дорога
            // Жёсткий запрет всплесков/шипов/петель: сначала дуга, затем отсев разворотов и боковых выбросов
            var arced = (smoothCornerArc && cleanChain.Count >= 3)
                ? TraceMeasuredArcsAlongPoints(cleanChain, toleranceM: 0.08)
                : cleanChain;

            var noSpikes = BanSpikesKeepArc(arced, maxTurnDeg: 75.0, maxLateralJumpM: 2.5);
            return noSpikes.Count >= 2 ? noSpikes : arced;
        }

        private static List<Point2D> SmoothHandSketch(IReadOnlyList<Point2D> pts, int passes)
        {
            var cur = pts.ToList();
            for (int p = 0; p < passes; p++)
            {
                if (cur.Count < 3) break;

                var next = new List<Point2D>(cur.Count) { cur[0] };
                for (int i = 1; i < cur.Count - 1; i++)
                {
                    next.Add(new Point2D(
                        cur[i - 1].X * 0.25 + cur[i].X * 0.50 + cur[i + 1].X * 0.25,
                        cur[i - 1].Y * 0.25 + cur[i].Y * 0.50 + cur[i + 1].Y * 0.25));
                }
                next.Add(cur[^1]);
                cur = next;
            }
            return cur;
        }

        private static (double Station, double SignedOffset, double Distance) ProjectPointOntoPolyline(
            Point2D p, IReadOnlyList<Point2D> line)
        {
            double bestDist = double.PositiveInfinity, bestStation = 0.0, bestSigned = 0.0, acc = 0.0;
            for (int i = 0; i < line.Count - 1; i++)
            {
                var a = line[i];
                var b = line[i + 1];
                var ab = b - a;
                double segLen = ab.Length;
                if (segLen < 1e-6) continue;

                double t = Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / (segLen * segLen), 0.0, 1.0);
                double d = Distance(p, a + ab * t);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestStation = acc + segLen * t;
                    double cross = ab.X * (p.Y - a.Y) - ab.Y * (p.X - a.X);
                    bestSigned = cross >= 0 ? d : -d;
                }
                acc += segLen;
            }
            return (bestStation, bestSigned, bestDist);
        }

        /// <summary>
        /// Отслеживает реальный полукруг/дугу перекрёстка по 3 снятым точкам бордюра:
        /// пока следующие точки ложатся на эту дугу с допуском 5–10 см (0.08 м),
        /// линия идёт строго по дуге без скачков и срезания углов.
        /// Координаты полевых пикетов не изменяются.
        /// </summary>
        public static List<Point2D> TraceMeasuredArcsAlongPoints(IReadOnlyList<Point2D> pts, double toleranceM = 0.08)
        {
            if (pts.Count < 3) return pts.ToList();

            var result = new List<Point2D> { pts[0] };
            int i = 0;

            while (i < pts.Count - 2)
            {
                if (TryFitCircle3Pts(pts[i], pts[i + 1], pts[i + 2], out var center, out double radius) &&
                    radius >= 1.5 && radius <= 25.0)
                {
                    // Проверяем, сколько подряд точек бордюра ложится на этот полукруг с допуском <= 8 см
                    int arcEnd = i + 2;
                    while (arcEnd + 1 < pts.Count)
                    {
                        double radialErr = Math.Abs(Distance(pts[arcEnd + 1], center) - radius);
                        double chordStep = Distance(pts[arcEnd], pts[arcEnd + 1]);
                        if (radialErr <= toleranceM && chordStep <= 6.5)
                            arcEnd++;
                        else
                            break;
                    }

                    // Вписываем все подтверждённые точки дуги строго в порядке их следования
                    for (int k = i + 1; k <= arcEnd; k++)
                        result.Add(pts[k]);

                    i = arcEnd;
                }
                else
                {
                    result.Add(pts[i + 1]);
                    i++;
                }
            }

            while (i + 1 < pts.Count)
            {
                result.Add(pts[i + 1]);
                i++;
            }

            return result;
        }

        private static bool TryFitCircle3Pts(Point2D p1, Point2D p2, Point2D p3, out Point2D center, out double radius)
        {
            center = default;
            radius = 0.0;

            double d = 2.0 * (p1.X * (p2.Y - p3.Y) + p2.X * (p3.Y - p1.Y) + p3.X * (p1.Y - p2.Y));
            if (Math.Abs(d) < 1e-5) return false;

            double p1Sq = p1.X * p1.X + p1.Y * p1.Y;
            double p2Sq = p2.X * p2.X + p2.Y * p2.Y;
            double p3Sq = p3.X * p3.X + p3.Y * p3.Y;

            double ux = (p1Sq * (p2.Y - p3.Y) + p2Sq * (p3.Y - p1.Y) + p3Sq * (p1.Y - p2.Y)) / d;
            double uy = (p1Sq * (p3.X - p2.X) + p2Sq * (p1.X - p3.X) + p3Sq * (p2.X - p1.X)) / d;

            center = new Point2D(ux, uy);
            radius = Distance(center, p1);
            return !double.IsNaN(radius) && !double.IsInfinity(radius);
        }

        /// <summary>
        /// Последовательный обход контура, снятого с растра: идём по вершинам контура как они есть
        /// (угол 90°, 75° или любой реальный — НЕ выравниваем), и каждую вершину сажаем на ближайший
        /// свободный полевой пикет здания в радиусе snapRadiusM. Где пикета нет — вершина остаётся растровой.
        /// </summary>
        public static (List<Point2D> Poly, bool AllMeasured, int SnappedCount) SnapRasterContourToBuildingPickets(
            IReadOnlyList<Point2D> rasterContour,
            IReadOnlyList<Point2D> buildingPickets,
            double corridorM = 2.5,
            double snapRadiusM = 2.0)
        {
            var poly = new List<Point2D>();
            if (rasterContour.Count < 3) return (poly, false, 0);

            var free = buildingPickets.ToList();
            int snapped = 0;

            for (int i = 0; i < rasterContour.Count; i++)
            {
                var v = rasterContour[i];
                Point2D bestPt = v;
                double bestDist = snapRadiusM;
                int bestIdx = -1;

                for (int k = 0; k < free.Count; k++)
                {
                    double d = Distance(v, free[k]);
                    if (d < bestDist) { bestDist = d; bestPt = free[k]; bestIdx = k; }
                }

                if (bestIdx >= 0)
                {
                    free.RemoveAt(bestIdx);
                    snapped++;
                }

                poly.Add(bestPt);
            }

            // Замыкаем по реальным точкам
            if (poly.Count >= 3 && Distance(poly[0], poly[^1]) > 0.005)
                poly.Add(poly[0]);

            // Убираем возможные перехлёсты, не сдвигая сами вершины
            poly = UntangleSimplePolygon(poly).ToList();

            bool allMeasured = snapped >= 3;
            return (poly, allMeasured, snapped);
        }

        /// <summary>
        /// Жёсткий запрет всплесков, шипов, петель и «зю» на линии/дуге бордюра:
        /// отбрасываются вершины, дающие разворот больше maxTurnDeg или уводящие линию в сторону.
        /// Координаты оставшихся точек не изменяются.
        /// </summary>
        public static List<Point2D> BanSpikesKeepArc(IReadOnlyList<Point2D> line, double maxTurnDeg = 75.0, double maxLateralJumpM = 2.5, double maxEdgeM = 0.0)
        {
            if (line.Count < 3) return line.ToList();

            var res = new List<Point2D> { line[0] };
            for (int i = 1; i < line.Count - 1; i++)
            {
                var prev = res[^1];
                var cur = line[i];
                var next = line[i + 1];

                double stepIn = Distance(prev, cur);
                double stepOut = Distance(cur, next);
                if (stepIn < 1e-6 || stepOut < 1e-6) continue;

                var u1 = Normalize(cur - prev);
                var u2 = Normalize(next - cur);
                double dot = Math.Clamp(u1.X * u2.X + u1.Y * u2.Y, -1.0, 1.0);
                double turnDeg = Math.Acos(dot) * 180.0 / Math.PI;

                // Разворот назад/резкий шип — точку не берём
                if (turnDeg > maxTurnDeg) continue;

                // Предел длины ребра: длинный «прыжок» не рисуем вовсе
                if (maxEdgeM > 0 && (stepIn > maxEdgeM || stepOut > maxEdgeM)) continue;

                // Боковой «выстрел»: точка далеко уходит от прямой prev->next
                var chord = next - prev;
                double chordLen = chord.Length;
                if (chordLen > 1e-6)
                {
                    double t = Math.Clamp(((cur.X - prev.X) * chord.X + (cur.Y - prev.Y) * chord.Y) / (chordLen * chordLen), 0.0, 1.0);
                    double lateral = Distance(cur, prev + chord * t);
                    if (lateral > maxLateralJumpM) continue;
                }

                res.Add(cur);
            }

            res.Add(line[^1]);
            return res;
        }

    }
}
