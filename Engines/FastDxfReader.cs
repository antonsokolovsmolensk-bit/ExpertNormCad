using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Потоковый ASCII DXF-ридер для больших файлов (десятки–сотни МБ).
    /// Читает LINE, LWPOLYLINE (с elevation), POINT, старые POLYLINE/VERTEX;
    /// сохраняет отметку Z; не превращает точки вставки TEXT/MTEXT/INSERT в геометрию.
    /// </summary>
    public static class FastDxfReader
    {
        public static int Read(
            string path,
            UnifiedProjectModel project,
            Func<string, (string NetworkType, bool IsEngineering)> classify,
            Func<string, string> holder,
            Action<CadPolylineEntity, string>? enrich = null)
        {
            int count = 0;
            string fileName = Path.GetFileName(path);
            using var reader = new StreamReader(path, DetectEncoding(path), false, 1 << 20);

            string currentType = "";
            string currentLayer = "0";
            var vertices = new List<(double X, double Y, double Z)>();
            var textValue = new StringBuilder();
            double elevation = 0;
            bool hasElevation = false;
            double textHeight = 0;
            double textRotation = 0;
            int flags = 0;

            int pendingKind = -1;
            double pendingX = 0, pendingY = 0, pendingZ = 0;
            bool hasX = false, hasY = false, hasZ = false;

            CadPolylineEntity? openPolyline = null;
            int openPolylineIndex = -1;

            void FlushVertex()
            {
                if (hasX && hasY)
                    vertices.Add((pendingX, pendingY, hasZ ? pendingZ : double.NaN));
                hasX = hasY = hasZ = false;
                pendingKind = -1;
            }

            void AddEntity(string layer, List<(double X, double Y, double Z)> pts, bool closed, bool isPoint)
            {
                if (pts.Count == 0) return;
                if (!isPoint && pts.Count < 2) return;

                var (netType, isEng) = classify(layer);
                var poly = new CadPolylineEntity
                {
                    IsClosed = closed,
                    IsSurveyPoint = isPoint,
                    HandleId = $"DXF_{count + 1}",
                    LayerName = layer,
                    SourceFileName = fileName,
                    NetworkType = netType,
                    WorkStatus = CadLayerState.DetectStatusFromLayerName(layer),
                    IsEngineeringNetwork = isEng,
                    BalanceHolder = holder(netType)
                };
                enrich?.Invoke(poly, layer);
                foreach (var p in pts)
                {
                    poly.Points.Add((p.X, p.Y));
                    poly.PointZ.Add(double.IsFinite(p.Z) ? p.Z : 0.0);
                    poly.PointZIsExplicit.Add(double.IsFinite(p.Z));
                }
                if (closed && poly.Points.Count > 2 &&
                    (Math.Abs(poly.Points[0].X - poly.Points[^1].X) > 1e-6 ||
                     Math.Abs(poly.Points[0].Y - poly.Points[^1].Y) > 1e-6))
                {
                    poly.Points.Add(poly.Points[0]);
                    poly.PointZ.Add(poly.PointZ[0]);
                    poly.PointZIsExplicit.Add(poly.PointZIsExplicit[0]);
                }

                project.CadEntities.Add(poly);
                count++;
            }

            void FinalizeEntity()
            {
                FlushVertex();
                if (currentType.Length == 0) return;

                if (currentType == "LINE" || currentType == "LWPOLYLINE")
                {
                    for (int i = 0; i < vertices.Count; i++)
                        if (currentType == "LWPOLYLINE" && hasElevation && double.IsNaN(vertices[i].Z))
                            vertices[i] = (vertices[i].X, vertices[i].Y, elevation);
                    AddEntity(currentLayer, vertices, (flags & 1) != 0, false);
                }
                else if (currentType == "POINT")
                {
                    // Preserve missing Z separately from a real, explicitly measured Z=0.
                    AddEntity(currentLayer, vertices, false, true);
                }
                else if (currentType == "POLYLINE")
                {
                    openPolyline = null;
                    var (netType, isEng) = classify(currentLayer);
                    var poly = new CadPolylineEntity
                    {
                        IsClosed = (flags & 1) != 0,
                        HandleId = $"DXF_{count + 1}",
                        LayerName = currentLayer,
                        SourceFileName = fileName,
                        NetworkType = netType,
                        WorkStatus = CadLayerState.DetectStatusFromLayerName(currentLayer),
                        IsEngineeringNetwork = isEng,
                        BalanceHolder = holder(netType)
                    };
                    enrich?.Invoke(poly, currentLayer);
                    project.CadEntities.Add(poly);
                    openPolyline = poly;
                    openPolylineIndex = project.CadEntities.Count - 1;
                }
                else if (currentType == "VERTEX" && openPolyline != null)
                {
                    foreach (var p in vertices)
                    {
                        openPolyline.Points.Add((p.X, p.Y));
                        openPolyline.PointZ.Add(double.IsNaN(p.Z) ? 0 : p.Z);
                        openPolyline.PointZIsExplicit.Add(double.IsFinite(p.Z));
                    }
                }
                else if (currentType == "SEQEND" && openPolyline != null)
                {
                    if (openPolyline.Points.Count < 2)
                    {
                        project.CadEntities.RemoveAt(openPolylineIndex);
                    }
                    else
                    {
                        // Match LWPOLYLINE geometry semantics: materialize the closing segment
                        // while retaining IsClosed as the authoritative source flag.
                        if (openPolyline.IsClosed && openPolyline.Points.Count > 2)
                        {
                            var first = openPolyline.Points[0];
                            var last = openPolyline.Points[^1];
                            if (Math.Abs(first.X - last.X) > 1e-6 ||
                                Math.Abs(first.Y - last.Y) > 1e-6)
                            {
                                openPolyline.Points.Add(first);
                                openPolyline.PointZ.Add(openPolyline.PointZ[0]);
                                openPolyline.PointZIsExplicit.Add(openPolyline.PointZIsExplicit[0]);
                            }
                        }
                        count++;
                    }
                    openPolyline = null;
                }
                else if ((currentType == "TEXT" || currentType == "MTEXT" || currentType == "ATTRIB") &&
                         textValue.Length > 0)
                {
                    var p = vertices.Count > 0 ? vertices[0] : (X: 0.0, Y: 0.0, Z: 0.0);
                    project.TextLabels.Add(new CadTextLabel
                    {
                        Text = CleanDxfText(textValue.ToString()),
                        X = p.X,
                        Y = p.Y,
                        Z = double.IsNaN(p.Z) ? 0 : p.Z,
                        Height = textHeight,
                        RotationDeg = textRotation,
                        LayerName = currentLayer,
                        SourceFile = fileName
                    });
                }
            }

            while (true)
            {
                string? codeLine = reader.ReadLine();
                if (codeLine == null) break;
                string? valLine = reader.ReadLine();
                if (valLine == null) break;

                string code = codeLine.Trim();
                string val = valLine.Trim();

                if (code == "0")
                {
                    FinalizeEntity();
                    currentType = val.ToUpperInvariant();
                    currentLayer = "0";
                    vertices.Clear();
                    textValue.Clear();
                    textHeight = 0;
                    textRotation = 0;
                    elevation = 0;
                    hasElevation = false;
                    flags = 0;
                    hasX = hasY = hasZ = false;
                    pendingKind = -1;
                    continue;
                }

                if (code == "1" && (currentType == "TEXT" || currentType == "MTEXT" || currentType == "ATTRIB"))
                {
                    textValue.Append(val);
                    continue;
                }
                if (code == "3" && currentType == "MTEXT")
                {
                    textValue.Append(val);
                    continue;
                }
                if (code == "40" && (currentType == "TEXT" || currentType == "MTEXT" || currentType == "ATTRIB"))
                {
                    textHeight = ParseDoubleSafe(val);
                    continue;
                }
                if (code == "50" && (currentType == "TEXT" || currentType == "MTEXT" || currentType == "ATTRIB"))
                {
                    textRotation = ParseDoubleSafe(val);
                    continue;
                }

                switch (code)
                {
                    case "8":
                        if (currentType.Length > 0 && currentType != "SECTION" && currentType != "ENDSEC" &&
                            currentType != "TABLE" && currentType != "ENDTAB" && currentType != "BLOCK")
                            currentLayer = string.IsNullOrWhiteSpace(val) ? "0" : val;
                        break;

                    case "38":
                        elevation = ParseDoubleSafe(val);
                        hasElevation = true;
                        break;

                    case "70":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fl))
                            flags = fl;
                        break;

                    case "10":
                    case "11":
                    case "12":
                    case "13":
                        FlushVertex();
                        pendingKind = code[1] - '0';
                        pendingX = ParseDoubleSafe(val);
                        hasX = true;
                        break;

                    case "20":
                    case "21":
                    case "22":
                    case "23":
                        if (hasX && pendingKind == code[1] - '0')
                        {
                            pendingY = ParseDoubleSafe(val);
                            hasY = true;
                        }
                        break;

                    case "30":
                    case "31":
                    case "32":
                    case "33":
                        if (hasX && hasY && pendingKind == code[1] - '0')
                        {
                            pendingZ = ParseDoubleSafe(val);
                            hasZ = true;
                        }
                        break;
                }
            }

            FinalizeEntity();
            return count;
        }

        /// <summary>DXF может быть в UTF-8 или ANSI_1251; определяем по заголовку и валидности UTF-8.</summary>
        private static Encoding DetectEncoding(string path)
        {
            try
            {
                var head = new byte[65536];
                using var fs = File.OpenRead(path);
                int read = fs.Read(head, 0, head.Length);
                string latin = Encoding.Latin1.GetString(head, 0, read);

                bool validUtf8 = true;
                try
                {
                    new UTF8Encoding(false, true).GetString(head, 0, read);
                }
                catch (DecoderFallbackException)
                {
                    validUtf8 = false;
                }

                if (!validUtf8)
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    if (latin.Contains("ANSI_1251", StringComparison.OrdinalIgnoreCase))
                        return Encoding.GetEncoding(1251);
                    if (latin.Contains("ANSI_1252", StringComparison.OrdinalIgnoreCase))
                        return Encoding.GetEncoding(1252);
                }
            }
            catch
            {
                // при любой ошибке читаем как UTF-8
            }
            return new UTF8Encoding(false);
        }

        /// <summary>Двоичный DXF потоковым парсером не читается — нужен ACadSharp.</summary>
        public static bool IsBinaryDxf(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var head = new byte[22];
                int read = fs.Read(head, 0, head.Length);
                return Encoding.ASCII.GetString(head, 0, read).StartsWith("AutoCAD Binary DXF", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Убрать управляющие коды MTEXT/DXF, оставив читаемый текст.</summary>
        private static string CleanDxfText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            string s = raw.Replace("\\P", " ").Replace("\\~", " ").Replace("\\S", "/");
            s = s.Replace("{", string.Empty).Replace("}", string.Empty);
            s = Regex.Replace(s, @"\\[A-Za-z][^;\\{}]*;", string.Empty);
            s = Regex.Replace(s, @"\\[A-Za-z]", string.Empty);
            s = s.Replace("%%d", "°").Replace("%%D", "°").Replace("%%p", "±").Replace("%%P", "±");
            s = Regex.Replace(s, @"\s+", " ");
            return s.Trim();
        }

        private static double ParseDoubleSafe(string s)
        {
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return v;
            if (double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }
    }
}
