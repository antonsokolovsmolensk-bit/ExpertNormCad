using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    public sealed class FemNode3D
    {
        public int Id { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public bool[] Fix { get; } = new bool[6];
        public double[] Load { get; } = new double[6];
        public double[] Spring { get; } = new double[6];
        public double[] Disp { get; } = new double[6];
    }

    public sealed class FemBarElement3D
    {
        public int Id { get; set; }
        public int NodeI { get; set; }
        public int NodeJ { get; set; }
        public string GroupTag { get; set; } = string.Empty;
        public double E_TPerM2 { get; set; } = 3.06e6;
        public double G_TPerM2 { get; set; } = 1.275e6;
        public double Area_M2 { get; set; }
        public double Iy_M4 { get; set; }
        public double Iz_M4 { get; set; }
        public double Jt_M4 { get; set; }
        public double MaxAxialN_Ton { get; set; }
        public double MaxMoment_TonM { get; set; }
        public double MaxShear_Ton { get; set; }
    }

    public sealed class FemPlateCell
    {
        public int Id { get; set; }
        public int N1 { get; set; }
        public int N2 { get; set; }
        public int N3 { get; set; }
        public int N4 { get; set; }
        public string GroupTag { get; set; } = string.Empty;
        public double ThicknessM { get; set; }
        public double E_TPerM2 { get; set; } = 3.06e6;
        public double Nu { get; set; } = 0.20;
        public double PressureZ_TPerM2 { get; set; }
        public double Mx_TonMPerM { get; set; }
        public double My_TonMPerM { get; set; }
        public double Mxy_TonMPerM { get; set; }
        public double Nx_TonPerM { get; set; }
        public double Ny_TonPerM { get; set; }
        public double AvgSettlementMm { get; set; }
    }

    public sealed class FemModel3D
    {
        public string Title { get; set; } = string.Empty;
        public List<FemNode3D> Nodes { get; } = new();
        public List<FemBarElement3D> Bars { get; } = new();
        public List<FemPlateCell> Plates { get; } = new();
        public double MaxDisplacementMm { get; set; }
        public double MaxMoment_TonM { get; set; }
        public double SolveTimeMs { get; set; }
        public List<RcCalcResult> ConcreteChecks { get; } = new();
    }

    public static class BuiltInFemSolver
    {
        public static FemModel3D BuildModelFromProject(
            string title,
            IReadOnlyList<SoilProfileLayer> soils,
            IReadOnlyList<UnifiedStructureElement> elements)
        {
            SessionBlackBoxLogger.Log("3D-МКЭ", $"Построение 3D-модели «{title}» для {elements.Count(e => e.IsIncluded)} элементов...");
            var model = new FemModel3D { Title = title };
            int nextNodeId = 1;
            int nextBarId = 1;
            int nextPlateId = 1;
            double xCursor = 0.0;

            foreach (var el in elements.Where(e => e.IsIncluded))
            {
                try
                {
                    SessionBlackBoxLogger.Log("3D-МКЭ",
                        $"Элемент {el.Code} «{el.Name}»: kind={el.Kind}, L={el.LengthM:F2}, B={el.WidthM:F2}, " +
                        $"base={el.BaseDepthM:F2}, скважина={el.BoreholeId}");
                }
                catch { }

                // Защита от мусорной геометрии: NaN/бесконечность и абсурдные размеры ломают сборку модели
                if (!double.IsFinite(el.LengthM) || !double.IsFinite(el.WidthM) ||
                    double.IsNaN(el.BaseDepthM) ||
                    el.WidthM < 0 || el.LengthM > 500 || el.WidthM > 200)
                {
                    throw new InvalidOperationException(
                        $"⛔ НЕКОРРЕКТНАЯ ГЕОМЕТРИЯ элемента «{el.Code} {el.Name}»: L={el.LengthM}, B={el.WidthM}, base={el.BaseDepthM}. 3D-МКЭ остановлен.");
                }

                var bhSoils = soils
                    .Where(s => s.BoreholeId.Equals(el.BoreholeId, StringComparison.OrdinalIgnoreCase) &&
                                s.BottomDepthM > s.TopDepthM &&
                                (s.ModulusE_MPa > 0 || s.RockRc_MPa > 0))
                    .OrderBy(s => s.TopDepthM)
                    .ToList();

                if (bhSoils.Count == 0)
                    throw new InvalidOperationException($"⛔ НЕТ ДАННЫХ ИГИ: для «{el.Code} {el.Name}» нет слоёв с E > 0 по скважине «{el.BoreholeId}». 3D-МКЭ остановлен.");

                if (el.Kind == StructureElementType.BoredPilePier && el.LengthM > 0 && el.WidthM > 0)
                {
                    double d = el.WidthM;
                    double area = Math.PI * d * d * 0.25;
                    double iner = Math.PI * Math.Pow(d, 4) / 64.0;
                    double bp = 0.9 * (1.5 * d + 0.5);
                    double pitDepth = Math.Clamp(el.BaseDepthM, 0.0, el.LengthM - 0.5);
                    double maxBoreholeDepth = bhSoils.Max(s => s.BottomDepthM);

                    if (el.LengthM > maxBoreholeDepth + 1e-4)
                        throw new InvalidOperationException($"Длина сваи «{el.Code}» ({el.LengthM:F2} м) превышает глубину скважины «{el.BoreholeId}» ({maxBoreholeDepth:F2} м).");

                    const int segs = 12;
                    double dz = el.LengthM / segs;
                    int firstNode = nextNodeId;

                    for (int k = 0; k <= segs; k++)
                    {
                        double z = k * dz;
                        var node = new FemNode3D
                        {
                            Id = nextNodeId++,
                            X = xCursor,
                            Y = 0.0,
                            Z = -z
                        };

                        double zBelowPit = z - pitDepth;
                        if (zBelowPit > 0.01)
                        {
                            var layer = bhSoils.FirstOrDefault(s => z >= s.TopDepthM - 1e-4 && z <= s.BottomDepthM + 1e-4)
                                        ?? throw new InvalidOperationException($"На глубине {z:F2} м не найден слой ИГЭ в скважине «{el.BoreholeId}».");
                            double kProp = layer.RockRc_MPa > 5.0 ? 8000.0 : (layer.LiquidityIndexIL <= 0.0 ? 1400.0 : 800.0);
                            double weight = (k == segs) ? 0.5 : 1.0;
                            double springK = kProp * zBelowPit * bp * dz * weight;
                            node.Spring[0] = springK;
                            node.Spring[1] = springK;
                        }

                        if (k == segs)
                        {
                            node.Fix[2] = true;
                            node.Fix[5] = true;
                            if (el.RockEmbedmentM >= 0.5)
                            {
                                node.Fix[0] = true;
                                node.Fix[1] = true;
                                node.Fix[3] = true;
                                node.Fix[4] = true;
                            }
                        }

                        model.Nodes.Add(node);

                        if (k > 0)
                        {
                            model.Bars.Add(new FemBarElement3D
                            {
                                Id = nextBarId++,
                                NodeI = node.Id - 1,
                                NodeJ = node.Id,
                                GroupTag = el.Code,
                                E_TPerM2 = el.ConcreteEb_TPerM2 > 0 ? el.ConcreteEb_TPerM2 : 3.25e6,
                                G_TPerM2 = (el.ConcreteEb_TPerM2 > 0 ? el.ConcreteEb_TPerM2 : 3.25e6) / 2.4,
                                Area_M2 = area,
                                Iy_M4 = iner,
                                Iz_M4 = iner,
                                Jt_M4 = iner * 2.0
                            });
                        }
                    }

                    var head = model.Nodes[firstNode - 1];
                    head.Load[0] = el.HorizontalLoad_Ton;
                    head.Load[2] = -el.VerticalLoad_Ton;
                    head.Load[4] = el.Moment_TonM;
                    if (el.IsFixedHead)
                    {
                        head.Fix[3] = true;
                        head.Fix[4] = true;
                    }
                    xCursor += 6.0;
                }
                else if (el.Kind == StructureElementType.ChannelWithSlab && el.LengthM > 0 && el.WidthM > 0)
                {
                    if (el.BaseDepthM <= 0)
                        throw new InvalidOperationException($"Для плиты «{el.Code}» не задана глубина заложения подошвы.");

                    var (c1Kpa, _, _, _) = LiraAndReverseCheckEngine.CalculateSubgradeCoefficients(bhSoils, el.WidthM, el.BaseDepthM);
                    double c1TonM3 = c1Kpa / 9.81;

                    int nx = Math.Clamp((int)Math.Round(el.LengthM / 1.8), 4, 24);
                    int ny = Math.Clamp((int)Math.Round(el.WidthM / 1.8), 3, 8);
                    double dx = el.LengthM / nx;
                    double dy = el.WidthM / ny;
                    double cellArea = dx * dy;
                    double thick = el.WallOrSlabThickM > 0 ? el.WallOrSlabThickM : 0.25;
                    double qTonM2 = el.VerticalLoad_Ton / (el.LengthM * el.WidthM);

                    int baseNode = nextNodeId;
                    for (int iy = 0; iy <= ny; iy++)
                    {
                        for (int ix = 0; ix <= nx; ix++)
                        {
                            double wNode = ((ix == 0 || ix == nx) ? 0.5 : 1.0) * ((iy == 0 || iy == ny) ? 0.5 : 1.0);
                            var node = new FemNode3D
                            {
                                Id = nextNodeId++,
                                X = xCursor + ix * dx,
                                Y = iy * dy,
                                Z = 0.0
                            };
                            node.Spring[2] = c1TonM3 * cellArea * wNode;
                            model.Nodes.Add(node);
                        }
                    }

                    int stride = nx + 1;
                    var nCorner1 = model.Nodes[baseNode - 1];
                    var nCorner2 = model.Nodes[baseNode - 1 + nx];
                    nCorner1.Fix[0] = true;
                    nCorner1.Fix[1] = true;
                    nCorner2.Fix[1] = true;

                    for (int iy = 0; iy < ny; iy++)
                    {
                        for (int ix = 0; ix < nx; ix++)
                        {
                            int n1 = baseNode + iy * stride + ix;
                            model.Plates.Add(new FemPlateCell
                            {
                                Id = nextPlateId++,
                                N1 = n1,
                                N2 = n1 + 1,
                                N3 = n1 + 1 + stride,
                                N4 = n1 + stride,
                                GroupTag = el.Code,
                                ThicknessM = thick,
                                E_TPerM2 = el.ConcreteEb_TPerM2 > 0 ? el.ConcreteEb_TPerM2 : 3.06e6,
                                Nu = 0.20,
                                PressureZ_TPerM2 = qTonM2
                            });
                        }
                    }
                    xCursor += el.LengthM + 8.0;
                }
                else if (el.Kind == StructureElementType.UndergroundPipeCasing && el.LengthM > 0 && el.WidthM > 0)
                {
                    double d = el.WidthM;
                    double t = el.WallOrSlabThickM > 0 ? el.WallOrSlabThickM : 0.012;
                    double rMean = Math.Max(0.05, (d - t) * 0.5);
                    double area = 2.0 * Math.PI * rMean * t;
                    double iner = Math.PI * Math.Pow(rMean, 3) * t;
                    string mat = (el.Name + " " + el.ConcreteClass).ToUpperInvariant();
                    double eb = mat.Contains("ПНД") ? 0.10e6 : (mat.Contains("Ж/Б") || mat.Contains("ЖБ") ? 3.06e6 : 21.0e6);

                    int segs = Math.Clamp((int)Math.Round(el.LengthM / 2.5), 4, 16);
                    double dx = el.LengthM / segs;
                    double qLinTonPerM = Math.Max(1.0, el.VerticalLoad_Ton / Math.Max(1.0, el.LengthM));
                    int firstPipeNode = nextNodeId;

                    for (int k = 0; k <= segs; k++)
                    {
                        var node = new FemNode3D
                        {
                            Id = nextNodeId++,
                            X = xCursor + k * dx,
                            Y = 0.0,
                            Z = -Math.Max(0.5, el.BaseDepthM)
                        };
                        double w = (k == 0 || k == segs) ? 0.5 : 1.0;
                        node.Spring[2] = 1800.0 * d * dx * w;
                        node.Load[2] = -qLinTonPerM * dx * w;
                        if (k == 0 || k == segs)
                        {
                            node.Fix[0] = true;
                            node.Fix[1] = true;
                            node.Fix[3] = true;
                        }
                        model.Nodes.Add(node);

                        if (k > 0)
                        {
                            model.Bars.Add(new FemBarElement3D
                            {
                                Id = nextBarId++,
                                NodeI = node.Id - 1,
                                NodeJ = node.Id,
                                GroupTag = el.Code,
                                E_TPerM2 = eb,
                                G_TPerM2 = eb / 2.6,
                                Area_M2 = area,
                                Iy_M4 = iner,
                                Iz_M4 = iner,
                                Jt_M4 = iner * 2.0
                            });
                        }
                    }
                    double visStep = Math.Min(el.LengthM, 18.0);
                    xCursor += visStep + 4.0;
                }
            }
            return model;
        }

        public static void Solve(
            FemModel3D model,
            IReadOnlyList<UnifiedStructureElement> sourceElements,
            IProgress<int>? progress = null,
            CancellationToken ct = default)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int nNodes = model.Nodes.Count;
            if (nNodes == 0) return;
            int totalDof = nNodes * 6;
            var nodeMap = model.Nodes.ToDictionary(n => n.Id);
            progress?.Report(5);

            var sparseRows = new Dictionary<int, double>[totalDof];
            for (int i = 0; i < totalDof; i++) sparseRows[i] = new Dictionary<int, double>(36);
            var fGlobal = new double[totalDof];

            void AddK(int r, int c, double val)
            {
                if (Math.Abs(val) < 1e-18) return;
                if (sparseRows[r].TryGetValue(c, out double cur)) sparseRows[r][c] = cur + val;
                else sparseRows[r][c] = val;
            }

            for (int i = 0; i < nNodes; i++)
            {
                var nd = model.Nodes[i];
                int baseDof = i * 6;
                for (int d = 0; d < 6; d++)
                {
                    fGlobal[baseDof + d] += nd.Load[d];
                    if (nd.Spring[d] > 0) AddK(baseDof + d, baseDof + d, nd.Spring[d]);
                }
            }

            foreach (var bar in model.Bars)
            {
                ct.ThrowIfCancellationRequested();
                var ni = nodeMap[bar.NodeI];
                var nj = nodeMap[bar.NodeJ];
                double dx = nj.X - ni.X, dy = nj.Y - ni.Y, dz = nj.Z - ni.Z;
                double L = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (L < 1e-6) continue;
                var kLoc = BuildLocalBarStiffness12x12(bar, L);
                var tMat = BuildTransformationMatrix12x12(dx, dy, dz, L);
                var kGlobElem = MultiplyTransposeA_B_A(tMat, kLoc);
                int idxI = (ni.Id - 1) * 6;
                int idxJ = (nj.Id - 1) * 6;
                for (int r = 0; r < 12; r++)
                {
                    int gr = r < 6 ? idxI + r : idxJ + (r - 6);
                    for (int c = 0; c < 12; c++)
                    {
                        int gc = c < 6 ? idxI + c : idxJ + (c - 6);
                        AddK(gr, gc, kGlobElem[r, c]);
                    }
                }
            }

            progress?.Report(25);
            foreach (var pl in model.Plates)
            {
                ct.ThrowIfCancellationRequested();
                var n1 = nodeMap[pl.N1];
                var n2 = nodeMap[pl.N2];
                var n4 = nodeMap[pl.N4];
                double lx = Math.Abs(n2.X - n1.X);
                double ly = Math.Abs(n4.Y - n1.Y);
                if (lx < 1e-4 || ly < 1e-4) continue;
                var kShell24 = BuildFullShellStiffness24x24(lx, ly, pl.ThicknessM, pl.E_TPerM2, pl.Nu);
                int[] nodeIds = { pl.N1, pl.N2, pl.N3, pl.N4 };
                for (int a = 0; a < 4; a++)
                {
                    int baseA = (nodeIds[a] - 1) * 6;
                    if (Math.Abs(pl.PressureZ_TPerM2) > 1e-8)
                        fGlobal[baseA + 2] -= pl.PressureZ_TPerM2 * (lx * ly * 0.25);
                    for (int da = 0; da < 6; da++)
                    {
                        int gr = baseA + da;
                        int lr = a * 6 + da;
                        for (int b = 0; b < 4; b++)
                        {
                            int baseB = (nodeIds[b] - 1) * 6;
                            for (int db = 0; db < 6; db++)
                            {
                                int gc = baseB + db;
                                int lc = b * 6 + db;
                                AddK(gr, gc, kShell24[lr, lc]);
                            }
                        }
                    }
                }
            }

            progress?.Report(38);

            var fixedDofs = new HashSet<int>();
            for (int i = 0; i < nNodes; i++)
            {
                var nd = model.Nodes[i];
                for (int d = 0; d < 6; d++)
                    if (nd.Fix[d]) fixedDofs.Add(i * 6 + d);
            }

            foreach (int dof in fixedDofs)
            {
                sparseRows[dof].Clear();
                sparseRows[dof][dof] = 1.0;
                fGlobal[dof] = 0.0;
            }
            for (int r = 0; r < totalDof; r++)
            {
                if (fixedDofs.Contains(r)) continue;
                foreach (int fd in fixedDofs) sparseRows[r].Remove(fd);
            }

            progress?.Report(45);
            ct.ThrowIfCancellationRequested();
            double[] u = SolveSparsePcg(sparseRows, fGlobal, progress, ct);
            progress?.Report(88);
            double maxDispMm = 0;
            for (int i = 0; i < nNodes; i++)
            {
                var nd = model.Nodes[i];
                int baseDof = i * 6;
                for (int d = 0; d < 6; d++) nd.Disp[d] = u[baseDof + d];
                double magMm = Math.Sqrt(nd.Disp[0] * nd.Disp[0] + nd.Disp[1] * nd.Disp[1] + nd.Disp[2] * nd.Disp[2]) * 1000.0;
                if (magMm > maxDispMm) maxDispMm = magMm;
            }
            model.MaxDisplacementMm = Math.Round(maxDispMm, 2);

            double globalMaxM = 0;
            foreach (var bar in model.Bars)
            {
                ct.ThrowIfCancellationRequested();
                var ni = nodeMap[bar.NodeI];
                var nj = nodeMap[bar.NodeJ];
                double dx = nj.X - ni.X, dy = nj.Y - ni.Y, dz = nj.Z - ni.Z;
                double L = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (L < 1e-6) continue;
                var kLoc = BuildLocalBarStiffness12x12(bar, L);
                var tMat = BuildTransformationMatrix12x12(dx, dy, dz, L);
                var uGlob = new double[12];
                for (int d = 0; d < 6; d++) { uGlob[d] = ni.Disp[d]; uGlob[d + 6] = nj.Disp[d]; }
                var uLoc = new double[12];
                for (int r = 0; r < 12; r++)
                    for (int c = 0; c < 12; c++)
                        uLoc[r] += tMat[r, c] * uGlob[c];
                var fLoc = new double[12];
                for (int r = 0; r < 12; r++)
                    for (int c = 0; c < 12; c++)
                        fLoc[r] += kLoc[r, c] * uLoc[c];
                bar.MaxAxialN_Ton = Math.Round(Math.Max(Math.Abs(fLoc[0]), Math.Abs(fLoc[6])), 2);
                bar.MaxShear_Ton = Math.Round(Math.Max(Math.Max(Math.Abs(fLoc[1]), Math.Abs(fLoc[2])), Math.Max(Math.Abs(fLoc[7]), Math.Abs(fLoc[8]))), 2);
                bar.MaxMoment_TonM = Math.Round(Math.Max(Math.Max(Math.Abs(fLoc[4]), Math.Abs(fLoc[5])), Math.Max(Math.Abs(fLoc[10]), Math.Abs(fLoc[11]))), 3);
                if (bar.MaxMoment_TonM > globalMaxM) globalMaxM = bar.MaxMoment_TonM;
            }

            foreach (var pl in model.Plates)
            {
                ct.ThrowIfCancellationRequested();
                var n1 = nodeMap[pl.N1];
                var n2 = nodeMap[pl.N2];
                var n3 = nodeMap[pl.N3];
                var n4 = nodeMap[pl.N4];
                double lx = Math.Abs(n2.X - n1.X);
                double ly = Math.Abs(n4.Y - n1.Y);
                pl.AvgSettlementMm = Math.Round(Math.Abs(n1.Disp[2] + n2.Disp[2] + n3.Disp[2] + n4.Disp[2]) * 0.25 * 1000.0, 2);

                double epsX = 0.5 * ((n2.Disp[0] - n1.Disp[0]) + (n3.Disp[0] - n4.Disp[0])) / lx;
                double epsY = 0.5 * ((n4.Disp[1] - n1.Disp[1]) + (n3.Disp[1] - n2.Disp[1])) / ly;
                double dMem = (pl.E_TPerM2 * pl.ThicknessM) / (1.0 - pl.Nu * pl.Nu);
                pl.Nx_TonPerM = Math.Round(dMem * (epsX + pl.Nu * epsY), 2);
                pl.Ny_TonPerM = Math.Round(dMem * (epsY + pl.Nu * epsX), 2);

                double dRigid = (pl.E_TPerM2 * Math.Pow(pl.ThicknessM, 3)) / (12.0 * (1.0 - pl.Nu * pl.Nu));
                double dThetaY_dx = 0.5 * ((n2.Disp[4] - n1.Disp[4]) + (n3.Disp[4] - n4.Disp[4])) / lx;
                double dThetaX_dy = 0.5 * ((n4.Disp[3] - n1.Disp[3]) + (n3.Disp[3] - n2.Disp[3])) / ly;
                double dThetaY_dy = 0.5 * ((n4.Disp[4] - n1.Disp[4]) + (n3.Disp[4] - n2.Disp[4])) / ly;
                double dThetaX_dx = 0.5 * ((n2.Disp[3] - n1.Disp[3]) + (n3.Disp[3] - n4.Disp[3])) / lx;
                double kappaX = -dThetaY_dx;
                double kappaY = dThetaX_dy;
                double kappaXY = 0.5 * (dThetaX_dx - dThetaY_dy);
                pl.Mx_TonMPerM = Math.Round(Math.Abs(dRigid * (kappaX + pl.Nu * kappaY)), 3);
                pl.My_TonMPerM = Math.Round(Math.Abs(dRigid * (kappaY + pl.Nu * kappaX)), 3);
                pl.Mxy_TonMPerM = Math.Round(Math.Abs(dRigid * (1.0 - pl.Nu) * kappaXY), 3);
                double peakPlateM = Math.Max(pl.Mx_TonMPerM, pl.My_TonMPerM);
                if (peakPlateM > globalMaxM) globalMaxM = peakPlateM;
            }
            model.MaxMoment_TonM = Math.Round(globalMaxM, 3);

            model.ConcreteChecks.Clear();
            foreach (var el in sourceElements.Where(e => e.IsIncluded))
            {
                ct.ThrowIfCancellationRequested();
                if (el.Kind == StructureElementType.BoredPilePier)
                {
                    var groupBars = model.Bars.Where(b => b.GroupTag == el.Code).ToList();
                    if (groupBars.Count == 0) continue;
                    var rcInp = new RcCalcInput
                    {
                        ElementMark = $"{el.Code} ({el.Name})",
                        CalcType = RcCalcType.EccentricCompressionCircle,
                        ConcreteClass = el.ConcreteClass,
                        WidthB_Mm = el.WidthM * 1000.0,
                        HeightH_Mm = el.WidthM * 1000.0,
                        As_Cm2 = el.TotalRebarArea_Cm2,
                        MomentM_KnM = groupBars.Max(b => b.MaxMoment_TonM) * 9.81,
                        AxialForceN_Kn = groupBars.Max(b => b.MaxAxialN_Ton) * 9.81,
                        ShearForceQ_Kn = groupBars.Max(b => b.MaxShear_Ton) * 9.81
                    };
                    model.ConcreteChecks.Add(ReinforcedConcreteCalcEngine.Calculate(rcInp));
                }
                else if (el.Kind == StructureElementType.ChannelWithSlab)
                {
                    var groupPlates = model.Plates.Where(p => p.GroupTag == el.Code).ToList();
                    if (groupPlates.Count == 0) continue;
                    double maxMomentPerMeter = groupPlates.Max(p => Math.Max(p.Mx_TonMPerM, p.My_TonMPerM)) * 9.81;
                    var rcInp = new RcCalcInput
                    {
                        ElementMark = $"{el.Code} ({el.Name}, полоса 1 м)",
                        CalcType = RcCalcType.BendingRect,
                        ConcreteClass = el.ConcreteClass,
                        WidthB_Mm = 1000.0,
                        HeightH_Mm = el.WallOrSlabThickM * 1000.0,
                        As_Cm2 = el.RebarArea_Cm2PerM,
                        MomentM_KnM = maxMomentPerMeter
                    };
                    model.ConcreteChecks.Add(ReinforcedConcreteCalcEngine.Calculate(rcInp));
                }
            }
            sw.Stop();
            model.SolveTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        }

        private static double[,] BuildFullShellStiffness24x24(double lx, double ly, double t, double E, double nu)
        {
            var kShell = new double[24, 24];
            double[] gp = { -1.0 / Math.Sqrt(3.0), 1.0 / Math.Sqrt(3.0) };
            double detJ = (lx * ly) * 0.25;
            double dMem = (E * t) / (1.0 - nu * nu);
            double gMem = (E * t) / (2.0 * (1.0 + nu));

            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    var bm = BuildMembraneB(gp[i], gp[j], lx, ly);
                    for (int r = 0; r < 8; r++)
                    {
                        int gr = (r / 2) * 6 + (r % 2);
                        for (int c = 0; c < 8; c++)
                        {
                            int gc = (c / 2) * 6 + (c % 2);
                            double val = bm[0, r] * dMem * (bm[0, c] + nu * bm[1, c])
                                       + bm[1, r] * dMem * (nu * bm[0, c] + bm[1, c])
                                       + bm[2, r] * gMem * bm[2, c];
                            kShell[gr, gc] += val * detJ;
                        }
                    }
                }
            }

            var kPlate12 = BuildMindlinPlateStiffness12x12(lx, ly, t, E, nu);
            int[] plateOffsets = { 2, 3, 4 };
            for (int a = 0; a < 4; a++)
                for (int da = 0; da < 3; da++)
                {
                    int gr = a * 6 + plateOffsets[da];
                    int lr = a * 3 + da;
                    for (int b = 0; b < 4; b++)
                        for (int db = 0; db < 3; db++)
                        {
                            int gc = b * 6 + plateOffsets[db];
                            int lc = b * 3 + db;
                            kShell[gr, gc] += kPlate12[lr, lc];
                        }
                }

            double drillStiff = 1e-4 * E * t * lx * ly;
            for (int a = 0; a < 4; a++) kShell[a * 6 + 5, a * 6 + 5] += drillStiff;
            return kShell;
        }

        private static double[,] BuildMembraneB(double xi, double eta, double lx, double ly)
        {
            var bm = new double[3, 8];
            double[] xiN = { -1, 1, 1, -1 };
            double[] etaN = { -1, -1, 1, 1 };
            for (int a = 0; a < 4; a++)
            {
                double dN_dx = (0.25 * xiN[a] * (1.0 + etaN[a] * eta)) * (2.0 / lx);
                double dN_dy = (0.25 * etaN[a] * (1.0 + xiN[a] * xi)) * (2.0 / ly);
                int col = a * 2;
                bm[0, col + 0] = dN_dx;
                bm[1, col + 1] = dN_dy;
                bm[2, col + 0] = dN_dy;
                bm[2, col + 1] = dN_dx;
            }
            return bm;
        }

        private static double[,] BuildMindlinPlateStiffness12x12(double lx, double ly, double t, double E, double nu)
        {
            var k = new double[12, 12];
            double dBend = (E * t * t * t) / (12.0 * (1.0 - nu * nu));
            double gShear = E / (2.0 * (1.0 + nu));
            double dShear = (5.0 / 6.0) * gShear * t;
            double[] gp = { -1.0 / Math.Sqrt(3.0), 1.0 / Math.Sqrt(3.0) };
            double detJ = (lx * ly) * 0.25;

            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    var bMat = BuildMindlinBendingB(gp[i], gp[j], lx, ly);
                    for (int r = 0; r < 12; r++)
                        for (int c = 0; c < 12; c++)
                        {
                            double bDb = bMat[0, r] * dBend * (bMat[0, c] + nu * bMat[1, c])
                                       + bMat[1, r] * dBend * (nu * bMat[0, c] + bMat[1, c])
                                       + bMat[2, r] * dBend * 0.5 * (1.0 - nu) * bMat[2, c];
                            k[r, c] += bDb * detJ;
                        }
                }
            }

            var bsMat = BuildMindlinShearB(0.0, 0.0, lx, ly);
            double detJCenter = lx * ly;
            for (int r = 0; r < 12; r++)
                for (int c = 0; c < 12; c++)
                {
                    double bsDs = dShear * (bsMat[0, r] * bsMat[0, c] + bsMat[1, r] * bsMat[1, c]);
                    k[r, c] += bsDs * detJCenter;
                }
            return k;
        }

        private static double[,] BuildMindlinBendingB(double xi, double eta, double lx, double ly)
        {
            var b = new double[3, 12];
            double[] xiN = { -1, 1, 1, -1 };
            double[] etaN = { -1, -1, 1, 1 };
            for (int a = 0; a < 4; a++)
            {
                double dN_dx = (0.25 * xiN[a] * (1.0 + etaN[a] * eta)) * (2.0 / lx);
                double dN_dy = (0.25 * etaN[a] * (1.0 + xiN[a] * xi)) * (2.0 / ly);
                int col = a * 3;
                b[0, col + 2] = -dN_dx;
                b[1, col + 1] = dN_dy;
                b[2, col + 1] = dN_dx;
                b[2, col + 2] = -dN_dy;
            }
            return b;
        }

        private static double[,] BuildMindlinShearB(double xi, double eta, double lx, double ly)
        {
            var bs = new double[2, 12];
            double[] xiN = { -1, 1, 1, -1 };
            double[] etaN = { -1, -1, 1, 1 };
            for (int a = 0; a < 4; a++)
            {
                double nVal = 0.25 * (1.0 + xiN[a] * xi) * (1.0 + etaN[a] * eta);
                double dN_dx = (0.25 * xiN[a] * (1.0 + etaN[a] * eta)) * (2.0 / lx);
                double dN_dy = (0.25 * etaN[a] * (1.0 + xiN[a] * xi)) * (2.0 / ly);
                int col = a * 3;
                bs[0, col + 0] = dN_dx;
                bs[0, col + 2] = nVal;
                bs[1, col + 0] = dN_dy;
                bs[1, col + 1] = -nVal;
            }
            return bs;
        }

        private static double[,] BuildLocalBarStiffness12x12(FemBarElement3D b, double L)
        {
            var k = new double[12, 12];
            double eaL = b.E_TPerM2 * b.Area_M2 / L;
            double gjL = b.G_TPerM2 * b.Jt_M4 / L;
            double eiz = b.E_TPerM2 * b.Iz_M4;
            double eiy = b.E_TPerM2 * b.Iy_M4;
            double L2 = L * L, L3 = L2 * L;
            k[0, 0] = k[6, 6] = eaL; k[0, 6] = k[6, 0] = -eaL;
            k[3, 3] = k[9, 9] = gjL; k[3, 9] = k[9, 3] = -gjL;
            k[1, 1] = k[7, 7] = 12 * eiz / L3; k[1, 7] = k[7, 1] = -12 * eiz / L3;
            k[1, 5] = k[5, 1] = k[1, 11] = k[11, 1] = 6 * eiz / L2;
            k[7, 5] = k[5, 7] = k[7, 11] = k[11, 7] = -6 * eiz / L2;
            k[5, 5] = k[11, 11] = 4 * eiz / L;
            k[5, 11] = k[11, 5] = 2 * eiz / L;
            k[2, 2] = k[8, 8] = 12 * eiy / L3; k[2, 8] = k[8, 2] = -12 * eiy / L3;
            k[2, 4] = k[4, 2] = k[2, 10] = k[10, 2] = -6 * eiy / L2;
            k[8, 4] = k[4, 8] = k[8, 10] = k[10, 8] = 6 * eiy / L2;
            k[4, 4] = k[10, 10] = 4 * eiy / L;
            k[4, 10] = k[10, 4] = 2 * eiy / L;
            return k;
        }

        private static double[,] BuildTransformationMatrix12x12(double dx, double dy, double dz, double L)
        {
            double cx = dx / L, cy = dy / L, cz = dz / L;
            var r = new double[3, 3];
            if (Math.Abs(cx) < 1e-6 && Math.Abs(cy) < 1e-6)
            {
                double sign = cz >= 0 ? 1.0 : -1.0;
                r[0, 2] = sign;
                r[1, 1] = 1.0;
                r[2, 0] = -sign;
            }
            else
            {
                double dxy = Math.Sqrt(cx * cx + cy * cy);
                r[0, 0] = cx; r[0, 1] = cy; r[0, 2] = cz;
                r[1, 0] = -cy / dxy; r[1, 1] = cx / dxy; r[1, 2] = 0.0;
                r[2, 0] = -cx * cz / dxy; r[2, 1] = -cy * cz / dxy; r[2, 2] = dxy;
            }
            var t = new double[12, 12];
            for (int blk = 0; blk < 4; blk++)
            {
                int off = blk * 3;
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        t[off + i, off + j] = r[i, j];
            }
            return t;
        }

        private static double[,] MultiplyTransposeA_B_A(double[,] t, double[,] kLoc)
        {
            var tmp = new double[12, 12];
            for (int i = 0; i < 12; i++)
                for (int j = 0; j < 12; j++)
                    for (int k = 0; k < 12; k++)
                        tmp[i, j] += t[k, i] * kLoc[k, j];
            var res = new double[12, 12];
            for (int i = 0; i < 12; i++)
                for (int j = 0; j < 12; j++)
                    for (int k = 0; k < 12; k++)
                        res[i, j] += tmp[i, k] * t[k, j];
            return res;
        }

        private static double[] SolveSparsePcg(
            Dictionary<int, double>[] rows,
            double[] b,
            IProgress<int>? progress,
            CancellationToken ct)
        {
            int n = b.Length;
            var rowPtr = new int[n + 1];
            int nnz = 0;
            for (int i = 0; i < n; i++)
            {
                rowPtr[i] = nnz;
                nnz += rows[i].Count;
            }
            rowPtr[n] = nnz;
            var colIdx = new int[nnz];
            var values = new double[nnz];
            int pos = 0;
            for (int i = 0; i < n; i++)
            {
                foreach (var kv in rows[i])
                {
                    colIdx[pos] = kv.Key;
                    values[pos] = kv.Value;
                    pos++;
                }
            }

            var x = new double[n];
            var r = new double[n];
            var z = new double[n];
            var p = new double[n];
            var ap = new double[n];
            var invDiag = new double[n];

            double initialNormSq = 0.0;
            for (int i = 0; i < n; i++)
            {
                double diag = rows[i].TryGetValue(i, out double d) ? d : 0.0;
                if (Math.Abs(diag) < 1e-12)
                    throw new InvalidOperationException($"Нулевая диагональная жёсткость по степени свободы №{i + 1} — проверьте закрепления.");
                invDiag[i] = 1.0 / diag;
                r[i] = b[i];
                z[i] = invDiag[i] * r[i];
                p[i] = z[i];
                initialNormSq += r[i] * r[i];
            }

            double initialNorm = Math.Sqrt(initialNormSq);
            if (initialNorm < 1e-12) return x;

            double rzOld = 0.0;
            for (int i = 0; i < n; i++) rzOld += r[i] * z[i];

            int maxIter = Math.Min(2500, Math.Max(800, n * 2));
            SessionBlackBoxLogger.Log("3D-МКЭ", $"Запуск решателя PCG: узлов={n / 6}, DOF={n}, ненулевых элементов={nnz}, лимит итераций={maxIter}");
            bool converged = false;
            double relError = double.PositiveInfinity;
            for (int iter = 0; iter < maxIter; iter++)
            {
                if (iter % 150 == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(45 + Math.Min(40, (iter * 40) / maxIter));
                }

                for (int i = 0; i < n; i++)
                {
                    double sum = 0.0;
                    for (int k = rowPtr[i]; k < rowPtr[i + 1]; k++)
                        sum += values[k] * p[colIdx[k]];
                    ap[i] = sum;
                }

                double pAp = 0.0;
                for (int i = 0; i < n; i++) pAp += p[i] * ap[i];
                if (Math.Abs(pAp) < 1e-18) break;

                double alpha = rzOld / pAp;
                double rNormSq = 0.0;
                for (int i = 0; i < n; i++)
                {
                    x[i] += alpha * p[i];
                    r[i] -= alpha * ap[i];
                    rNormSq += r[i] * r[i];
                }
                relError = Math.Sqrt(rNormSq) / initialNorm;
                if (relError < 1e-7)
                {
                    converged = true;
                    break;
                }

                double rzNew = 0.0;
                for (int i = 0; i < n; i++)
                {
                    z[i] = invDiag[i] * r[i];
                    rzNew += r[i] * z[i];
                }

                double beta = rzNew / rzOld;
                for (int i = 0; i < n; i++) p[i] = z[i] + beta * p[i];
                rzOld = rzNew;
            }

            if (!converged && relError > 1e-4)
                throw new InvalidOperationException($"Решатель PCG не сошёлся за {maxIter} итераций (относит. невязка {relError:E2}). Проверьте закрепления и жёсткости схемы.");

            return x;
        }

        public static string RunAnalyticalBenchmark()
        {
            var mBar = new FemModel3D { Title = "Эталон: Консольный стержень" };
            double L = 4.0, E = 3.0e6, I = 0.005, P = 10.0;
            mBar.Nodes.Add(new FemNode3D { Id = 1, X = 0, Y = 0, Z = 0 });
            mBar.Nodes.Add(new FemNode3D { Id = 2, X = L, Y = 0, Z = 0 });
            for (int d = 0; d < 6; d++) mBar.Nodes[0].Fix[d] = true;
            mBar.Nodes[1].Load[2] = -P;
            mBar.Bars.Add(new FemBarElement3D { Id = 1, NodeI = 1, NodeJ = 2, E_TPerM2 = E, Area_M2 = 0.2, Iy_M4 = I, Iz_M4 = I, Jt_M4 = I });
            Solve(mBar, Array.Empty<UnifiedStructureElement>());
            double exactBarMm = (P * Math.Pow(L, 3) / (3.0 * E * I)) * 1000.0;
            double femBarMm = Math.Abs(mBar.Nodes[1].Disp[2]) * 1000.0;

            var mPlate = new FemModel3D { Title = "Эталон: Плита Навье 6x6м" };
            double a = 6.0, t = 0.20, nu = 0.20, q = 1.0;
            int nDiv = 12;
            double step = a / nDiv;
            for (int iy = 0; iy <= nDiv; iy++)
            {
                for (int ix = 0; ix <= nDiv; ix++)
                {
                    var nd = new FemNode3D { Id = iy * (nDiv + 1) + ix + 1, X = ix * step, Y = iy * step, Z = 0 };
                    nd.Fix[0] = nd.Fix[1] = nd.Fix[5] = true;
                    if (ix == 0 || ix == nDiv || iy == 0 || iy == nDiv) nd.Fix[2] = true;
                    mPlate.Nodes.Add(nd);
                }
            }
            int pid = 1;
            for (int iy = 0; iy < nDiv; iy++)
            {
                for (int ix = 0; ix < nDiv; ix++)
                {
                    int n1 = iy * (nDiv + 1) + ix + 1;
                    mPlate.Plates.Add(new FemPlateCell
                    {
                        Id = pid++,
                        N1 = n1,
                        N2 = n1 + 1,
                        N3 = n1 + nDiv + 2,
                        N4 = n1 + nDiv + 1,
                        ThicknessM = t,
                        E_TPerM2 = E,
                        Nu = nu,
                        PressureZ_TPerM2 = q
                    });
                }
            }
            Solve(mPlate, Array.Empty<UnifiedStructureElement>());
            double dRigid = (E * Math.Pow(t, 3)) / (12.0 * (1.0 - nu * nu));
            double exactPlateMm = (0.00406 * q * Math.Pow(a, 4) / dRigid) * 1000.0;
            int centerNodeIdx = (nDiv / 2) * (nDiv + 1) + (nDiv / 2);
            double femPlateMm = Math.Abs(mPlate.Nodes[centerNodeIdx].Disp[2]) * 1000.0;

            return $"ВЕРИФИКАЦИЯ 3D-МКЭ НА АНАЛИТИЧЕСКИХ ЭТАЛОНАХ:\n" +
                   $"1. Консольный стержень (L=4 м, P=10 т): Теория = {exactBarMm:F3} мм | МКЭ = {femBarMm:F3} мм (погрешность {Math.Abs(femBarMm - exactBarMm) / exactBarMm * 100:F2}%)\n" +
                   $"2. Плита Миндлина 6×6 м (ряд Навье): Теория = {exactPlateMm:F3} мм | МКЭ = {femPlateMm:F3} мм (погрешность {Math.Abs(femPlateMm - exactPlateMm) / exactPlateMm * 100:F2}%)";
        }

        public enum FemFieldKind
        {
            Settlement,
            Moment
        }

        public sealed class FemRenderOptions
        {
            public bool ShowPlates { get; set; } = true;
            public bool ShowBars { get; set; } = true;
            public bool ShowDeformed { get; set; } = true;
            public bool ShowAxes { get; set; } = true;
            public bool ShowLegend { get; set; } = true;
            public bool ShowGrid { get; set; } = true;
            public FemFieldKind Field { get; set; } = FemFieldKind.Settlement;
            public double DeformationScale { get; set; } = 50.0;
            public double YawDeg { get; set; } = 35.0;
            public double PitchDeg { get; set; } = 30.0;
            public double Zoom { get; set; } = 1.0;
        }

        public static void RenderFemIsofields(SKCanvas canvas, int width, int height, FemModel3D model, double yawDeg = 35, double pitchDeg = 30)
            => RenderFemIsofields(canvas, width, height, model,
                new FemRenderOptions { YawDeg = yawDeg, PitchDeg = pitchDeg });

        public static void RenderFemIsofields(SKCanvas canvas, int width, int height, FemModel3D model, FemRenderOptions options)
        {
            options ??= new FemRenderOptions();
            canvas.Clear(new SKColor(14, 18, 26));
            if (model.Nodes.Count == 0) return;

            double minX = model.Nodes.Min(n => n.X), maxX = model.Nodes.Max(n => n.X);
            double minY = model.Nodes.Min(n => n.Y), maxY = model.Nodes.Max(n => n.Y);
            double minZ = model.Nodes.Min(n => n.Z), maxZ = model.Nodes.Max(n => n.Z);
            double cx = (minX + maxX) * 0.5;
            double cy = (minY + maxY) * 0.5;
            double cz = (minZ + maxZ) * 0.5;
            double span = Math.Max(5.0, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
            float scale = (float)(Math.Min(width, height) * 0.60 / span * Math.Clamp(options.Zoom, 0.25, 5.0));
            double yaw = options.YawDeg * Math.PI / 180.0;
            double pitch = options.PitchDeg * Math.PI / 180.0;
            double defScale = options.ShowDeformed ? Math.Clamp(options.DeformationScale, 0.0, 500.0) : 0.0;

            SKPoint Project(FemNode3D nd, bool deformed)
            {
                double wx = (nd.X + (deformed ? nd.Disp[0] * defScale : 0.0)) - cx;
                double wy = (nd.Y + (deformed ? nd.Disp[1] * defScale : 0.0)) - cy;
                double wz = (nd.Z + (deformed ? nd.Disp[2] * defScale : 0.0)) - cz;
                double rx = wx * Math.Cos(yaw) - wy * Math.Sin(yaw);
                double ry = wx * Math.Sin(yaw) + wy * Math.Cos(yaw);
                double sx = width * 0.5 + rx * scale;
                double sy = height * 0.54 - (ry * Math.Sin(pitch) + wz * Math.Cos(pitch)) * scale;
                return new SKPoint((float)sx, (float)sy);
            }

            static SKColor Ramp(double t)
            {
                t = Math.Clamp(t, 0.0, 1.0);
                SKColor a, b;
                double u;
                if (t < 0.25) { a = new SKColor(30, 64, 175); b = new SKColor(6, 182, 212); u = t / 0.25; }
                else if (t < 0.50) { a = new SKColor(6, 182, 212); b = new SKColor(34, 197, 94); u = (t - 0.25) / 0.25; }
                else if (t < 0.75) { a = new SKColor(34, 197, 94); b = new SKColor(250, 204, 21); u = (t - 0.50) / 0.25; }
                else { a = new SKColor(250, 204, 21); b = new SKColor(239, 68, 68); u = (t - 0.75) / 0.25; }
                return new SKColor(
                    (byte)(a.Red + (b.Red - a.Red) * u),
                    (byte)(a.Green + (b.Green - a.Green) * u),
                    (byte)(a.Blue + (b.Blue - a.Blue) * u));
            }

            var nodeMap = model.Nodes.ToDictionary(n => n.Id);

            // Базовая сетка на подошве — даёт ощущение объёма и плоскости.
            if (options.ShowGrid)
            {
                using var gridPaint = new SKPaint
                {
                    Color = new SKColor(51, 65, 85, 90),
                    StrokeWidth = 0.8f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };
                double gx0 = minX - (maxX - minX) * 0.08, gx1 = maxX + (maxX - minX) * 0.08;
                double gy0 = minY - (maxY - minY) * 0.08, gy1 = maxY + (maxY - minY) * 0.08;
                for (int i = 0; i <= 10; i++)
                {
                    double tx = gx0 + (gx1 - gx0) * i / 10.0;
                    double ty = gy0 + (gy1 - gy0) * i / 10.0;
                    canvas.DrawLine(Project(new FemNode3D { X = tx, Y = gy0, Z = minZ }, false),
                                    Project(new FemNode3D { X = tx, Y = gy1, Z = minZ }, false), gridPaint);
                    canvas.DrawLine(Project(new FemNode3D { X = gx0, Y = ty, Z = minZ }, false),
                                    Project(new FemNode3D { X = gx1, Y = ty, Z = minZ }, false), gridPaint);
                }
            }

            double maxSettle = Math.Max(0.01, model.Plates.Count > 0
                ? model.Plates.Max(p => Math.Abs(p.AvgSettlementMm))
                : model.MaxDisplacementMm);
            double maxPlateMoment = Math.Max(0.001, model.Plates.Count > 0
                ? model.Plates.Max(p => Math.Max(Math.Abs(p.Mx_TonMPerM), Math.Abs(p.My_TonMPerM)))
                : model.MaxMoment_TonM);

            double FieldValue(FemPlateCell p) => options.Field == FemFieldKind.Moment
                ? Math.Max(Math.Abs(p.Mx_TonMPerM), Math.Abs(p.My_TonMPerM))
                : Math.Abs(p.AvgSettlementMm);
            double fieldMax = options.Field == FemFieldKind.Moment ? maxPlateMoment : maxSettle;

            using var edgePaint = new SKPaint
            {
                Color = new SKColor(15, 23, 42, 190),
                StrokeWidth = 0.8f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };
            using var ghostPaint = new SKPaint
            {
                Color = new SKColor(100, 116, 139, 105),
                StrokeWidth = 0.7f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };

            // Пластины: заливка по изополю + контур; при деформациях — серый недеформированный каркас.
            if (options.ShowPlates)
            {
                foreach (var pl in model.Plates)
                {
                    if (!nodeMap.TryGetValue(pl.N1, out var n1) || !nodeMap.TryGetValue(pl.N2, out var n2) ||
                        !nodeMap.TryGetValue(pl.N3, out var n3) || !nodeMap.TryGetValue(pl.N4, out var n4))
                        continue;

                    if (options.ShowDeformed)
                    {
                        using var ghostPath = new SKPath();
                        ghostPath.MoveTo(Project(n1, false));
                        ghostPath.LineTo(Project(n2, false));
                        ghostPath.LineTo(Project(n3, false));
                        ghostPath.LineTo(Project(n4, false));
                        ghostPath.Close();
                        canvas.DrawPath(ghostPath, ghostPaint);
                    }

                    double t = Math.Clamp(FieldValue(pl) / Math.Max(1e-9, fieldMax), 0.0, 1.0);
                    var color = Ramp(t);
                    using var fill = new SKPaint { Color = color.WithAlpha(215), Style = SKPaintStyle.Fill, IsAntialias = true };
                    using var path = new SKPath();
                    path.MoveTo(Project(n1, true));
                    path.LineTo(Project(n2, true));
                    path.LineTo(Project(n3, true));
                    path.LineTo(Project(n4, true));
                    path.Close();
                    canvas.DrawPath(path, fill);
                    canvas.DrawPath(path, edgePaint);
                }
            }

            // Стержни: цвет по моменту, толщина зависит от усилия.
            if (options.ShowBars)
            {
                double maxBarM = Math.Max(0.001, model.Bars.Count > 0 ? model.Bars.Max(b => Math.Abs(b.MaxMoment_TonM)) : 0.0);
                foreach (var bar in model.Bars)
                {
                    if (!nodeMap.TryGetValue(bar.NodeI, out var ni) || !nodeMap.TryGetValue(bar.NodeJ, out var nj))
                        continue;
                    double t = Math.Clamp(Math.Abs(bar.MaxMoment_TonM) / maxBarM, 0.0, 1.0);
                    var col = Ramp(t);
                    using var linePaint = new SKPaint
                    {
                        Color = new SKColor(col.Red, col.Green, col.Blue, 235),
                        StrokeWidth = 2.0f + (float)t * 3.2f,
                        IsAntialias = true,
                        StrokeCap = SKStrokeCap.Round
                    };
                    canvas.DrawLine(Project(ni, true), Project(nj, true), linePaint);
                }
            }

            using var font = new SKFont(SKTypeface.Default, 12f);
            using var smallFont = new SKFont(SKTypeface.Default, 10.5f);
            using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var dimTxt = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };

            // Максимальное перемещение — маркер и подпись.
            if (options.ShowDeformed && options.Field == FemFieldKind.Settlement)
            {
                var peak = model.Nodes.OrderByDescending(n => Math.Abs(n.Disp[2])).FirstOrDefault();
                if (peak != null && Math.Abs(peak.Disp[2]) * 1000.0 > 0.01)
                {
                    var pp = Project(peak, true);
                    using var ring = new SKPaint
                    {
                        Color = new SKColor(248, 250, 252, 230),
                        StrokeWidth = 1.8f,
                        Style = SKPaintStyle.Stroke,
                        IsAntialias = true
                    };
                    canvas.DrawCircle(pp, 5.5f, ring);
                    canvas.DrawText($"max {Math.Abs(peak.Disp[2]) * 1000.0:F2} мм",
                        pp.X + 9, pp.Y - 6, SKTextAlign.Left, smallFont, txt);
                }
            }

            // Оси координат X/Y/Z (экранный триплет, поворачивается вместе со сценой).
            if (options.ShowAxes)
            {
                float ox = 74, oy = height - 74, axisLen = 46f;
                SKPoint AxisDir(double vx, double vy, double vz)
                {
                    double rx = vx * Math.Cos(yaw) - vy * Math.Sin(yaw);
                    double ry = vx * Math.Sin(yaw) + vy * Math.Cos(yaw);
                    double sx = rx;
                    double sy = -(ry * Math.Sin(pitch) + vz * Math.Cos(pitch));
                    double n = Math.Sqrt(sx * sx + sy * sy);
                    if (n < 1e-6) n = 1;
                    return new SKPoint((float)(sx / n * axisLen), (float)(sy / n * axisLen));
                }

                void DrawAxis(SKPoint dir, SKColor color, string label)
                {
                    using var ap = new SKPaint { Color = color, StrokeWidth = 2.2f, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
                    canvas.DrawLine(ox, oy, ox + dir.X, oy + dir.Y, ap);
                    var lp = new SKPoint(ox + dir.X * 1.18f, oy + dir.Y * 1.18f);
                    canvas.DrawText(label, lp.X - 4, lp.Y + 4, SKTextAlign.Left, smallFont,
                        new SKPaint { Color = color, IsAntialias = true });
                }

                DrawAxis(AxisDir(1, 0, 0), new SKColor(239, 68, 68), "X");
                DrawAxis(AxisDir(0, 1, 0), new SKColor(34, 197, 94), "Y");
                DrawAxis(AxisDir(0, 0, 1), new SKColor(59, 130, 246), "Z");
                canvas.DrawText("МСК-25 / локальные оси", 18, height - 18, SKTextAlign.Left, smallFont, dimTxt);
            }

            // Легенда изополей: градиент + min/max + название поля.
            if (options.ShowLegend)
            {
                float lx = width - 96, ly = 120, lh = 190, lw = 16;
                for (int i = 0; i < 60; i++)
                {
                    double t = 1.0 - i / 59.0;
                    using var seg = new SKPaint { Color = Ramp(t), Style = SKPaintStyle.Fill, IsAntialias = false };
                    canvas.DrawRect(lx, ly + i * lh / 60f, lw, lh / 60f + 1f, seg);
                }
                using var frame = new SKPaint
                {
                    Color = new SKColor(203, 213, 225, 200),
                    StrokeWidth = 1f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };
                canvas.DrawRect(lx, ly, lw, lh, frame);

                string fieldTitle = options.Field == FemFieldKind.Moment ? "Момент M, т·м/м" : "Осадка Z, мм";
                string maxLabel = options.Field == FemFieldKind.Moment ? fieldMax.ToString("F3") : fieldMax.ToString("F2");
                canvas.DrawText(fieldTitle, lx - 4, ly - 10, SKTextAlign.Left, smallFont, txt);
                canvas.DrawText(maxLabel, lx + lw + 6, ly + 9, SKTextAlign.Left, smallFont, txt);
                canvas.DrawText("0", lx + lw + 6, ly + lh - 1, SKTextAlign.Left, smallFont, dimTxt);
            }

            string fieldName = options.Field == FemFieldKind.Moment ? "моменты в пластинах" : "изополя осадок";
            canvas.DrawText(
                $"3D-МКЭ (оболочка КЭ-44 + стержни КЭ-10): узлов {model.Nodes.Count}, стержней {model.Bars.Count}, пластин {model.Plates.Count} | {fieldName}",
                14, 22, SKTextAlign.Left, font, txt);
            canvas.DrawText(
                $"Макс. перемещение: {model.MaxDisplacementMm:F2} мм | Макс. момент: {model.MaxMoment_TonM:F3} т·м | расчёт {model.SolveTimeMs:F1} мс | деформации ×{options.DeformationScale:F0}",
                14, 42, SKTextAlign.Left, smallFont, dimTxt);
        }
    }
}
