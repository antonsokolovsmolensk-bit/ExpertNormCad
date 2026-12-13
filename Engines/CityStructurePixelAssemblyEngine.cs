using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Conservative city-structure reconstruction from survey anchors and satellite pixels.
    /// Source survey points and existing CAD entities are never modified.
    /// </summary>
    public static class CityStructurePixelAssemblyEngine
    {
        public const string OutputBlockName = "AUTO_CITY_PIXEL";
        private sealed record Seed(FieldSurveyPoint Point, string Code, string LayerName, string NetworkType, bool IsEngineeringNetwork, SKColor Color);

        public sealed record BuildReport(int SurveyPointsUsed, int BuiltLines, int SidewalkCandidates,
            int RejectedPixelLinks, int RejectedGeometryLinks, string Summary);

        public static BuildReport Build(
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            SKBitmap mosaic,
            double minE, double minN, double maxE, double maxN,
            double maxLinkMeters = 18.0)
        {
            if (project == null || surveyPoints == null || mosaic == null)
                throw new ArgumentNullException("Для автосборки нужны проект, съёмочные точки и спутниковая мозаика.");
            if (mosaic.Width < 2 || mosaic.Height < 2 || maxE <= minE || maxN <= minN)
                throw new ArgumentException("Некорректная геопривязка пиксельной мозаики.");

            // Only replace this tool's previous preview. Field data, hand edits and other stages stay intact.
            project.CadEntities.RemoveAll(e => string.Equals(e.BlockName, OutputBlockName, StringComparison.Ordinal));

            var seeds = surveyPoints
                .Where(p => p.X >= minE && p.X <= maxE && p.Y >= minN && p.Y <= maxN)
                .Select(p =>
                {
                    var info = FieldCodeDictionaryEngine.RefineWithSpatialContext(
                        p, FieldCodeDictionaryEngine.ClassifyCode(p.RawCode), surveyPoints, project);
                    return new Seed(p, info.NormalizedCode, info.LayerName, info.NetworkType,
                        info.IsEngineeringNetwork, Sample(mosaic, p.X, p.Y, minE, minN, maxE, maxN));
                })
                .Where(s => s.Color.Alpha > 0)
                .ToList();

            int built = 0, sidewalk = 0, roadCorridors = 0, pixelRejected = 0, geometryRejected = 0;
            var curbLines = new List<CadPolylineEntity>();

            // First build curb alignments: they define road/sidewalk boundaries and must not jump across carriageways.
            foreach (var group in seeds.Where(s => s.Code == "БР" || s.Code == "БРВ").GroupBy(s => s.Code))
            {
                foreach (var chain in BuildChains(group.ToList(), maxLinkMeters, mosaic, minE, minN, maxE, maxN,
                             ref pixelRejected, ref geometryRejected))
                {
                    if (chain.Count < 2) continue;
                    var first = group.First();
                    var entity = MakeLine(first.LayerName, first.NetworkType, group.Key, chain, "SURVEY+PIXEL|CURB|SPIKE_FILTER=1");
                    project.CadEntities.Add(entity);
                    curbLines.Add(entity);
                    built++;
                }
            }

            // Road surface anchors: connect only along pixel-supported asphalt-like texture.
            foreach (var group in seeds.Where(s => s.Code is "ДОР_МАГ" or "ДОР_КВ" or "ДОР_ГР" or "ПЛИТА").GroupBy(s => s.Code))
            {
                foreach (var chain in BuildChains(group.ToList(), maxLinkMeters, mosaic, minE, minN, maxE, maxN,
                             ref pixelRejected, ref geometryRejected))
                {
                    if (chain.Count < 2) continue;
                    var first = group.First();
                    project.CadEntities.Add(MakeLine(first.LayerName, first.NetworkType, group.Key, chain,
                        "SURVEY+PIXEL|ROAD_ALIGNMENT|SPIKE_FILTER=1"));
                    built++;
                }
            }

            // Other linear field features are assembled independently by their exact field code.
            foreach (var group in seeds.Where(s => s.Code is "ЗАБ" or "В" or "К" or "Л" or "ТС" or "Г" or "КЛ")
                         .GroupBy(s => s.Code))
            {
                foreach (var chain in BuildChains(group.ToList(), Math.Min(maxLinkMeters, 14.0), mosaic,
                             minE, minN, maxE, maxN, ref pixelRejected, ref geometryRejected))
                {
                    if (chain.Count < 2) continue;
                    var first = group.First();
                    project.CadEntities.Add(MakeLine(first.LayerName, first.NetworkType, group.Key, chain,
                        "SURVEY+PIXEL|LINEAR_FEATURE|SPIKE_FILTER=1"));
                    built++;
                }
            }

            // Buildings/garages remain separate by normalized code; never merge touching structures.
            foreach (var group in seeds.Where(s => s.Code is "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП")
                         .GroupBy(s => s.Code))
            {
                foreach (var chain in BuildChains(group.ToList(), Math.Min(maxLinkMeters, 18.0), mosaic,
                             minE, minN, maxE, maxN, ref pixelRejected, ref geometryRejected))
                {
                    if (chain.Count < 3) continue;
                    var first = group.First();
                    var ring = new List<FieldSurveyPoint>(chain);
                    if (Distance(ring[0], ring[^1]) > 0.05) ring.Add(ring[0]);
                    project.CadEntities.Add(MakeLine(first.LayerName, first.NetworkType, group.Key, ring,
                        "SURVEY+PIXEL|BUILDING_RING_CANDIDATE|SEPARATE_OBJECT=1"));
                    built++;
                }
            }

            // Rounded curb-corner candidates at street junctions. These are separate
            // preview arcs; source curb polylines and measured survey anchors remain unchanged.
            var junctionArcs = BuildIntersectionArcCandidates(curbLines);
            foreach (var arc in junctionArcs)
            {
                project.CadEntities.Add(arc);
                built++;
            }

            // Sidewalk inference is deliberately conservative: two independent curb alignments,
            // nearly parallel and separated by 0.6..2.0 m. Candidate corridor is kept as its own preview.
            for (int i = 0; i < curbLines.Count; i++)
            for (int j = i + 1; j < curbLines.Count; j++)
            {
                if (TryBuildSidewalkCandidate(curbLines[i], curbLines[j], out var polygon))
                {
                    project.CadEntities.Add(polygon);
                    sidewalk++;
                }
                if (TryBuildCorridorCandidate(curbLines[i], curbLines[j], 2.0, 25.0,
                    "Дороги_Асфальт_Кандидаты", "Автомобильная дорога", "ROAD_BETWEEN_CURBS", "ROAD_CORRIDOR", out var road))
                {
                    project.CadEntities.Add(road);
                    roadCorridors++;
                }
            }

            project.RebuildLayerStatesFromEntities();
            string summary =
                $"Городская пиксельная автосборка: опорных точек {seeds.Count}; линий-кандидатов {built}; " +
                $"полос тротуара-кандидатов {sidewalk}; дорожных коридоров между бордюрами {roadCorridors}; отклонено связей по пикселям {pixelRejected}, " +
                $"по геометрии {geometryRejected}. Исходные точки и ручные объекты не изменялись.";
            return new BuildReport(seeds.Count, built, sidewalk, pixelRejected, geometryRejected, summary);
        }

        private static List<List<FieldSurveyPoint>> BuildChains(
            List<Seed> source, double maxStep, SKBitmap bitmap,
            double minE, double minN, double maxE, double maxN,
            ref int pixelRejected, ref int geometryRejected)
        {
            var remaining = source.GroupBy(s => s.Point.Number).Select(g => g.First()).ToList();
            var result = new List<List<FieldSurveyPoint>>();
            while (remaining.Count >= 2)
            {
                var start = remaining.OrderBy(s => s.Point.Y).ThenBy(s => s.Point.X).First();
                remaining.Remove(start);
                var chain = new List<FieldSurveyPoint> { start.Point };
                Seed current = start;
                double previousAngle = double.NaN;

                while (remaining.Count > 0)
                {
                    var candidates = remaining.Select(s =>
                    {
                        double dx = s.Point.X - current.Point.X, dy = s.Point.Y - current.Point.Y;
                        double distance = Math.Sqrt(dx * dx + dy * dy);
                        double angle = Math.Atan2(dy, dx);
                        double turn = double.IsNaN(previousAngle) ? 0 : Math.Abs(NormalizeAngle(angle - previousAngle));
                        return (Seed: s, Distance: distance, Angle: angle, Turn: turn);
                    }).Where(x => x.Distance <= maxStep)
                      .OrderBy(x => x.Distance + x.Turn * 2.0).ToList();

                    bool accepted = false;
                    foreach (var candidate in candidates)
                    {
                        // Reject sharp reversals and W-like zigzags; a real intersection is a node, not a forced chain turn.
                        bool isCurbAlignment = source[0].Code is "БР" or "БРВ";
                        // A curb chain must follow its own edge: do not hop sideways to the
                        // parallel opposite curb or form a W at a driveway/intersection.
                        if (candidate.Turn > 2.05 ||
                            (isCurbAlignment && candidate.Distance < 4.0 && candidate.Turn > 0.65))
                        {
                            geometryRejected++;
                            continue;
                        }
                        if (!PixelLinkSupported(bitmap, current.Point, candidate.Seed.Point,
                                current.Color, candidate.Seed.Color, minE, minN, maxE, maxN))
                        {
                            pixelRejected++;
                            continue;
                        }
                        chain.Add(candidate.Seed.Point);
                        previousAngle = candidate.Angle;
                        current = candidate.Seed;
                        remaining.Remove(candidate.Seed);
                        accepted = true;
                        break;
                    }
                    if (!accepted) break;
                }

                if (chain.Count >= 2) result.Add(RemoveMicroSpikes(chain));
                else if (remaining.Count > 0)
                {
                    var next = remaining.OrderBy(s => Distance(s.Point, start.Point)).First();
                    if (Distance(next.Point, start.Point) <= maxStep) remaining.Remove(next);
                }
            }
            return result;
        }

        private static bool PixelLinkSupported(SKBitmap bitmap, FieldSurveyPoint a, FieldSurveyPoint b,
            SKColor colorA, SKColor colorB, double minE, double minN, double maxE, double maxN)
        {
            double length = Distance(a, b);
            int samples = Math.Clamp((int)Math.Ceiling(length / Math.Max(0.25, (maxE - minE) / bitmap.Width * 2.0)), 3, 80);
            double endpointDistance = ColorDistance(colorA, colorB);
            if (endpointDistance > 95) return false;
            double total = 0;
            int valid = 0;
            for (int i = 1; i < samples; i++)
            {
                double t = i / (double)samples;
                double x = a.X + (b.X - a.X) * t;
                double y = a.Y + (b.Y - a.Y) * t;
                var c = Sample(bitmap, x, y, minE, minN, maxE, maxN);
                if (c.Alpha == 0) continue;
                var expected = new SKColor(
                    (byte)((colorA.Red + colorB.Red) / 2),
                    (byte)((colorA.Green + colorB.Green) / 2),
                    (byte)((colorA.Blue + colorB.Blue) / 2));
                total += ColorDistance(c, expected);
                valid++;
            }
            return valid >= Math.Max(2, samples / 2) && total / valid <= 72;
        }

        private static List<FieldSurveyPoint> RemoveMicroSpikes(List<FieldSurveyPoint> input)
        {
            if (input.Count < 3) return input;
            var output = new List<FieldSurveyPoint> { input[0] };
            for (int i = 1; i < input.Count - 1; i++)
            {
                var a = output[^1]; var b = input[i]; var c = input[i + 1];
                double ab = Distance(a, b), bc = Distance(b, c), ac = Distance(a, c);
                if (ab < 0.35 || bc < 0.35) continue;
                double cosine = Math.Clamp((ab * ab + bc * bc - ac * ac) / (2 * ab * bc), -1, 1);
                double interior = Math.Acos(cosine);
                double deviation = Math.Abs(Math.PI - interior);
                // Remove short alternating W-like spikes only when the middle survey vertex
                // barely changes the alignment. Long/structural corners remain untouched.
                double offset = DistanceToSegment(b, a, c);
                if (ab <= 1.25 && bc <= 1.25 && deviation < 0.72 && offset < 0.32) continue;
                output.Add(b);
            }
            output.Add(input[^1]);
            return output;
        }

        private static List<CadPolylineEntity> BuildIntersectionArcCandidates(List<CadPolylineEntity> lines)
        {
            var arcs = new List<CadPolylineEntity>();
            for (int i = 0; i < lines.Count; i++)
            for (int j = i + 1; j < lines.Count; j++)
            {
                var a = lines[i]; var b = lines[j];
                if (a.Points.Count < 2 || b.Points.Count < 2) continue;
                var endsA = new[] { (P: a.Points[0], N: a.Points[1]), (P: a.Points[^1], N: a.Points[^2]) };
                var endsB = new[] { (P: b.Points[0], N: b.Points[1]), (P: b.Points[^1], N: b.Points[^2]) };
                double bestGap = 2.5;
                ((double X,double Y) P,(double X,double Y) N) ea = default, eb = default;
                foreach (var xa in endsA)
                foreach (var xb in endsB)
                {
                    double gap = Math.Sqrt(Math.Pow(xa.P.X-xb.P.X,2)+Math.Pow(xa.P.Y-xb.P.Y,2));
                    if (gap < bestGap) { bestGap=gap; ea=xa; eb=xb; }
                }
                if (bestGap >= 2.5) continue;

                double ax=ea.N.X-ea.P.X, ay=ea.N.Y-ea.P.Y;
                double bx=eb.N.X-eb.P.X, by=eb.N.Y-eb.P.Y;
                double al=Math.Sqrt(ax*ax+ay*ay), bl=Math.Sqrt(bx*bx+by*by);
                if (al < 1.25 || bl < 1.25) continue;
                ax/=al; ay/=al; bx/=bl; by/=bl;
                double dot=Math.Clamp(ax*bx+ay*by,-1,1);
                double theta=Math.Acos(dot);
                if (theta < Math.PI/4 || theta > 3*Math.PI/4) continue;

                const double radius=1.0;
                double tangent=radius/Math.Tan(theta/2);
                if (tangent > Math.Min(al,bl)*0.75) continue;
                double px=(ea.P.X+eb.P.X)*0.5, py=(ea.P.Y+eb.P.Y)*0.5;
                double sx=ax+bx, sy=ay+by, sl=Math.Sqrt(sx*sx+sy*sy);
                if (sl < 1e-6) continue;
                double cx=px+(sx/sl)*(radius/Math.Sin(theta/2));
                double cy=py+(sy/sl)*(radius/Math.Sin(theta/2));
                double x1=px+ax*tangent, y1=py+ay*tangent;
                double x2=px+bx*tangent, y2=py+by*tangent;
                double start=Math.Atan2(y1-cy,x1-cx), finish=Math.Atan2(y2-cy,x2-cx);
                double sweep=NormalizeAngle(finish-start);
                if (Math.Abs(sweep) > Math.PI) continue;

                var arc = new CadPolylineEntity
                {
                    LayerName = "Дороги_Бордюры_Дуги",
                    NetworkType = "Автомобильная дорога",
                    Material = "CURB_INTERSECTION_ARC",
                    BlockName = OutputBlockName,
                    FieldSemantics = $"CITY_TOPOLOGY|JUNCTION_FILLET|R_M={radius:F1}|REVIEW_CANDIDATE=1",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsUserEdited = false
                };
                for (int k=0;k<=8;k++)
                {
                    double angle=start+sweep*k/8.0;
                    arc.Points.Add((cx+radius*Math.Cos(angle),cy+radius*Math.Sin(angle)));
                    arc.PointZ.Add(0);
                }
                arcs.Add(arc);
            }
            return arcs;
        }

        private static bool TryBuildSidewalkCandidate(CadPolylineEntity a, CadPolylineEntity b, out CadPolylineEntity polygon)
        {
            return TryBuildCorridorCandidate(a, b, 0.6, 2.0, "Дороги_Тротуары_Кандидаты",
                "Тротуар", "SIDEWALK_CANDIDATE", "BETWEEN_CURBS", out polygon);
        }

        private static bool TryBuildCorridorCandidate(CadPolylineEntity a, CadPolylineEntity b,
            double minWidth, double maxWidth, string layer, string network, string material, string role,
            out CadPolylineEntity polygon)
        {
            polygon = new CadPolylineEntity();
            if (a.Points.Count < 2 || b.Points.Count < 2) return false;
            var a0 = a.Points[0]; var a1 = a.Points[^1];
            var b0 = b.Points[0]; var b1 = b.Points[^1];
            double la = Math.Sqrt(Math.Pow(a1.X - a0.X, 2) + Math.Pow(a1.Y - a0.Y, 2));
            double lb = Math.Sqrt(Math.Pow(b1.X - b0.X, 2) + Math.Pow(b1.Y - b0.Y, 2));
            if (la < 2 || lb < 2 || Math.Min(la, lb) / Math.Max(la, lb) < 0.35) return false;
            double parallel = Math.Abs((a1.X-a0.X)*(b1.X-b0.X)+(a1.Y-a0.Y)*(b1.Y-b0.Y))/(la*lb);
            if (parallel < 0.94) return false;
            double d0 = PointSegmentDistance(b0.X,b0.Y,a0.X,a0.Y,a1.X,a1.Y);
            double d1 = PointSegmentDistance(b1.X,b1.Y,a0.X,a0.Y,a1.X,a1.Y);
            double width = (d0+d1)*0.5;
            if (width < minWidth || width > maxWidth || Math.Abs(d0-d1) > Math.Max(0.8, width*0.25)) return false;
            polygon = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = network,
                Material = material,
                BlockName = OutputBlockName,
                FieldSemantics = $"CITY_TOPOLOGY|{role}|WIDTH_M={width:F2}|REVIEW=1",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsUserEdited = false
            };
            foreach (var p in a.Points) { polygon.Points.Add(p); polygon.PointZ.Add(0); }
            foreach (var p in b.Points.Reverse()) { polygon.Points.Add(p); polygon.PointZ.Add(0); }
            polygon.Points.Add(polygon.Points[0]); polygon.PointZ.Add(0);
            return true;
        }

        private static CadPolylineEntity MakeLine(string layer, string network, string code,
            IReadOnlyList<FieldSurveyPoint> points, string semantics)
        {
            var entity = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = network,
                Material = code,
                BlockName = OutputBlockName,
                FieldSemantics = "CITY_TOPOLOGY|" + semantics + "|REVIEW_CANDIDATE=1",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsUserEdited = false
            };
            foreach (var p in points) { entity.Points.Add((p.X, p.Y)); entity.PointZ.Add(p.Z); }
            return entity;
        }

        private static SKColor Sample(SKBitmap bitmap, double x, double y,
            double minE, double minN, double maxE, double maxN)
        {
            int px = (int)Math.Round((x-minE)/(maxE-minE)*(bitmap.Width-1));
            int py = (int)Math.Round((maxN-y)/(maxN-minN)*(bitmap.Height-1));
            if (px < 0 || py < 0 || px >= bitmap.Width || py >= bitmap.Height) return SKColors.Transparent;
            long r=0,g=0,b=0; int count=0;
            for(int dy=-1;dy<=1;dy++) for(int dx=-1;dx<=1;dx++)
            {
                int sx=px+dx, sy=py+dy;
                if(sx<0||sy<0||sx>=bitmap.Width||sy>=bitmap.Height) continue;
                var c=bitmap.GetPixel(sx,sy); if(c.Alpha<200) continue;
                r+=c.Red; g+=c.Green; b+=c.Blue; count++;
            }
            return count==0 ? SKColors.Transparent : new SKColor((byte)(r/count),(byte)(g/count),(byte)(b/count));
        }

        private static double ColorDistance(SKColor a, SKColor b)
        {
            double dr=a.Red-b.Red, dg=a.Green-b.Green, db=a.Blue-b.Blue;
            return Math.Sqrt(0.30*dr*dr+0.59*dg*dg+0.11*db*db);
        }
        private static double Distance(FieldSurveyPoint a, FieldSurveyPoint b) =>
            Math.Sqrt(Math.Pow(a.X-b.X,2)+Math.Pow(a.Y-b.Y,2));
        private static double DistanceToSegment(FieldSurveyPoint p, FieldSurveyPoint a, FieldSurveyPoint b)
        {
            double dx=b.X-a.X,dy=b.Y-a.Y,l2=dx*dx+dy*dy;
            if(l2<1e-9) return Distance(p,a);
            double t=Math.Clamp(((p.X-a.X)*dx+(p.Y-a.Y)*dy)/l2,0,1);
            return Math.Sqrt(Math.Pow(p.X-(a.X+t*dx),2)+Math.Pow(p.Y-(a.Y+t*dy),2));
        }
        private static double PointSegmentDistance(double x,double y,double ax,double ay,double bx,double by)
        {
            double dx=bx-ax,dy=by-ay,l2=dx*dx+dy*dy;
            if(l2<1e-9) return Math.Sqrt(Math.Pow(x-ax,2)+Math.Pow(y-ay,2));
            double t=Math.Clamp(((x-ax)*dx+(y-ay)*dy)/l2,0,1);
            return Math.Sqrt(Math.Pow(x-(ax+t*dx),2)+Math.Pow(y-(ay+t*dy),2));
        }
        private static double NormalizeAngle(double angle)
        {
            while(angle>Math.PI) angle-=2*Math.PI;
            while(angle< -Math.PI) angle+=2*Math.PI;
            return angle;
        }
    }
}