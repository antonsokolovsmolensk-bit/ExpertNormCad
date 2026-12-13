using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Минимальный ASCII DXF-писатель (формат R12): линии, полилинии, текст, окружности, точки.
    /// Достаточно для схем профиля, моста, перекладки сетей и горизонталей ЦММ — открывается в AutoCAD и Civil 3D.
    /// </summary>
    public sealed class SimpleDxfWriter : IDisposable
    {
        private readonly StringBuilder _sb = new StringBuilder();
        private readonly string _layer;

        public SimpleDxfWriter(string layerName = "0") : this(layerName, null) { }

        /// <summary>Создаёт корректную таблицу слоёв для экспорта, который заранее знает полный набор имён.</summary>
        public SimpleDxfWriter(string layerName, IEnumerable<string>? layerNames)
        {
            _layer = layerName;
            _sb.AppendLine("0\nSECTION\n2\nHEADER\n0\nENDSEC");
            if (layerNames != null)
            {
                var names = layerNames.Append(layerName).Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                _sb.AppendLine("0\nSECTION\n2\nTABLES\n0\nTABLE\n2\nLAYER");
                _sb.AppendLine($"70\n{names.Count}");
                foreach (string name in names)
                    _sb.AppendLine($"0\nLAYER\n2\n{name}\n70\n0\n62\n7\n6\nCONTINUOUS");
                _sb.AppendLine("0\nENDTAB\n0\nENDSEC");
            }
            _sb.AppendLine("0\nSECTION\n2\nENTITIES");
        }

        private static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

        private void Pairs(params (int Code, string Value)[] items)
        {
            foreach (var (code, value) in items)
                _sb.Append(code).Append('\n').Append(value).Append('\n');
        }

        public void Line(double x1, double y1, double x2, double y2, string? layer = null, double z1 = 0, double z2 = 0)
        {
            Pairs((0, "LINE"), (8, layer ?? _layer),
                  (10, F(x1)), (20, F(y1)), (30, F(z1)),
                  (11, F(x2)), (21, F(y2)), (31, F(z2)));
        }

        public void Polyline(IReadOnlyList<(double X, double Y)> pts, bool closed = false, string? layer = null)
        {
            if (pts.Count < 2) return;
            Pairs((0, "POLYLINE"), (8, layer ?? _layer), (66, "1"), (70, closed ? "1" : "0"),
                  (10, "0"), (20, "0"), (30, "0"));
            foreach (var p in pts)
                Pairs((0, "VERTEX"), (8, layer ?? _layer), (10, F(p.X)), (20, F(p.Y)), (30, "0"));
            Pairs((0, "SEQEND"), (8, layer ?? _layer));
        }

        /// <summary>Полилиния на заданной высоте (горизонталь): 2D-полилиния с elevation.</summary>
        public void PolylineAtElevation(IReadOnlyList<(double X, double Y)> pts, double z, bool closed = false, string? layer = null)
        {
            if (pts.Count < 2) return;
            Pairs((0, "POLYLINE"), (8, layer ?? _layer), (66, "1"), (70, closed ? "1" : "0"),
                  (10, "0"), (20, "0"), (30, F(z)));
            foreach (var p in pts)
                Pairs((0, "VERTEX"), (8, layer ?? _layer), (10, F(p.X)), (20, F(p.Y)), (30, F(z)));
            Pairs((0, "SEQEND"), (8, layer ?? _layer));
        }

        /// <summary>3D-полилиния с индивидуальными отметками вершин (для ЦММ и профилей).</summary>
        public void Polyline3D(IReadOnlyList<(double X, double Y, double Z)> pts, bool closed = false, string? layer = null)
        {
            if (pts.Count < 2) return;
            Pairs((0, "POLYLINE"), (8, layer ?? _layer), (66, "1"),
                  (70, ((closed ? 1 : 0) | 8).ToString(CultureInfo.InvariantCulture)),
                  (10, "0"), (20, "0"), (30, "0"));
            foreach (var p in pts)
                Pairs((0, "VERTEX"), (8, layer ?? _layer), (70, "32"),
                      (10, F(p.X)), (20, F(p.Y)), (30, F(p.Z)));
            Pairs((0, "SEQEND"), (8, layer ?? _layer));
        }

        public void Text(double x, double y, double height, string text, string? layer = null)
        {
            Pairs((0, "TEXT"), (8, layer ?? _layer),
                  (10, F(x)), (20, F(y)), (30, "0"),
                  (40, F(height)), (1, text));
        }

        public void Text3D(double x, double y, double z, double height, string text, string? layer = null, double rotationDeg = 0)
        {
            Pairs((0, "TEXT"), (8, layer ?? _layer),
                  (10, F(x)), (20, F(y)), (30, F(z)),
                  (40, F(height)), (1, text), (50, F(rotationDeg)));
        }

        public void Circle(double x, double y, double r, string? layer = null)
        {
            Pairs((0, "CIRCLE"), (8, layer ?? _layer), (10, F(x)), (20, F(y)), (30, "0"), (40, F(r)));
        }

        /// <summary>Точечный объект съёмки (POINT) с отметкой.</summary>
        public void Point(double x, double y, double z = 0, string? layer = null)
        {
            Pairs((0, "POINT"), (8, layer ?? _layer), (10, F(x)), (20, F(y)), (30, F(z)));
        }

        public void Save(string path)
        {
            _sb.AppendLine("0\nENDSEC\n0\nEOF");
            File.WriteAllText(path, _sb.ToString(), Encoding.UTF8);
        }

        public void Dispose() { }
    }
}
