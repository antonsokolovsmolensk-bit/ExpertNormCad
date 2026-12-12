using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public static class GostNetworkRouter
    {
        public static List<AuditIssueAndImprovement> AnalyzeRoadCrossings(
            List<CadPolylineEntity> roads,
            List<CadPolylineEntity> pipes)
        {
            var issues = new List<AuditIssueAndImprovement>();
            var recordedNodes = new List<(double X, double Y, string Layer)>();

            foreach (var pipe in pipes)
            {
                if (pipe.IsProposedOptimization || !pipe.IsEngineeringNetwork || pipe.Points.Count < 2) continue;

                for (int i = 0; i < pipe.Points.Count - 1; i++)
                {
                    var p1 = pipe.Points[i];
                    var p2 = pipe.Points[i + 1];

                    foreach (var road in roads)
                    {
                        for (int j = 0; j < road.Points.Count - 1; j++)
                        {
                            var r1 = road.Points[j];
                            var r2 = road.Points[j + 1];

                            if (SegmentsIntersect(p1, p2, r1, r2, out var inter))
                            {
                                double angleDeg = ComputeIntersectionAngleDeg(p1, p2, r1, r2);
                                if (Math.Abs(90.0 - angleDeg) > 5.0)
                                {
                                    bool alreadyNear = recordedNodes.Any(n =>
                                        n.Layer == pipe.LayerName &&
                                        Math.Sqrt(Math.Pow(n.X - inter.X, 2) + Math.Pow(n.Y - inter.Y, 2)) < 8.0);

                                    if (alreadyNear) continue;
                                    recordedNodes.Add((inter.X, inter.Y, pipe.LayerName));

                                    issues.Add(new AuditIssueAndImprovement
                                    {
                                        Severity = IssueSeverity.Critical,
                                        Category = IssueCategory.NetworkRoutingAndGost,
                                        BalanceHolderTag = pipe.BalanceHolder,
                                        Location = $"Слой «{pipe.LayerName}» ({pipe.NetworkType}), узел ({inter.X:F1}; {inter.Y:F1})",
                                        NormativeReference = "СП 42.13330.2016 п. 12.35 / СП 18.13330.2019",
                                        ProblemDescription = $"Пересечение с дорогой («{road.LayerName}») под углом {angleDeg:F1}° (по ГОСТ требуется 90° ± 5°).",
                                        WasValue = $"Угол {angleDeg:F1}°",
                                        ProposedImprovement = "Построить обход вдоль полосы отвода с ортогональным переходом 90° через проезжую часть.",
                                        ActionButtonTitle = "Отрисовать обход 90° на плане",
                                        ActionCode = "DRAW_ROUTE_90",
                                        HasCoordinates = true,
                                        TargetX = inter.X,
                                        TargetY = inter.Y
                                    });
                                }
                            }
                        }
                    }
                }
            }

            return issues;
        }

        public static (int BuiltCount, double FirstRouteX, double FirstRouteY) BuildOptimizedOrthogonalRoutes(
            UnifiedProjectModel project,
            double roadClearanceMeters = 3.5)
        {
            project.CadEntities.RemoveAll(e => e.IsProposedOptimization);

            var roads = project.CadEntities.Where(e => e.NetworkType == "Автомобильная дорога").ToList();
            var pipes = project.CadEntities.Where(e => !e.IsProposedOptimization && e.IsEngineeringNetwork).ToList();

            var newRoutes = new List<CadPolylineEntity>();
            var recordedNodes = new List<(double X, double Y)>();

            foreach (var pipe in pipes)
            {
                for (int i = 0; i < pipe.Points.Count - 1; i++)
                {
                    var p1 = pipe.Points[i];
                    var p2 = pipe.Points[i + 1];

                    foreach (var road in roads)
                    {
                        for (int j = 0; j < road.Points.Count - 1; j++)
                        {
                            var r1 = road.Points[j];
                            var r2 = road.Points[j + 1];

                            if (!SegmentsIntersect(p1, p2, r1, r2, out var inter)) continue;

                            double angleDeg = ComputeIntersectionAngleDeg(p1, p2, r1, r2);
                            if (Math.Abs(90.0 - angleDeg) <= 5.0) continue;

                            if (recordedNodes.Any(n => Math.Sqrt(Math.Pow(n.X - inter.X, 2) + Math.Pow(n.Y - inter.Y, 2)) < 8.0))
                                continue;
                            recordedNodes.Add((inter.X, inter.Y));

                            double rdx = r2.X - r1.X;
                            double rdy = r2.Y - r1.Y;
                            double rLen = Math.Sqrt(rdx * rdx + rdy * rdy);
                            if (rLen < 1e-6) continue;

                            double tx = rdx / rLen;
                            double ty = rdy / rLen;
                            double nx = -ty;
                            double ny = tx;

                            double sign1 = ((p1.X - inter.X) * nx + (p1.Y - inter.Y) * ny) >= 0 ? 1.0 : -1.0;
                            double sign2 = -sign1;

                            var wellA = (inter.X + nx * sign1 * roadClearanceMeters, inter.Y + ny * sign1 * roadClearanceMeters);
                            var wellB = (inter.X + nx * sign2 * roadClearanceMeters, inter.Y + ny * sign2 * roadClearanceMeters);

                            var optRoute = new CadPolylineEntity
                            {
                                HandleId = $"OPT_{newRoutes.Count + 1}",
                                LayerName = "ПРОЕКТ_ОПТИМИЗАЦИЯ_90_ГОСТ",
                                NetworkType = pipe.NetworkType + " [ГОСТ 90°]",
                                BalanceHolder = pipe.BalanceHolder,
                                IsEngineeringNetwork = true,
                                DiameterMm = pipe.DiameterMm > 0 ? pipe.DiameterMm : 200,
                                SlopePermille = pipe.SlopePermille > 0 ? pipe.SlopePermille : 5.0,
                                InvertDepthM = pipe.InvertDepthM > 0 ? pipe.InvertDepthM : 2.1,
                                IsProposedOptimization = true
                            };

                            optRoute.Points.Add(p1);
                            optRoute.Points.Add(wellA);
                            optRoute.Points.Add(wellB);
                            optRoute.Points.Add(p2);

                            newRoutes.Add(optRoute);
                            if (newRoutes.Count >= 120) break;
                        }
                        if (newRoutes.Count >= 120) break;
                    }
                    if (newRoutes.Count >= 120) break;
                }
                if (newRoutes.Count >= 120) break;
            }

            project.CadEntities.AddRange(newRoutes);
            double fx = newRoutes.Count > 0 ? newRoutes[0].Points[1].X : 0;
            double fy = newRoutes.Count > 0 ? newRoutes[0].Points[1].Y : 0;
            return (newRoutes.Count, fx, fy);
        }

        public static void ExportOptimizedRoutesToDxf(string outputPath, UnifiedProjectModel project)
        {
            var doc = new CadDocument();
            var optLayer = new Layer("ПРОЕКТ_ОПТИМИЗАЦИЯ_90_ГОСТ")
            {
                Color = new Color(3)
            };
            doc.Layers.Add(optLayer);

            foreach (var ent in project.CadEntities.Where(e => e.Points.Count >= 2))
            {
                var lw = new LwPolyline
                {
                    Layer = ent.IsProposedOptimization ? optLayer : doc.Layers["0"],
                    IsClosed = false
                };

                foreach (var pt in ent.Points)
                {
                    lw.Vertices.Add(new LwPolyline.Vertex(new CSMath.XY(pt.X, pt.Y)));
                }
                doc.Entities.Add(lw);
            }

            DxfWriter.Write(outputPath, doc);
        }

        private static bool SegmentsIntersect(
            (double X, double Y) a1, (double X, double Y) a2,
            (double X, double Y) b1, (double X, double Y) b2,
            out (double X, double Y) intersection)
        {
            intersection = (0, 0);
            double d = (a2.X - a1.X) * (b2.Y - b1.Y) - (a2.Y - a1.Y) * (b2.X - b1.X);
            if (Math.Abs(d) < 1e-9) return false;

            double t = ((b1.X - a1.X) * (b2.Y - b1.Y) - (b1.Y - a1.Y) * (b2.X - b1.X)) / d;
            double u = ((b1.X - a1.X) * (a2.Y - a1.Y) - (b1.Y - a1.Y) * (a2.X - a1.X)) / d;

            if (t >= 0.0 && t <= 1.0 && u >= 0.0 && u <= 1.0)
            {
                intersection = (a1.X + t * (a2.X - a1.X), a1.Y + t * (a2.Y - a1.Y));
                return true;
            }
            return false;
        }

        private static double ComputeIntersectionAngleDeg(
            (double X, double Y) a1, (double X, double Y) a2,
            (double X, double Y) b1, (double X, double Y) b2)
        {
            double vx1 = a2.X - a1.X;
            double vy1 = a2.Y - a1.Y;
            double vx2 = b2.X - b1.X;
            double vy2 = b2.Y - b1.Y;
            double len1 = Math.Sqrt(vx1 * vx1 + vy1 * vy1);
            double len2 = Math.Sqrt(vx2 * vx2 + vy2 * vy2);
            if (len1 < 1e-9 || len2 < 1e-9) return 90.0;
            double cosTheta = Math.Abs((vx1 * vx2 + vy1 * vy2) / (len1 * len2));
            cosTheta = Math.Clamp(cosTheta, 0.0, 1.0);
            return Math.Acos(cosTheta) * (180.0 / Math.PI);
        }
    }
}