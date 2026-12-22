using ClosedXML.Excel;
using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    /// <summary>Точка облака съёмки: плановые координаты, отметка и происхождение.</summary>
    public sealed class TerrainPoint
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public string Layer { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;

        public TerrainPoint() { }
        public TerrainPoint(double x, double y, double z, string layer = "", string source = "")
        { X = x; Y = y; Z = z; Layer = layer; Source = source; }
    }

    /// <summary>Параметры построения ЦММ.</summary>
    public sealed class TerrainSettings
    {
        /// <summary>Шаг регулярной сетки (DEM), м: 1–5 по заданию.</summary>
        public double GridStepM { get; set; } = 2.0;
        /// <summary>Радиус локальной проверки выбросов, м.</summary>
        public double OutlierRadiusM { get; set; } = 25.0;
        /// <summary>Порог отбраковки в сигмах (по MAD).</summary>
        public double OutlierSigma { get; set; } = 3.0;
        /// <summary>Минимальное отклонение, которое вообще считается выбросом, м.</summary>
        public double OutlierMinDeviationM { get; set; } = 3.0;
        /// <summary>Сколько соседей учитывать в локальной статистике.</summary>
        public int OutlierNeighbourCount { get; set; } = 8;
        /// <summary>Слияние точек, ближе которых по плану, м.</summary>
        public double MergeToleranceM { get; set; } = 0.05;
        /// <summary>Ограничение числа точек в триангуляции (прореживание по сетке).</summary>
        public int MaxTinPoints { get; set; } = 60000;
        /// <summary>Интервалы горизонталей, м.</summary>
        public double[] ContourIntervalsM { get; set; } = { 0.5, 1.0, 5.0 };
        /// <summary>Допустимый диапазон отметок; вне него — мусор.</summary>
        public double MinPlausibleZ { get; set; } = -500.0;
        public double MaxPlausibleZ { get; set; } = 1500.0;
        /// <summary>Ячейка кластеризации области съёмки, м. Отсекает профили/разрезы в других координатах.</summary>
        public double DomainCellM { get; set; } = 200.0;
        /// <summary>Минимальная доля кластера от главного, чтобы считать его частью объекта.</summary>
        public double MinClusterShare { get; set; } = 0.02;
        /// <summary>Не включать подземные сети и кровли: их Z не является отметкой земли.</summary>
        public bool ExcludeUndergroundAndRoofs { get; set; } = true;
        /// <summary>Строить карту уклонов/стока по DEM.</summary>
        public bool BuildSlopeModel { get; set; } = true;
    }

    /// <summary>Горизонталь (изолиния) с отметкой.</summary>
    public sealed class ContourLine
    {
        public double Level { get; set; }
        public bool IsClosed { get; set; }
        public List<(double X, double Y)> Points { get; } = new();
        public double LengthM
        {
            get
            {
                double len = 0;
                for (int i = 1; i < Points.Count; i++)
                    len += Math.Sqrt(Math.Pow(Points[i].X - Points[i - 1].X, 2) + Math.Pow(Points[i].Y - Points[i - 1].Y, 2));
                return len;
            }
        }
    }

    /// <summary>Готовая поверхность: TIN + регулярная сетка + производные характеристики.</summary>
    public sealed class TerrainSurface
    {
        private readonly double[] _px, _py, _pz;
        private readonly int[] _tri;
        private readonly Dictionary<(int, int), List<int>> _triGrid = new();
        private readonly List<int> _largeTriangles = new();
        private readonly double _cell;
        private readonly double _minX, _minY, _maxX, _maxY;
        private readonly int _pointCount;

        // Регулярная сетка (DEM)
        public double DemStep { get; private set; }
        public double DemX0 { get; private set; }
        public double DemY0 { get; private set; }
        public int DemNx { get; private set; }
        public int DemNy { get; private set; }
        public double[] DemZ { get; private set; } = Array.Empty<double>();
        public int DemValidCells { get; private set; }

        public IReadOnlyList<TerrainPoint> Points { get; }
        public int TriangleCount => _tri.Length / 3;
        /// <summary>Индексы вершин треугольников TIN в исходном порядке.</summary>
        public IReadOnlyList<int> TriangleIndices => _tri;
        public double MinX => _minX;
        public double MinY => _minY;
        public double MaxX => _maxX;
        public double MaxY => _maxY;
        public double MinZ { get; }
        public double MaxZ { get; }
        public double MedianZ { get; }
        public double AreaM2 { get; }

        public TerrainSurface(IReadOnlyList<TerrainPoint> points, List<int> triangles)
        {
            Points = points;
            _pointCount = points.Count;
            _px = points.Select(p => p.X).ToArray();
            _py = points.Select(p => p.Y).ToArray();
            _pz = points.Select(p => p.Z).ToArray();
            _tri = triangles.ToArray();

            _minX = _px.Length > 0 ? _px.Min() : 0;
            _maxX = _px.Length > 0 ? _px.Max() : 0;
            _minY = _py.Length > 0 ? _py.Min() : 0;
            _maxY = _py.Length > 0 ? _py.Max() : 0;

            var sorted = _pz.OrderBy(z => z).ToArray();
            MinZ = sorted.Length > 0 ? sorted[0] : 0;
            MaxZ = sorted.Length > 0 ? sorted[^1] : 0;
            MedianZ = sorted.Length > 0 ? sorted[sorted.Length / 2] : 0;

            double area = 0;
            for (int t = 0; t < _tri.Length; t += 3)
                area += Math.Abs((_px[_tri[t + 1]] - _px[_tri[t]]) * (_py[_tri[t + 2]] - _py[_tri[t]]) -
                                 (_px[_tri[t + 2]] - _px[_tri[t]]) * (_py[_tri[t + 1]] - _py[_tri[t]])) * 0.5;
            AreaM2 = area;

            _cell = 10.0;
            for (int t = 0; t < _tri.Length; t += 3)
            {
                int a = _tri[t], b = _tri[t + 1], c = _tri[t + 2];
                double tminX = Math.Min(_px[a], Math.Min(_px[b], _px[c]));
                double tmaxX = Math.Max(_px[a], Math.Max(_px[b], _px[c]));
                double tminY = Math.Min(_py[a], Math.Min(_py[b], _py[c]));
                double tmaxY = Math.Max(_py[a], Math.Max(_py[b], _py[c]));
                int gx0 = (int)Math.Floor(tminX / _cell), gx1 = (int)Math.Floor(tmaxX / _cell);
                int gy0 = (int)Math.Floor(tminY / _cell), gy1 = (int)Math.Floor(tmaxY / _cell);
                if ((long)(gx1 - gx0 + 1) * (gy1 - gy0 + 1) > 400)
                {
                    _largeTriangles.Add(t / 3);
                    continue;
                }
                for (int gx = gx0; gx <= gx1; gx++)
                    for (int gy = gy0; gy <= gy1; gy++)
                    {
                        var key = (gx, gy);
                        if (!_triGrid.TryGetValue(key, out var list)) { list = new List<int>(); _triGrid[key] = list; }
                        list.Add(t / 3);
                    }
            }
        }

        /// <summary>Построить регулярную сетку отметок заданного шага (1–5 м).</summary>
        public void BuildDem(double stepM)
        {
            stepM = Math.Clamp(stepM, 0.5, 50.0);
            if (_px.Length == 0) { DemZ = Array.Empty<double>(); return; }

            double width = Math.Max(1.0, _maxX - _minX);
            double height = Math.Max(1.0, _maxY - _minY);
            int nx = (int)Math.Floor(width / stepM) + 1;
            int ny = (int)Math.Floor(height / stepM) + 1;
            const int MaxCells = 4_000_000;
            while ((long)nx * ny > MaxCells)
            {
                stepM *= 1.5;
                nx = (int)Math.Floor(width / stepM) + 1;
                ny = (int)Math.Floor(height / stepM) + 1;
            }

            DemStep = stepM;
            DemX0 = _minX;
            DemY0 = _minY;
            DemNx = nx;
            DemNy = ny;
            DemZ = new double[nx * ny];
            int valid = 0;
            for (int iy = 0; iy < ny; iy++)
            {
                double y = DemY0 + iy * stepM;
                for (int ix = 0; ix < nx; ix++)
                {
                    double x = DemX0 + ix * stepM;
                    if (TrySampleTin(x, y, out double z))
                    {
                        DemZ[iy * nx + ix] = z;
                        valid++;
                    }
                    else
                    {
                        DemZ[iy * nx + ix] = double.NaN;
                    }
                }
            }
            DemValidCells = valid;
        }

        /// <summary>Отметка поверхности в любой точке плана. Вне контура — ближайшая точка.</summary>
        public double SampleZ(double x, double y) => SampleZ(x, y, out _);

        public double SampleZ(double x, double y, out bool exact)
        {
            if (TrySampleTin(x, y, out double z)) { exact = true; return z; }
            exact = false;
            return NearestPointZ(x, y);
        }

        /// <summary>Точная интерполяция по TIN; false — точка вне выпуклого контура.</summary>
        public bool TrySampleZ(double x, double y, out double z) => TrySampleTin(x, y, out z);

        private bool TrySampleTin(double x, double y, out double z)
        {
            z = 0;
            if (_tri.Length == 0) return false;

            int gx = (int)Math.Floor(x / _cell), gy = (int)Math.Floor(y / _cell);
            if (_triGrid.TryGetValue((gx, gy), out var list))
                foreach (int t in list)
                    if (TriangleZ(x, y, t, out z)) return true;

            foreach (int t in _largeTriangles)
                if (TriangleZ(x, y, t, out z)) return true;

            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0) continue;
                    if (!_triGrid.TryGetValue((gx + dx, gy + dy), out var nb)) continue;
                    foreach (int t in nb)
                        if (TriangleZ(x, y, t, out z)) return true;
                }
            return false;
        }

        private bool TriangleZ(double x, double y, int t, out double z)
        {
            z = 0;
            int i0 = _tri[t * 3], i1 = _tri[t * 3 + 1], i2 = _tri[t * 3 + 2];
            double x0 = _px[i0], y0 = _py[i0], x1 = _px[i1], y1 = _py[i1], x2 = _px[i2], y2 = _py[i2];
            double den = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
            if (Math.Abs(den) < 1e-12) return false;
            double w0 = ((y1 - y2) * (x - x2) + (x2 - x1) * (y - y2)) / den;
            double w1 = ((y2 - y0) * (x - x2) + (x0 - x2) * (y - y2)) / den;
            double w2 = 1.0 - w0 - w1;
            const double eps = -1e-9;
            if (w0 < eps || w1 < eps || w2 < eps) return false;
            z = w0 * _pz[i0] + w1 * _pz[i1] + w2 * _pz[i2];
            return true;
        }

        private double NearestPointZ(double x, double y)
        {
            if (_pointCount == 0) return 0;
            double best = double.MaxValue, bz = _pz[0];
            for (int i = 0; i < _pointCount; i++)
            {
                double d = (x - _px[i]) * (x - _px[i]) + (y - _py[i]) * (y - _py[i]);
                if (d < best) { best = d; bz = _pz[i]; }
            }
            return bz;
        }

        /// <summary>Уклон в точке, % (по плоскости треугольника TIN; вне контура — 0).</summary>
        public double SlopePercentAt(double x, double y, double hMeters = 1.0)
        {
            if (TrySampleTinGradient(x, y, out double dzdx, out double dzdy))
                return Math.Sqrt(dzdx * dzdx + dzdy * dzdy) * 100.0;

            // вне контура — центральные разности по ближайшим отметкам
            double h = Math.Max(0.25, hMeters);
            dzdx = (SampleZ(x + h, y) - SampleZ(x - h, y)) / (2 * h);
            dzdy = (SampleZ(x, y + h) - SampleZ(x, y - h)) / (2 * h);
            return Math.Sqrt(dzdx * dzdx + dzdy * dzdy) * 100.0;
        }

        private bool TrySampleTinGradient(double x, double y, out double dzdx, out double dzdy)
        {
            dzdx = dzdy = 0;
            if (_tri.Length == 0) return false;

            int gx = (int)Math.Floor(x / _cell), gy = (int)Math.Floor(y / _cell);
            if (_triGrid.TryGetValue((gx, gy), out var list))
            {
                foreach (int t in list)
                    if (TriangleGradient(x, y, t, out dzdx, out dzdy)) return true;
            }
            foreach (int t in _largeTriangles)
                if (TriangleGradient(x, y, t, out dzdx, out dzdy)) return true;
            return false;
        }

        private bool TriangleGradient(double x, double y, int t, out double dzdx, out double dzdy)
        {
            dzdx = dzdy = 0;
            int i0 = _tri[t * 3], i1 = _tri[t * 3 + 1], i2 = _tri[t * 3 + 2];
            double x0 = _px[i0], y0 = _py[i0], x1 = _px[i1], y1 = _py[i1], x2 = _px[i2], y2 = _py[i2];
            double den = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
            if (Math.Abs(den) < 1e-12) return false;
            double w0 = ((y1 - y2) * (x - x2) + (x2 - x1) * (y - y2)) / den;
            double w1 = ((y2 - y0) * (x - x2) + (x0 - x2) * (y - y2)) / den;
            double w2 = 1.0 - w0 - w1;
            const double eps = -1e-9;
            if (w0 < eps || w1 < eps || w2 < eps) return false;

            double det = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(det) < 1e-12) return false;
            // вырожденные («игольчатые») треугольники дают физически бессмысленный уклон
            if (Math.Abs(det) * 0.5 < 0.25) return false;
            double z0 = _pz[i0], z1 = _pz[i1], z2 = _pz[i2];
            dzdx = ((z1 - z0) * (y2 - y0) - (z2 - z0) * (y1 - y0)) / det;
            dzdy = ((z2 - z0) * (x1 - x0) - (z1 - z0) * (x2 - x0)) / det;
            return true;
        }

        /// <summary>Направление стока (единичный вектор вниз по склону) и уклон, %.</summary>
        public (double Dx, double Dy, double SlopePercent) Downhill(double x, double y, double hMeters = 1.0)
        {
            if (!TrySampleTinGradient(x, y, out double dzdx, out double dzdy))
            {
                double h = Math.Max(0.25, hMeters);
                dzdx = (SampleZ(x + h, y) - SampleZ(x - h, y)) / (2 * h);
                dzdy = (SampleZ(x, y + h) - SampleZ(x, y - h)) / (2 * h);
            }
            double len = Math.Sqrt(dzdx * dzdx + dzdy * dzdy);
            if (len < 1e-9) return (0, 0, 0);
            return (-dzdx / len, -dzdy / len, len * 100.0);
        }

        /// <summary>Максимальный уклон вдоль участка (оси, кромки) с шагом выборки.</summary>
        public (double MaxPercent, double AtX, double AtY, double LengthAbove8Percent) MaxSlopeAlong(
            IReadOnlyList<(double X, double Y)> line, double sampleStepM = 2.0)
        {
            double max = 0, atX = 0, atY = 0, steepLength = 0;
            if (line.Count < 2) return (0, 0, 0, 0);
            for (int i = 1; i < line.Count; i++)
            {
                double dx = line[i].X - line[i - 1].X, dy = line[i].Y - line[i - 1].Y;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                if (segLen < 1e-6) continue;
                int steps = Math.Max(1, (int)Math.Ceiling(segLen / sampleStepM));
                for (int k = 0; k <= steps; k++)
                {
                    double t = (double)k / steps;
                    double x = line[i - 1].X + dx * t, y = line[i - 1].Y + dy * t;
                    double s = SlopePercentAt(x, y);
                    if (s > max) { max = s; atX = x; atY = y; }
                    if (k > 0 && s > 8.0) steepLength += segLen / steps;
                }
            }
            return (max, atX, atY, steepLength);
        }

        /// <summary>Горизонтали через заданные интервалы. Возвращает линии с отметками.</summary>
        public List<ContourLine> BuildContours(IEnumerable<double> intervalsM, double minLengthM = 0.75)
        {
            var result = new List<ContourLine>();
            if (_tri.Length == 0) return result;

            var levels = new SortedSet<double>();
            foreach (double interval in intervalsM)
            {
                if (interval <= 0) continue;
                double start = Math.Ceiling(MinZ / interval) * interval;
                for (double level = start; level <= MaxZ + 1e-9; level += interval)
                    levels.Add(Math.Round(level, 3));
            }

            foreach (double level in levels)
            {
                var segs = new List<((double X, double Y) A, (double X, double Y) B)>();
                for (int t = 0; t < _tri.Length; t += 3)
                {
                    int ia = _tri[t], ib = _tri[t + 1], ic = _tri[t + 2];
                    var cross = new List<(double X, double Y)>(3);
                    void Edge(int i, int j)
                    {
                        double za = _pz[i], zb = _pz[j];
                        if (Math.Abs(za - level) < 1e-9) { AddPt(cross, _px[i], _py[i]); return; }
                        if (Math.Abs(zb - level) < 1e-9) { AddPt(cross, _px[j], _py[j]); return; }
                        if ((za - level) * (zb - level) > 0) return;
                        double t2 = (level - za) / (zb - za);
                        if (t2 < -1e-9 || t2 > 1 + 1e-9) return;
                        AddPt(cross, _px[i] + (_px[j] - _px[i]) * t2, _py[i] + (_py[j] - _py[i]) * t2);
                    }
                    Edge(ia, ib); Edge(ib, ic); Edge(ic, ia);
                    if (cross.Count == 2)
                        segs.Add((cross[0], cross[1]));
                    else if (cross.Count > 2)
                    {
                        double best = -1; (double X, double Y) p1 = cross[0], p2 = cross[1];
                        for (int i = 0; i < cross.Count; i++)
                            for (int j = i + 1; j < cross.Count; j++)
                            {
                                double d = Dist2(cross[i], cross[j]);
                                if (d > best) { best = d; p1 = cross[i]; p2 = cross[j]; }
                            }
                        if (best > 1e-8) segs.Add((p1, p2));
                    }
                }
                if (segs.Count == 0) continue;
                foreach (var line in JoinSegments(segs, level))
                    if (line.LengthM >= minLengthM)
                        result.Add(line);
            }
            return result;
        }

        private static void AddPt(List<(double X, double Y)> list, double x, double y)
        {
            foreach (var p in list)
                if (Math.Abs(p.X - x) < 1e-4 && Math.Abs(p.Y - y) < 1e-4) return;
            list.Add((x, y));
        }

        private static double Dist2((double X, double Y) a, (double X, double Y) b)
            => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

        private static (long, long) Key(double x, double y)
            => ((long)Math.Round(x * 1000.0), (long)Math.Round(y * 1000.0));

        private static List<ContourLine> JoinSegments(
            List<((double X, double Y) A, (double X, double Y) B)> segs, double level)
        {
            var byPoint = new Dictionary<(long, long), List<int>>();
            for (int i = 0; i < segs.Count; i++)
            {
                foreach (var p in new[] { segs[i].A, segs[i].B })
                {
                    var key = Key(p.X, p.Y);
                    if (!byPoint.TryGetValue(key, out var list)) { list = new List<int>(); byPoint[key] = list; }
                    list.Add(i);
                }
            }

            var used = new bool[segs.Count];
            var lines = new List<ContourLine>();

            for (int start = 0; start < segs.Count; start++)
            {
                if (used[start]) continue;
                used[start] = true;

                var pts = new List<(double X, double Y)> { segs[start].A, segs[start].B };

                for (int guard = 0; guard < segs.Count; guard++)
                {
                    var end = pts[^1];
                    int next = FindNext(byPoint, used, segs, Key(end.X, end.Y));
                    if (next < 0) break;
                    used[next] = true;
                    var a = segs[next].A; var b = segs[next].B;
                    var far = Key(a.X, a.Y) == Key(end.X, end.Y) ? b : a;
                    if (Key(far.X, far.Y) == Key(pts[0].X, pts[0].Y)) { pts.Add(far); break; }
                    if (Key(far.X, far.Y) == Key(end.X, end.Y)) break;
                    pts.Add(far);
                }

                for (int guard = 0; guard < segs.Count; guard++)
                {
                    var begin = pts[0];
                    int prev = FindNext(byPoint, used, segs, Key(begin.X, begin.Y));
                    if (prev < 0) break;
                    used[prev] = true;
                    var a = segs[prev].A; var b = segs[prev].B;
                    var far = Key(a.X, a.Y) == Key(begin.X, begin.Y) ? b : a;
                    if (Key(far.X, far.Y) == Key(pts[^1].X, pts[^1].Y)) { pts.Insert(0, far); break; }
                    if (Key(far.X, far.Y) == Key(begin.X, begin.Y)) break;
                    pts.Insert(0, far);
                }

                var line = new ContourLine { Level = level };
                foreach (var p in pts)
                    if (line.Points.Count == 0 || Dist2(line.Points[^1], p) > 1e-8)
                        line.Points.Add(p);
                line.IsClosed = line.Points.Count > 3 && Dist2(line.Points[0], line.Points[^1]) < 1e-4;
                if (line.IsClosed) line.Points.RemoveAt(line.Points.Count - 1);
                lines.Add(line);
            }
            return lines;
        }

        private static int FindNext(Dictionary<(long, long), List<int>> map, bool[] used,
            List<((double X, double Y) A, (double X, double Y) B)> segs, (long, long) key)
        {
            if (!map.TryGetValue(key, out var list)) return -1;
            foreach (int idx in list)
                if (!used[idx]) return idx;
            return -1;
        }
    }

    /// <summary>Результат построения ЦММ: облако, отбраковка, TIN, сетка, отчёт.</summary>
    public sealed class TerrainBuildResult
    {
        public TerrainSurface? Surface { get; set; }
        public TerrainSettings Settings { get; set; } = new();
        public List<TerrainPoint> RawPoints { get; } = new();
        public List<TerrainPoint> AcceptedPoints { get; } = new();
        public List<TerrainPoint> InDomainPoints { get; } = new();
        public int RejectedOutliers { get; set; }
        public int RejectedFarAway { get; set; }
        public int DuplicatesRemoved { get; set; }
        public int ConflictingElevationGroups { get; set; }
        public int ThinnedOut { get; set; }
        public int EntitiesWithZ { get; set; }
        public int LabelsRead { get; set; }
        public int ElevationLabelsUsed { get; set; }
        public int LabelsRejected { get; set; }
        public List<CadTextLabel> ElevationLabels { get; } = new();
        public Dictionary<string, LayerTerrainStats> Layers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings { get; } = new();
        public double BuildSeconds { get; set; }
        public List<ContourLine> Contours { get; } = new();

        public string ReportText()
        {
            var sb = new StringBuilder();
            var s = Surface;
            sb.AppendLine("ЦММ / РЕЛЬЕФ — ОТЧЁТ (Р1)");
            sb.AppendLine(new string('=', 46));
            if (s == null)
            {
                sb.AppendLine("Поверхность не построена.");
                foreach (var w in Warnings) sb.AppendLine("  ! " + w);
                return sb.ToString();
            }

            sb.AppendLine($"Точек с отметкой собрано: {RawPoints.Count:N0} (объектов с Z: {EntitiesWithZ:N0})");
            if (LabelsRead > 0)
                sb.AppendLine($"Надписей прочитано: {LabelsRead:N0}, распознано отметок: {ElevationLabelsUsed:N0}" +
                              (LabelsRejected > 0 ? $", отброшено как несовместные: {LabelsRejected:N0}" : ""));
            sb.AppendLine($"  отбраковано выбросов:     {RejectedOutliers:N0}");
            sb.AppendLine($"  вне области съёмки:       {RejectedFarAway:N0}");
            sb.AppendLine($"  дублей по плану:          {DuplicatesRemoved:N0}");
            sb.AppendLine($"  конфликтных XY-групп:     {ConflictingElevationGroups:N0}");
            sb.AppendLine($"  прорежено для TIN:        {ThinnedOut:N0}");
            sb.AppendLine($"  принято в TIN:            {s.Points.Count:N0}");
            sb.AppendLine($"Отметки: min {s.MinZ:F2} / медиана {s.MedianZ:F2} / max {s.MaxZ:F2} м");
            sb.AppendLine($"TIN: треугольников {s.TriangleCount:N0}, площадь {s.AreaM2:N0} м² ({s.AreaM2 / 10000.0:F2} га)");
            sb.AppendLine($"DEM: шаг {s.DemStep:F2} м, узлов {s.DemNx}×{s.DemNy} = {(long)s.DemNx * s.DemNy:N0}, с данными {s.DemValidCells:N0}");
            sb.AppendLine($"Габарит: X {s.MinX:F1}…{s.MaxX:F1}, Y {s.MinY:F1}…{s.MaxY:F1}");

            if (Contours.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Горизонтали:");
                foreach (var grp in Contours.GroupBy(c => c.Level).OrderBy(g => g.Key))
                    sb.AppendLine($"  {grp.Key,7:F2} м: линий {grp.Count(),4}, длина {grp.Sum(c => c.LengthM):N0} м");
            }

            if (s.DemValidCells > 0 && s.DemZ.Length > 0)
            {
                var slopes = new List<double>();
                double maxSlope = 0;
                int stepX = Math.Max(1, s.DemNx / 120), stepY = Math.Max(1, s.DemNy / 120);
                for (int iy = 0; iy < s.DemNy; iy += stepY)
                    for (int ix = 0; ix < s.DemNx; ix += stepX)
                    {
                        if (double.IsNaN(s.DemZ[(long)iy * s.DemNx + ix])) continue;
                        double x = s.DemX0 + ix * s.DemStep, y = s.DemY0 + iy * s.DemStep;
                        double sl = s.SlopePercentAt(x, y, s.DemStep);
                        slopes.Add(sl);
                        if (sl > maxSlope) maxSlope = sl;
                    }
                if (slopes.Count > 0)
                {
                    slopes.Sort();
                    double mean = slopes.Average();
                    double p995 = slopes[Math.Min(slopes.Count - 1, (int)(slopes.Count * 0.995))];
                    double steep = slopes.Count(v => v > 8.0) * 100.0 / slopes.Count;
                    double verySteep = slopes.Count(v => v > 100.0) * 100.0 / slopes.Count;
                    var (dx, dy, flowSlope) = s.Downhill((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2);
                    sb.AppendLine();
                    sb.AppendLine("Уклоны и сток:");
                    sb.AppendLine($"  средний уклон {mean:F1} %, медианный {slopes[slopes.Count / 2]:F1} %, 99,5% {p995:F1} %");
                    sb.AppendLine($"  абсолютный максимум по TIN {maxSlope:F0} % (единичные вырожденные грани; для проверок принят 99,5%)");
                    sb.AppendLine($"  площадь круче 8 % (80‰): {steep:F1} %; круче 100 % (45°): {verySteep:F2} %");
                    sb.AppendLine($"  сток в центре: направление ({dx:F2}; {dy:F2}), уклон {flowSlope:F1} %");
                }
            }

            if (Layers.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Точки по слоям (топ-12):");
                foreach (var kv in Layers.OrderByDescending(k => k.Value.Accepted).Take(12))
                    sb.AppendLine($"  {Trim(kv.Key, 38),-38} принято {kv.Value.Accepted,7:N0} / отбраковано {kv.Value.Rejected,6:N0}, Z {kv.Value.MinZ:F1}…{kv.Value.MaxZ:F1}");
            }

            sb.AppendLine();
            sb.AppendLine($"Время построения: {BuildSeconds:F1} с");
            sb.AppendLine("Нормативная основа: СП 47.13330 (точность съёмки), ГОСТ 21.101 (оформление горизонталей).");
            if (Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Предупреждения:");
                foreach (var w in Warnings) sb.AppendLine("  ! " + w);
            }
            return sb.ToString();
        }

        private static string Trim(string s, int len) => s.Length <= len ? s : s[..(len - 1)] + "…";
    }

    public sealed class LayerTerrainStats
    {
        public int Accepted { get; set; }
        public int Rejected { get; set; }
        public double MinZ { get; set; } = double.MaxValue;
        public double MaxZ { get; set; } = double.MinValue;
    }

    /// <summary>
    /// Р1. Рельеф и ЦММ: облако точек из чертежа, робастная фильтрация выбросов,
    /// триангуляция Делоне (инкрементальная, с обходом по соседям), горизонтали,
    /// регулярная сетка, уклоны и сток, экспорт DXF/Excel.
    /// </summary>
    public static class TerrainEngine
    {
        /// <summary>Собрать точки с отметками из объектов чертежа.</summary>
        public static List<TerrainPoint> CollectPoints(
            IEnumerable<CadPolylineEntity> entities, TerrainSettings settings, out int entitiesWithZ)
        {
            var points = new List<TerrainPoint>();
            entitiesWithZ = 0;

            foreach (var ent in entities)
            {
                // Build terrain from surveyed POINT entities only. Multi-vertex automatically generated
                // polylines are deliberately excluded: they are not trusted as terrain constraints.
                if (ent == null || ent.Points.Count != 1 || ent.PointZ.Count != 1) continue;
                if (settings.ExcludeUndergroundAndRoofs && IsNotGroundSource(ent)) continue;
                bool used = false;
                int n = Math.Min(ent.Points.Count, ent.PointZ.Count);
                for (int i = 0; i < n; i++)
                {
                    double x = ent.Points[i].X, y = ent.Points[i].Y, z = ent.PointZ[i];
                    if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z)) continue;
                    if (z < settings.MinPlausibleZ || z > settings.MaxPlausibleZ) continue;
                    // Zero is a valid surveyed elevation when the importer recorded an explicit DXF Z ordinate.
                    // Keep legacy zero-filled 2D geometry excluded when no explicit-Z marker exists.
                    bool explicitZ = i < ent.PointZIsExplicit.Count && ent.PointZIsExplicit[i];
                    if (Math.Abs(z) < 1e-6 && !explicitZ) continue;
                    points.Add(new TerrainPoint(x, y, z, ent.LayerName ?? "", ent.SourceFileName ?? ""));
                    used = true;
                }
                if (used) entitiesWithZ++;
            }
            return points;
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static readonly Regex NumericLabelPattern =
            new(@"^[+-]?\d{1,4}([.,]\d{1,3})?$", RegexOptions.Compiled);

        /// <summary>
        /// Распознать отметку высоты в надписи: «125,40», «125.4 м», «+48,20».
        /// Целые числа без дробной части принимаются только на слоях отметок/рельефа,
        /// чтобы не превратить в высоты диаметры, пикеты и номера.
        /// </summary>
        private static bool TryParseElevationLabel(CadTextLabel label, TerrainSettings settings, out double z)
        {
            z = 0;
            string raw = (label.Text ?? string.Empty).Trim();
            if (raw.Length == 0 || raw.Length > 16) return false;

            string t = raw.Replace(" ", string.Empty).Replace('\u00A0', ' ').Trim();
            t = Regex.Replace(t, @"(м|m|м\.)$", string.Empty, RegexOptions.IgnoreCase).TrimEnd('.');
            if (!NumericLabelPattern.IsMatch(t)) return false;
            if (!double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return false;
            if (value < settings.MinPlausibleZ || value > settings.MaxPlausibleZ) return false;

            string layer = (label.LayerName ?? string.Empty).ToLowerInvariant();
            bool layerHint = layer.Contains("отметк") || layer.Contains("высот") || layer.Contains("рельеф") ||
                             layer.Contains("горизонт") || layer.Contains("поверхн") || layer.Contains("высотн");
            bool hasFraction = t.Contains(',') || t.Contains('.');

            if (!layerHint && !hasFraction) return false;
            // без подсказки слоя мелкие дробные числа — это размеры (0,5; 1,5; 2,25), а не отметки
            if (!layerHint && Math.Abs(value) < 3.0) return false;

            z = value;
            return true;
        }

        /// <summary>Надписи сетей, оформления и таблиц не являются отметками земли.</summary>
        private static bool IsNonGroundTextLayer(string layerName)
        {
            string l = (layerName ?? string.Empty).ToLowerInvariant();
            if (l.Contains("канализац") || l.Contains("водопровод") || l.Contains("электрокабель") ||
                l.Contains("лэп") || l.Contains("теплосет") || l.Contains("теплотрасс") ||
                l.Contains("связь") || l.Contains("газопровод") ||
                l.Contains("оформлен") || l.Contains("рамк") || l.Contains("штамп") ||
                l.Contains("таблиц") || l.Contains("ведомост") || l.Contains("подпис") ||
                l.Contains("ось") || l.Contains("коммуникац"))
                return true;
            return false;
        }

        /// <summary>Сетка объектов съёмки — для проверки текстовых отметок по ближайшей точке.</summary>
        private static Dictionary<(int, int), List<TerrainPoint>> BuildValidationGrid(List<TerrainPoint> points, double cell)
        {
            var grid = new Dictionary<(int, int), List<TerrainPoint>>();
            foreach (var p in points)
            {
                var key = ((int)Math.Floor(p.X / cell), (int)Math.Floor(p.Y / cell));
                if (!grid.TryGetValue(key, out var list)) { list = new List<TerrainPoint>(); grid[key] = list; }
                list.Add(p);
            }
            return grid;
        }

        private static bool TryNearestZ(Dictionary<(int, int), List<TerrainPoint>> grid,
            double x, double y, double maxDistance, out double z, out double distance)
        {
            z = 0;
            distance = double.MaxValue;
            if (grid.Count == 0) return false;
            const double cell = 20.0;
            int gx = (int)Math.Floor(x / cell), gy = (int)Math.Floor(y / cell);
            TerrainPoint? best = null;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (!grid.TryGetValue((gx + dx, gy + dy), out var list)) continue;
                    foreach (var p in list)
                    {
                        double d = Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));
                        if (d < distance) { distance = d; best = p; }
                    }
                }
            if (best == null || distance > maxDistance) return false;
            z = best.Z;
            return true;
        }

        /// <summary>Подземные сети, кровли, ограждения: их Z — не отметка земли.</summary>
        private static bool IsNotGroundSource(CadPolylineEntity ent)
        {
            if (ent.IsEngineeringNetwork) return true;
            string l = (ent.LayerName ?? "").ToLowerInvariant();
            string t = (ent.NetworkType ?? "").ToLowerInvariant();

            if (l.Contains("канализац") || l.Contains("водопровод") || l.Contains("электрокабель") ||
                l.Contains("лэп") || l.Contains("теплосет") || l.Contains("теплотрасс") ||
                l.Contains("связь") || l.Contains("газопровод") || l.Contains("_сеть") ||
                l.Contains("здания") || l.Contains("здание") || l.Contains("сооружени") ||
                l.Contains("ограждени") || l.Contains("кровл") || l.Contains("крыш"))
                return true;

            if (t.Contains("канализац") || t.Contains("водопровод") || t.Contains("теплов") ||
                t.Contains("электрос") || t.Contains("связи") || t.Contains("газ"))
                return true;

            return false;
        }

        /// <summary>Полный цикл: сбор → фильтр → TIN → DEM.</summary>
        public static TerrainBuildResult Build(
            IEnumerable<CadPolylineEntity> entities, TerrainSettings settings,
            IProgress<string>? progress = null, IEnumerable<CadTextLabel>? textLabels = null)
        {
            var started = DateTime.UtcNow;
            var result = new TerrainBuildResult { Settings = settings };

            progress?.Report("Сбор точек с отметками...");
            var geometryPoints = CollectPoints(entities, settings, out int withZ);
            result.RawPoints.AddRange(geometryPoints);
            result.EntitiesWithZ = withZ;

            // Надписи чертежа: отметки высоты часто заданы текстом, а не точкой с Z.
            if (textLabels != null)
            {
                var labels = textLabels.ToList();
                result.LabelsRead = labels.Count;
                var zGrid = BuildValidationGrid(geometryPoints, 20.0);
                foreach (var label in labels)
                {
                    if (!TryParseElevationLabel(label, settings, out double z)) continue;
                    if (IsNonGroundTextLayer(label.LayerName)) { result.LabelsRejected++; continue; }

                    // отметка должна согласовываться с ближайшими высотами объектов съёмки
                    if (TryNearestZ(zGrid, label.X, label.Y, 15.0, out double nearby, out _) &&
                        Math.Abs(z - nearby) > 3.0)
                    {
                        result.LabelsRejected++;
                        continue;
                    }

                    result.RawPoints.Add(new TerrainPoint(label.X, label.Y, z, label.LayerName, label.SourceFile));
                    result.ElevationLabelsUsed++;
                    if (result.ElevationLabels.Count < 200) result.ElevationLabels.Add(label);
                }
            }

            if (result.RawPoints.Count == 0)
            {
                result.Warnings.Add("В чертеже нет одиночных POINT XYZ с корректной отметкой Z. Многовершинные полилинии намеренно не включаются в TIN.");
                result.BuildSeconds = (DateTime.UtcNow - started).TotalSeconds;
                return result;
            }

            progress?.Report("Проверка совпадающих XY и фильтрация выбросов...");
            var conflictFreePoints = ExcludeConflictingCoincidentPoints(result, result.RawPoints);
            if (conflictFreePoints.Count == 0)
            {
                result.Warnings.Add("Все высотные точки попали в конфликтные группы одинаковых XY с разными Z. Проверьте исходные отметки; TIN не построен.");
                result.BuildSeconds = (DateTime.UtcNow - started).TotalSeconds;
                return result;
            }
            var filtered = FilterOutliers(result, settings, conflictFreePoints);
            result.AcceptedPoints.AddRange(filtered);
            if (result.AcceptedPoints.Count < 3)
            {
                result.Warnings.Add($"После фильтрации осталось {result.AcceptedPoints.Count} точек — TIN не строится. Ослабьте порог 3σ.");
                result.BuildSeconds = (DateTime.UtcNow - started).TotalSeconds;
                return result;
            }

            progress?.Report("Отсечение областей вне контура съёмки...");
            var domained = FilterDomain(result, result.AcceptedPoints, settings);
            result.InDomainPoints.AddRange(domained);

            progress?.Report("Слияние дублей и прореживание...");
            var tinPoints = DeduplicateAndThin(result, settings);

            progress?.Report($"Триангуляция Делоне: {tinPoints.Count:N0} точек...");
            var triangles = Delaunay.Build(tinPoints);
            if (triangles.Count == 0)
            {
                result.Warnings.Add("Триангуляция не дала ни одного треугольника: точки лежат на одной линии.");
                result.BuildSeconds = (DateTime.UtcNow - started).TotalSeconds;
                return result;
            }

            var surface = new TerrainSurface(tinPoints, triangles);
            result.Surface = surface;

            if (settings.BuildSlopeModel)
            {
                progress?.Report($"Регулярная сетка {settings.GridStepM:F1} м...");
                surface.BuildDem(settings.GridStepM);
            }

            result.BuildSeconds = (DateTime.UtcNow - started).TotalSeconds;

            if (surface.AreaM2 < 100)
                result.Warnings.Add("Площадь TIN меньше 100 м² — проверьте, что импортированы площадные объекты съёмки.");
            if (result.AcceptedPoints.Count > 200000)
                result.Warnings.Add("Очень плотное облако: для интерактивной работы рекомендуется шаг сетки 2–5 м.");
            return result;
        }

        private static List<TerrainPoint> ExcludeConflictingCoincidentPoints(TerrainBuildResult result,
            IReadOnlyList<TerrainPoint> points)
        {
            // Only truly coincident plan coordinates are a vertical conflict. Do not treat
            // nearby curb/asphalt or pavement-edge observations as the same XY location.
            const double xyTolerance = 0.001;
            const double elevationToleranceM = 0.05;
            var accepted = new List<TerrainPoint>(points.Count);
            var groups = points.GroupBy(p =>
                ((long)Math.Round(p.X / xyTolerance), (long)Math.Round(p.Y / xyTolerance)));
            foreach (var group in groups)
            {
                if (group.Count() > 1 && group.Max(p => p.Z) - group.Min(p => p.Z) > elevationToleranceM)
                {
                    result.ConflictingElevationGroups++;
                    continue;
                }
                accepted.AddRange(group);
            }

            if (result.ConflictingElevationGroups > 0)
                result.Warnings.Add($"Исключено конфликтных XY-групп: {result.ConflictingElevationGroups:N0} " +
                    $"(разброс Z более {elevationToleranceM:F2} м). Эти места требуют проверки до построения ЦММ.");
            return accepted;
        }

        private static List<TerrainPoint> FilterOutliers(TerrainBuildResult result, TerrainSettings settings,
            IReadOnlyList<TerrainPoint>? sourcePoints = null)
        {
            var pts = sourcePoints ?? result.RawPoints;
            var zs = pts.Select(p => p.Z).OrderBy(z => z).ToArray();
            double globalMedian = zs[zs.Length / 2];
            double mad = MedianAbsoluteDeviation(zs, globalMedian);
            double sigma = Math.Max(0.05, mad * 1.4826);
            double globalLimit = Math.Max(6.0, sigma * 6.0);

            double radius = Math.Max(5.0, settings.OutlierRadiusM);
            var grid = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < pts.Count; i++)
            {
                var key = ((int)Math.Floor(pts[i].X / radius), (int)Math.Floor(pts[i].Y / radius));
                if (!grid.TryGetValue(key, out var list)) { list = new List<int>(); grid[key] = list; }
                list.Add(i);
            }

            var accepted = new List<TerrainPoint>(pts.Count);
            var neighbours = new List<(double Dist2, double Z)>(64);

            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];

                if (!result.Layers.TryGetValue(p.Layer, out var layer))
                {
                    layer = new LayerTerrainStats();
                    result.Layers[p.Layer] = layer;
                }

                bool reject = false;

                if (Math.Abs(p.Z - globalMedian) > globalLimit)
                    reject = true;

                if (!reject)
                {
                    double localLimit = Math.Max(settings.OutlierMinDeviationM, sigma * settings.OutlierSigma);
                    neighbours.Clear();
                    int gx = (int)Math.Floor(p.X / radius), gy = (int)Math.Floor(p.Y / radius);
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            if (!grid.TryGetValue((gx + dx, gy + dy), out var cell)) continue;
                            foreach (int j in cell)
                            {
                                if (j == i) continue;
                                double d2 = (pts[j].X - p.X) * (pts[j].X - p.X) + (pts[j].Y - p.Y) * (pts[j].Y - p.Y);
                                if (d2 > radius * radius) continue;
                                neighbours.Add((d2, pts[j].Z));
                            }
                        }

                    if (neighbours.Count >= 3)
                    {
                        neighbours.Sort((a, b) => a.Dist2.CompareTo(b.Dist2));
                        int count = Math.Min(settings.OutlierNeighbourCount, neighbours.Count);
                        var localZ = neighbours.Take(count).Select(n => n.Z).OrderBy(z => z).ToArray();
                        double localMedian = localZ[localZ.Length / 2];
                        double localMad = MedianAbsoluteDeviation(localZ, localMedian);
                        double localSigma = Math.Max(0.10, localMad * 1.4826);
                        double allowed = Math.Max(localLimit, localSigma * settings.OutlierSigma);
                        if (Math.Abs(p.Z - localMedian) > allowed)
                            reject = true;
                    }
                }

                if (reject)
                {
                    result.RejectedOutliers++;
                    layer.Rejected++;
                    continue;
                }

                accepted.Add(p);
                layer.Accepted++;
                layer.MinZ = Math.Min(layer.MinZ, p.Z);
                layer.MaxZ = Math.Max(layer.MaxZ, p.Z);
            }

            if (result.RejectedOutliers > 0)
                result.Warnings.Add($"Отбраковано {result.RejectedOutliers:N0} выбросов по высоте (3σ / MAD, локальные соседи).");
            return accepted;
        }

        private static double MedianAbsoluteDeviation(double[] sorted, double median)
        {
            if (sorted.Length == 0) return 0;
            var dev = new double[sorted.Length];
            for (int i = 0; i < sorted.Length; i++) dev[i] = Math.Abs(sorted[i] - median);
            Array.Sort(dev);
            return dev[dev.Length / 2];
        }

        /// <summary>
        /// Оставить кластеры точек, относящиеся к объекту съёмки. Отсекает фрагменты чертежа,
        /// вынесенные в другие координаты (профили, разрезы, рамки, дубли), которые иначе
        /// растягивают габарит и превращают TIN в «простыню» через весь чертёж.
        /// </summary>
        private static List<TerrainPoint> FilterDomain(
            TerrainBuildResult result, List<TerrainPoint> pts, TerrainSettings settings)
        {
            var cell = Math.Max(25.0, settings.DomainCellM);
            var cellCounts = new Dictionary<(int, int), int>();
            var pointCell = new (int, int)[pts.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                var key = ((int)Math.Floor(pts[i].X / cell), (int)Math.Floor(pts[i].Y / cell));
                pointCell[i] = key;
                cellCounts[key] = cellCounts.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            // компоненты связности занятых ячеек (8-соседство)
            var component = new Dictionary<(int, int), int>();
            var componentSizes = new List<int>();
            foreach (var start in cellCounts.Keys)
            {
                if (component.ContainsKey(start)) continue;
                int id = componentSizes.Count;
                int total = 0;
                var stack = new Stack<(int, int)>();
                stack.Push(start);
                component[start] = id;
                while (stack.Count > 0)
                {
                    var cur = stack.Pop();
                    total += cellCounts[cur];
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            var nb = (cur.Item1 + dx, cur.Item2 + dy);
                            if (!cellCounts.ContainsKey(nb) || component.ContainsKey(nb)) continue;
                            component[nb] = id;
                            stack.Push(nb);
                        }
                }
                componentSizes.Add(total);
            }

            int biggest = componentSizes.Count > 0 ? componentSizes.Max() : 0;
            int minSize = Math.Max(20, (int)(biggest * Math.Clamp(settings.MinClusterShare, 0.001, 0.5)));
            var keepComponents = new bool[componentSizes.Count];
            for (int i = 0; i < componentSizes.Count; i++)
                keepComponents[i] = componentSizes[i] >= minSize;

            var kept = new List<TerrainPoint>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                int id = component[pointCell[i]];
                if (keepComponents[id]) kept.Add(pts[i]);
                else result.RejectedFarAway++;
            }

            if (result.RejectedFarAway > 0)
                result.Warnings.Add($"Отброшено {result.RejectedFarAway:N0} точек вне области съёмки (фрагменты чертежа в других координатах).");
            if (componentSizes.Count > 1)
                result.Warnings.Add($"Кластеров точек: {componentSizes.Count}, принято {keepComponents.Count(v => v)}.");
            return kept;
        }

        private static List<TerrainPoint> DeduplicateAndThin(TerrainBuildResult result, TerrainSettings settings)
        {
            var pts = result.InDomainPoints;
            double tol = Math.Max(0.001, settings.MergeToleranceM);
            var unique = new List<TerrainPoint>(pts.Count);
            var groups = pts.GroupBy(p =>
                ((long)Math.Round(p.X / tol), (long)Math.Round(p.Y / tol)));
            foreach (var group in groups)
            {
                var members = group.ToList();
                double minZ = members.Min(p => p.Z);
                double maxZ = members.Max(p => p.Z);
                if (maxZ - minZ > 0.05)
                {
                    // Points in the same 5 cm merge bucket but at different elevations
                    // may describe a real edge/step. Keep them as separate TIN vertices.
                    unique.AddRange(members);
                    continue;
                }

                result.DuplicatesRemoved += Math.Max(0, members.Count - 1);
                var first = members[0];
                var orderedZ = members.Select(p => p.Z).OrderBy(z => z).ToArray();
                double medianZ = orderedZ[orderedZ.Length / 2];
                unique.Add(new TerrainPoint(first.X, first.Y, medianZ, first.Layer, first.Source));
            }

            int max = Math.Max(1000, settings.MaxTinPoints);
            if (unique.Count <= max) return unique;

            // Прореживание с сохранением геометрии: сортируем пространственно (полосы + X)
            // и берём каждый k-й пункт. Для съёмки, где точки лежат вдоль горизонталей,
            // это сохраняет и линии, и площадь, в отличие от «одна точка на ячейку».
            double spanX = Math.Max(1.0, unique.Max(p => p.X) - unique.Min(p => p.X));
            double spanY = Math.Max(1.0, unique.Max(p => p.Y) - unique.Min(p => p.Y));
            double band = Math.Max(1.0, Math.Max(spanX, spanY) / 256.0);
            var ordered = unique
                .OrderBy(p => (long)Math.Floor(p.Y / band))
                .ThenBy(p => p.X)
                .ToList();

            int stride = (int)Math.Ceiling(ordered.Count / (double)max);
            var thinned = new List<TerrainPoint>(max + 601);
            for (int i = 0; i < ordered.Count; i += stride)
                thinned.Add(ordered[i]);

            // Сохраняем экстремальные отметки (вершины и понижения), иначе прореживание
            // «срезает» пик и максимальная отметка поверхности занижается.
            var kept = new HashSet<(long, long)>(thinned.Select(p => ((long)Math.Round(p.X * 100), (long)Math.Round(p.Y * 100))));
            int tail = Math.Min(300, Math.Max(1, ordered.Count / 500));
            foreach (var p in ordered.OrderBy(p => p.Z).Take(tail)
                         .Concat(ordered.OrderByDescending(p => p.Z).Take(tail)))
            {
                var key = ((long)Math.Round(p.X * 100), (long)Math.Round(p.Y * 100));
                if (kept.Add(key)) thinned.Add(p);
            }

            result.ThinnedOut = unique.Count - thinned.Count;
            return thinned;
        }

        /// <summary>Экспорт горизонталей в DXF (полилинии с высотой = отметка).</summary>
        public static void ExportContoursToDxf(string path, IReadOnlyList<ContourLine> contours, bool addLabels = true)
        {
            using var dxf = new SimpleDxfWriter("ЦММ_Горизонтали");
            int index = 0;
            int labelEvery = Math.Max(1, contours.Count / 150);
            foreach (var c in contours)
            {
                if (c.Points.Count < 2) continue;
                string layer = $"ЦММ_Горизонтали_{c.Level:0.0}".Replace(',', '_');
                dxf.PolylineAtElevation(c.Points, c.Level, c.IsClosed, layer);

                if (addLabels && index % labelEvery == 0)
                {
                    var mid = c.Points[c.Points.Count / 2];
                    dxf.Text3D(mid.X, mid.Y, c.Level, 1.5, $"{c.Level:F2}", layer);
                }
                index++;
            }
            dxf.Save(path);
        }

        /// <summary>Экспорт регулярной сетки отметок в Excel (лист «Сетка отметок»).</summary>
        public static void ExportGridToExcel(string path, TerrainSurface surface, double stepM,
            int maxRows = 250, int maxCols = 120)
        {
            double width = Math.Max(1.0, surface.MaxX - surface.MinX);
            double height = Math.Max(1.0, surface.MaxY - surface.MinY);
            double step = Math.Max(Math.Max(stepM, width / maxCols), height / maxRows);

            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Сетка отметок");
            ws.Cell(1, 1).Value = "Сетка отметок ЦММ, м (X — по горизонтали, Y — по вертикали)";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = $"Шаг {step:F2} м; габарит X {surface.MinX:F1}…{surface.MaxX:F1}, Y {surface.MinY:F1}…{surface.MaxY:F1}; отметки min {surface.MinZ:F2} / max {surface.MaxZ:F2}";
            ws.Cell(3, 1).Value = "Y \\ X";
            ws.Cell(3, 1).Style.Font.Bold = true;

            int cols = (int)Math.Floor(width / step) + 1;
            int rows = (int)Math.Floor(height / step) + 1;
            for (int ix = 0; ix < cols; ix++)
                ws.Cell(3, ix + 2).Value = Math.Round(surface.MinX + ix * step, 2);
            for (int iy = 0; iy < rows; iy++)
                ws.Cell(iy + 4, 1).Value = Math.Round(surface.MaxY - iy * step, 2);

            for (int iy = 0; iy < rows; iy++)
            {
                double y = surface.MaxY - iy * step;
                for (int ix = 0; ix < cols; ix++)
                {
                    double x = surface.MinX + ix * step;
                    double z = surface.SampleZ(x, y, out bool exact);
                    var cell = ws.Cell(iy + 4, ix + 2);
                    cell.Value = Math.Round(z, 2);
                    if (!exact) cell.Style.Font.FontColor = XLColor.Gray;
                }
            }
            ws.SheetView.FreezeRows(3);
            ws.SheetView.FreezeColumns(1);
            ws.Columns().AdjustToContents(1, 3);
            ws.Column(1).Width = 12;
            wb.SaveAs(path);
        }

        /// <summary>Карта уклонов и стока в Excel: уклон %, азимут стока, отметка.</summary>
        public static void ExportSlopeMapToExcel(string path, TerrainSurface surface, double stepM,
            int maxRows = 200, int maxCols = 120)
        {
            double width = Math.Max(1.0, surface.MaxX - surface.MinX);
            double height = Math.Max(1.0, surface.MaxY - surface.MinY);
            double step = Math.Max(Math.Max(stepM, width / maxCols), height / maxRows);

            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Уклоны и сток");
            ws.Cell(1, 1).Value = "Карта уклонов и направления стока (по ЦММ)";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = $"Шаг {step:F2} м. Уклон в %, азимут стока в градусах (0 — на север, 90 — на восток).";
            string[] headers = { "X", "Y", "Отметка, м", "Уклон, %", "Азимут стока, °" };
            for (int i = 0; i < headers.Length; i++)
            {
                var c = ws.Cell(4, i + 1);
                c.Value = headers[i];
                c.Style.Font.Bold = true;
                c.Style.Fill.BackgroundColor = XLColor.LightGray;
            }

            int row = 5;
            for (double y = surface.MinY; y <= surface.MaxY + 1e-6; y += step)
                for (double x = surface.MinX; x <= surface.MaxX + 1e-6; x += step)
                {
                    if (!surface.TrySampleZ(x, y, out double z)) continue;
                    var (dx, dy, slope) = surface.Downhill(x, y);
                    double azimuth = (Math.Atan2(dx, dy) * 180.0 / Math.PI + 360.0) % 360.0;
                    ws.Cell(row, 1).Value = Math.Round(x, 2);
                    ws.Cell(row, 2).Value = Math.Round(y, 2);
                    ws.Cell(row, 3).Value = Math.Round(z, 2);
                    ws.Cell(row, 4).Value = Math.Round(slope, 1);
                    ws.Cell(row, 5).Value = Math.Round(azimuth, 0);
                    row++;
                    if (row > 1_000_000) break;
                }
            ws.SheetView.FreezeRows(4);
            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        /// <summary>Экспорт ведомости горизонталей в Excel.</summary>
        public static void ExportContourRegister(string path, IReadOnlyList<ContourLine> contours)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Горизонтали");
            ws.Cell(1, 1).Value = "Ведомость горизонталей";
            ws.Cell(1, 1).Style.Font.Bold = true;
            string[] headers = { "№", "Отметка, м", "Длина, м", "Точек", "Замкнутая", "X начала", "Y начала" };
            for (int i = 0; i < headers.Length; i++)
            {
                var c = ws.Cell(3, i + 1);
                c.Value = headers[i];
                c.Style.Font.Bold = true;
                c.Style.Fill.BackgroundColor = XLColor.LightGray;
            }
            int row = 4, no = 1;
            foreach (var c in contours.OrderBy(x => x.Level))
            {
                ws.Cell(row, 1).Value = no++;
                ws.Cell(row, 2).Value = c.Level;
                ws.Cell(row, 3).Value = Math.Round(c.LengthM, 1);
                ws.Cell(row, 4).Value = c.Points.Count;
                ws.Cell(row, 5).Value = c.IsClosed ? "да" : "нет";
                if (c.Points.Count > 0)
                {
                    ws.Cell(row, 6).Value = Math.Round(c.Points[0].X, 2);
                    ws.Cell(row, 7).Value = Math.Round(c.Points[0].Y, 2);
                }
                row++;
            }
            ws.Cell(row + 1, 2).Value = "Итого длина, м";
            ws.Cell(row + 1, 3).Value = Math.Round(contours.Sum(c => c.LengthM), 1);
            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        /// <summary>Демонстрационный DXF для автотеста: холм, линии с Z и «скала».</summary>
        public static void WriteSampleDxf(string path)
        {
            using var dxf = new SimpleDxfWriter("15 РЕЛЬЕФ");
            var rnd = new Random(42);
            for (int i = 0; i < 700; i++)
            {
                double x = rnd.NextDouble() * 400, y = rnd.NextDouble() * 300;
                double z = 50 + 12 * Math.Exp(-((x - 200) * (x - 200) + (y - 150) * (y - 150)) / 9000.0)
                           + 0.01 * x + 0.005 * y;
                dxf.Point(x, y, z, "15 РЕЛЬЕФ");
            }
            dxf.Point(180, 140, 420, "16 СКАЛА");
            dxf.Line(0, 0, 400, 0, "15 РЕЛЬЕФ", z2: 52);
            dxf.PolylineAtElevation(new List<(double X, double Y)> { (20, 20), (380, 20), (380, 280) }, 49, false, "Горизонтали");
            dxf.Save(path);
        }
    }

    /// <summary>Инкрементальная триангуляция Делоне (Bowyer–Watson с обходом по соседям).</summary>
    internal static class Delaunay
    {
        private sealed class Tri
        {
            public int A, B, C;
            public int N0, N1, N2; // напротив A (ребро B–C), напротив B (C–A), напротив C (A–B)
            public bool Dead;
        }

        public static List<int> Build(List<TerrainPoint> points)
        {
            var result = new List<int>();
            int n = points.Count;
            if (n < 3) return result;

            var xs = points.Select(p => p.X).ToArray();
            var ys = points.Select(p => p.Y).ToArray();
            var zs = points.Select(p => p.Z).ToArray();

            double minX = xs.Min(), maxX = xs.Max(), minY = ys.Min(), maxY = ys.Max();
            double span = Math.Max(maxX - minX, maxY - minY);
            if (span < 1e-6) return result;
            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            double m = span * 32;

            var px = new List<double>(xs) { cx - 2 * m, cx + 2 * m, cx };
            var py = new List<double>(ys) { cy - m, cy - m, cy + 2 * m };
            int s0 = n, s1 = n + 1, s2 = n + 2;

            var tris = new List<Tri> { new Tri { A = s0, B = s1, C = s2, N0 = -1, N1 = -1, N2 = -1 } };

            double sortCell = Math.Max(1.0, span / 64.0);
            var order = Enumerable.Range(0, n)
                .OrderBy(i => Math.Floor(ys[i] / sortCell))
                .ThenBy(i => xs[i])
                .ToArray();

            var badMark = new int[64];
            int stamp = 0;
            int last = 0;
            var queue = new Queue<int>();

            foreach (int pi in order)
            {
                stamp++;
                if (badMark.Length < tris.Count) Array.Resize(ref badMark, Math.Max(tris.Count, badMark.Length * 2));

                int located = Locate(tris, px, py, pi, ref last);
                if (located < 0) continue;

                queue.Clear();
                queue.Enqueue(located);
                badMark[located] = stamp;
                var bad = new List<int> { located };

                while (queue.Count > 0)
                {
                    int ti = queue.Dequeue();
                    var t = tris[ti];
                    int[] nb = { t.N0, t.N1, t.N2 };
                    for (int k = 0; k < 3; k++)
                    {
                        int ni = nb[k];
                        if (ni < 0 || ni >= tris.Count) continue;
                        if (badMark[ni] == stamp) continue;
                        var u = tris[ni];
                        if (u.Dead) continue;
                        if (InCircle(px[pi], py[pi], px[u.A], py[u.A], px[u.B], py[u.B], px[u.C], py[u.C]))
                        {
                            badMark[ni] = stamp;
                            bad.Add(ni);
                            queue.Enqueue(ni);
                        }
                    }
                }

                var boundary = new List<(int U, int V, int Outside, int OldTri)>();
                void CheckEdge(int u, int v, int outside, int oldTri)
                {
                    if (outside >= 0 && outside < tris.Count && badMark[outside] == stamp) return;
                    if (outside >= 0 && outside < tris.Count && tris[outside].Dead) return;
                    boundary.Add((u, v, outside, oldTri));
                }

                foreach (int ti in bad)
                {
                    var t = tris[ti];
                    CheckEdge(t.A, t.B, t.N2, ti);
                    CheckEdge(t.B, t.C, t.N0, ti);
                    CheckEdge(t.C, t.A, t.N1, ti);
                }

                foreach (int ti in bad) tris[ti].Dead = true;

                var created = new List<(int Tri, int U, int V, int Outside, int OldTri)>();
                var edgeMap = new Dictionary<(int, int), (int Tri, int Slot)>();

                foreach (var (u, v, outside, oldTri) in boundary)
                {
                    int nt = tris.Count;
                    double area = Orient(px[u], py[u], px[v], py[v], px[pi], py[pi]);
                    var tri = new Tri { N0 = -1, N1 = -1, N2 = -1 };
                    if (area >= 0) { tri.A = u; tri.B = v; tri.C = pi; }
                    else { tri.A = v; tri.B = u; tri.C = pi; }
                    tris.Add(tri);
                    created.Add((nt, tri.A, tri.B, outside, oldTri));

                    LinkEdge(edgeMap, tris, nt, tri.A, tri.B, 2);
                    LinkEdge(edgeMap, tris, nt, tri.B, tri.C, 0);
                    LinkEdge(edgeMap, tris, nt, tri.C, tri.A, 1);
                }

                foreach (var (nt, u, v, outside, oldTri) in created)
                {
                    if (outside < 0 || outside >= tris.Count) continue;
                    var ot = tris[outside];
                    int slot = ot.N0 == oldTri ? 0 : ot.N1 == oldTri ? 1 : ot.N2 == oldTri ? 2 : -1;
                    if (slot < 0) continue;
                    SetNeighbour(ot, slot, nt);
                    int newSlot = SlotForEdge(tris[nt], u, v);
                    if (newSlot >= 0) SetNeighbour(tris[nt], newSlot, outside);
                }

                last = created.Count > 0 ? created[^1].Tri : last;
            }

            for (int i = 0; i < tris.Count; i++)
            {
                var t = tris[i];
                if (t.Dead) continue;
                if (t.A >= n || t.B >= n || t.C >= n) continue;
                result.Add(t.A); result.Add(t.B); result.Add(t.C);
            }
            return result;
        }

        private static void LinkEdge(Dictionary<(int, int), (int Tri, int Slot)> map,
            List<Tri> tris, int nt, int u, int v, int slot)
        {
            var key = u < v ? (u, v) : (v, u);
            if (map.TryGetValue(key, out var other))
            {
                SetNeighbour(tris[nt], slot, other.Tri);
                SetNeighbour(tris[other.Tri], other.Slot, nt);
                map.Remove(key);
            }
            else
            {
                map[key] = (nt, slot);
            }
        }

        private static void SetNeighbour(Tri t, int slot, int value)
        {
            if (slot == 0) t.N0 = value;
            else if (slot == 1) t.N1 = value;
            else if (slot == 2) t.N2 = value;
        }

        private static int SlotForEdge(Tri t, int u, int v)
        {
            if ((t.A == u && t.B == v) || (t.A == v && t.B == u)) return 2;
            if ((t.B == u && t.C == v) || (t.B == v && t.C == u)) return 0;
            if ((t.C == u && t.A == v) || (t.C == v && t.A == u)) return 1;
            return -1;
        }

        private static int Locate(List<Tri> tris, List<double> px, List<double> py, int p, ref int hint)
        {
            int idx = hint >= 0 && hint < tris.Count && !tris[hint].Dead ? hint : 0;
            for (int step = 0; step < 4096; step++)
            {
                var t = tris[idx];
                if (t.Dead) { idx = 0; continue; }
                double o0 = Orient(px[t.A], py[t.A], px[t.B], py[t.B], px[p], py[p]);
                double o1 = Orient(px[t.B], py[t.B], px[t.C], py[t.C], px[p], py[p]);
                double o2 = Orient(px[t.C], py[t.C], px[t.A], py[t.A], px[p], py[p]);
                if (o0 >= -1e-9 && o1 >= -1e-9 && o2 >= -1e-9) return idx;
                if (o0 < 0 && t.N2 >= 0) { idx = t.N2; continue; }
                if (o1 < 0 && t.N0 >= 0) { idx = t.N0; continue; }
                if (o2 < 0 && t.N1 >= 0) { idx = t.N1; continue; }

                for (int i = 0; i < tris.Count; i++)
                {
                    var s = tris[i];
                    if (s.Dead) continue;
                    if (Orient(px[s.A], py[s.A], px[s.B], py[s.B], px[p], py[p]) >= -1e-9 &&
                        Orient(px[s.B], py[s.B], px[s.C], py[s.C], px[p], py[p]) >= -1e-9 &&
                        Orient(px[s.C], py[s.C], px[s.A], py[s.A], px[p], py[p]) >= -1e-9)
                        return i;
                }
                return -1;
            }
            return -1;
        }

        private static double Orient(double ax, double ay, double bx, double by, double cx, double cy)
            => (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);

        private static bool InCircle(double px, double py,
            double ax, double ay, double bx, double by, double cx, double cy)
        {
            double adx = ax - px, ady = ay - py;
            double bdx = bx - px, bdy = by - py;
            double cdx = cx - px, cdy = cy - py;
            double abdet = adx * bdy - bdx * ady;
            double bcdet = bdx * cdy - cdx * bdy;
            double cadet = cdx * ady - adx * cdy;
            double alift = adx * adx + ady * ady;
            double blift = bdx * bdx + bdy * bdy;
            double clift = cdx * cdx + cdy * cdy;
            return alift * bcdet + blift * cadet + clift * abdet > 1e-9;
        }
    }
}
