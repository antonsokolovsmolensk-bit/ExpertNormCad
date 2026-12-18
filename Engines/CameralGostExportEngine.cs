using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    public static class CameralGostExportEngine
    {
        public static string ExportToDxfOrDwg(
            string targetPath,
            UnifiedProjectModel project,
            (double MinX, double MinY, double MaxX, double MaxY)? boundsMsk25 = null,
            HashSet<string>? allowedLayers = null,
            bool onlyIncludedSources = true,
            bool onlyDigitizedGost = false,
            double mapScaleDenominator = 500.0)
        {
            bool wantDwg = targetPath.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase);
            string dxfPath = wantDwg ? Path.ChangeExtension(targetPath, ".dxf") : targetPath;

            var inv = CultureInfo.InvariantCulture;
            var lines = new List<string>(16384);
            double scaleK = Math.Max(0.25, mapScaleDenominator / 500.0); // коэффициент масштаба знаков (1.0 для 1:500)

            void AddPair(int code, string value)
            {
                lines.Add(code.ToString(inv));
                lines.Add(value ?? string.Empty);
            }

            // 1. HEADER (AC1015 / AutoCAD 2000: поддержка APPID и XDATA для семантического round-trip)
            AddPair(0, "SECTION");
            AddPair(2, "HEADER");
            AddPair(9, "$ACADVER");
            AddPair(1, "AC1015");
            AddPair(9, "$DWGCODEPAGE");
            AddPair(3, "ANSI_1251");
            AddPair(9, "$INSUNITS");
            AddPair(70, "6");
            AddPair(0, "ENDSEC");

            var includedFiles = new HashSet<string>(
                project.SourceFiles
                    .Where(sf => !onlyIncludedSources || sf.IsIncluded)
                    .Select(sf => sf.FilePath ?? sf.FileName ?? string.Empty)
                    .Where(s => !string.IsNullOrWhiteSpace(s)),
                StringComparer.OrdinalIgnoreCase);

            var includedNames = new HashSet<string>(
                includedFiles.Select(Path.GetFileName).Where(n => !string.IsNullOrWhiteSpace(n))!,
                StringComparer.OrdinalIgnoreCase);

            var visibleLayers = new HashSet<string>(
                project.LayerStates.Where(l => l.IsVisible).Select(l => l.LayerName),
                StringComparer.OrdinalIgnoreCase);

            var labelsToExport = project.TextLabels.Where(label =>
                label.IsVisible &&
                (visibleLayers.Count == 0 || visibleLayers.Contains(string.IsNullOrWhiteSpace(label.LayerName) ? "0" : label.LayerName)) &&
                (!onlyIncludedSources || string.IsNullOrWhiteSpace(label.SourceFile) ||
                 includedFiles.Contains(label.SourceFile) || includedNames.Contains(Path.GetFileName(label.SourceFile))))
                .ToList();

            var entitiesToExport = new List<CadPolylineEntity>();
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count == 0) continue;
            if (DigitalMapRules.IsServiceEntity(ent)) continue;

                string rawLayer = string.IsNullOrWhiteSpace(ent.LayerName) ? "0" : ent.LayerName;
                if (visibleLayers.Count > 0 && !visibleLayers.Contains(rawLayer) && !ent.IsUserEdited)
                    continue;

                if (allowedLayers != null && allowedLayers.Count > 0 && !allowedLayers.Contains(rawLayer))
                    continue;

                var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
                if (onlyDigitizedGost && !ent.IsUserEdited && obj == null)
                    continue;

                if (onlyIncludedSources && !ent.IsUserEdited)
                {
                    string src = ent.SourceFileName ?? string.Empty;
                    // Любая сущность из файла-источника экспортируется только тогда,
                    // когда сам источник отмечен пользователем как включённый.
                    // Пустой список активных источников не должен превращаться
                    // в режим «экспортировать всё».
                    if (!string.IsNullOrWhiteSpace(src) &&
                        !includedFiles.Contains(src) &&
                        !includedNames.Contains(Path.GetFileName(src)))
                        continue;
                }

                if (boundsMsk25.HasValue)
                {
                    var b = boundsMsk25.Value;
                    bool anyInside = ent.Points.Any(p => p.X >= b.MinX && p.X <= b.MaxX && p.Y >= b.MinY && p.Y <= b.MaxY);
                    if (!anyInside) continue;
                }

                entitiesToExport.Add(ent);
            }

            var layerMap = new Dictionary<CadPolylineEntity, string>();
            var layerColorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["0"] = 7 };
            var layerDashedMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var ent in entitiesToExport)
            {
                string sourceLayer = string.IsNullOrWhiteSpace(ent.LayerName) ? "0" : ent.LayerName;
                var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
                string exportLayer = ResolveDxfLayerName(ent, obj, sourceLayer);
                string cleanLyr = SanitizeDxfSymbolName(exportLayer);
                layerMap[ent] = cleanLyr;

                bool isProj = ent.WorkStatus == EngineeringWorkStatus.Projected || exportLayer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase);
                int aci = isProj ? 1 : (obj != null ? HexToNearestAcadColor(obj.HexColor) : ResolveAcadColorIndex(exportLayer));
                layerColorMap[cleanLyr] = aci;
                if (obj?.IsDashed == true) layerDashedMap[cleanLyr] = true;
            }

            var labelLayerMap = new Dictionary<CadTextLabel, string>();
            foreach (var label in labelsToExport)
            {
                string sourceLayer = string.IsNullOrWhiteSpace(label.LayerName) ? "0" : label.LayerName;
                string cleanLayer = SanitizeDxfSymbolName(sourceLayer);
                labelLayerMap[label] = cleanLayer;
                if (!layerColorMap.ContainsKey(cleanLayer)) layerColorMap[cleanLayer] = ResolveAcadColorIndex(sourceLayer);
            }

            // 2. TABLES: LTYPE (CONTINUOUS + DASHED), LAYER, STYLE
            AddPair(0, "SECTION");
            AddPair(2, "TABLES");

            AddPair(0, "TABLE");
            AddPair(2, "LTYPE");
            AddPair(70, "2");

            AddPair(0, "LTYPE");
            AddPair(2, "CONTINUOUS");
            AddPair(70, "0");
            AddPair(3, "Solid line");
            AddPair(72, "65");
            AddPair(73, "0");
            AddPair(40, "0.0");

            AddPair(0, "LTYPE");
            AddPair(2, "DASHED");
            AddPair(70, "0");
            AddPair(3, "Dashed __ __ __");
            AddPair(72, "65");
            AddPair(73, "2");
            AddPair(40, (2.2 * scaleK).ToString("F2", inv));
            AddPair(49, (1.4 * scaleK).ToString("F2", inv));
            AddPair(49, (-0.8 * scaleK).ToString("F2", inv));
            AddPair(0, "ENDTAB");

            var uniqueCleanLayers = new[] { "0" }.Concat(layerMap.Values).Concat(labelLayerMap.Values).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            AddPair(0, "TABLE");
            AddPair(2, "LAYER");
            AddPair(70, uniqueCleanLayers.Count.ToString(inv));
            foreach (var cleanLyr in uniqueCleanLayers)
            {
                int aci = layerColorMap.TryGetValue(cleanLyr, out int c) ? c : 7;
                string ltype = layerDashedMap.ContainsKey(cleanLyr) ? "DASHED" : "CONTINUOUS";
                AddPair(0, "LAYER");
                AddPair(2, cleanLyr);
                AddPair(70, "0");
                AddPair(62, aci.ToString(inv));
                AddPair(6, ltype);
            }
            AddPair(0, "ENDTAB");

            AddPair(0, "TABLE");
            AddPair(2, "STYLE");
            AddPair(70, "1");
            AddPair(0, "STYLE");
            AddPair(2, "STANDARD");
            AddPair(70, "0");
            AddPair(40, "0.0");
            AddPair(41, "1.0");
            AddPair(50, "0.0");
            AddPair(71, "0");
            AddPair(42, "1.0");
            AddPair(3, "txt");
            AddPair(4, "");
            AddPair(0, "ENDTAB");

            AddPair(0, "TABLE");
            AddPair(2, "APPID");
            AddPair(70, "1");
            AddPair(0, "APPID");
            AddPair(2, "EXPERTNORMCAD");
            AddPair(70, "0");
            AddPair(0, "ENDTAB");
            AddPair(0, "ENDSEC");
            // 3. ENTITIES: цвета (62), толщины (40/41), пунктир (6), знаки ГОСТ, засечки и заполнение полигонов
            AddPair(0, "SECTION");
            AddPair(2, "ENTITIES");

            int exportedCount = 0;
            foreach (var ent in entitiesToExport)
            {
                var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
                string rawLayer = string.IsNullOrWhiteSpace(ent.LayerName) ? "0" : ent.LayerName;
                string layer = layerMap.TryGetValue(ent, out var mapped) ? mapped : SanitizeDxfSymbolName(rawLayer);

                bool isProj = ent.WorkStatus == EngineeringWorkStatus.Projected || rawLayer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase);
                int aci = isProj ? 1 : (obj != null ? HexToNearestAcadColor(obj.HexColor) : ResolveAcadColorIndex(rawLayer));
                string ltype = obj?.IsDashed == true ? "DASHED" : "CONTINUOUS";
                double widthM = (obj != null ? Math.Max(0.05, obj.LineWidth * 0.08) : 0.06) * scaleK;

                // Подписи ГОСТ
                if (ent.Material == "99100010")
                {
                    var p = ent.Points[0];
                    if (!IsValidCoord(p.X, p.Y)) continue;
                    string txt = SanitizeDxfText((ent.BlockName ?? "").Replace("9=", ""));
                    if (string.IsNullOrWhiteSpace(txt)) txt = "Подпись";

                    double textZ = ent.PointZ.Count > 0 && double.IsFinite(ent.PointZ[0]) ? ent.PointZ[0] : 0.0;
                    EmitDxfText(AddPair, layer, aci, p.X, p.Y, 1.2 * scaleK, txt, inv, textZ);
                    exportedCount++;
                    continue;
                }

                // Точечные условные знаки ГОСТ
                if (ent.Points.Count == 1 || obj?.GeomKind == ObjGeometryKind.Point)
                {
                    var p = ent.Points[0];
                    if (ent.Points.Count >= 2)
                        p = ((ent.Points[0].X + ent.Points[1].X) * 0.5, (ent.Points[0].Y + ent.Points[1].Y) * 0.5);
                    if (!IsValidCoord(p.X, p.Y)) continue;

                    double z = (ent.PointZ.Count > 0 && double.IsFinite(ent.PointZ[0])) ? ent.PointZ[0] : 0.0;
                    bool zKnown = ent.PointZ.Count > 0 && double.IsFinite(ent.PointZ[0]) && (ent.PointZIsExplicit.Count == 0 || ent.PointZIsExplicit[0]);
                    EmitGostPointToDxf(AddPair, layer, aci, widthM, p.X, p.Y, z, obj?.Code ?? "", scaleK, inv, ent, zKnown, obj);
                    exportedCount++;
                    continue;
                }

                var validPts = new List<(double X, double Y, double Z)>(ent.Points.Count);
                var validZMask = new List<bool>(ent.Points.Count);
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var pt = ent.Points[i];
                    if (!IsValidCoord(pt.X, pt.Y)) continue;
                    bool zKnown = i < ent.PointZ.Count && double.IsFinite(ent.PointZ[i]) && (i >= ent.PointZIsExplicit.Count || ent.PointZIsExplicit[i]);
                    double z = zKnown ? ent.PointZ[i] : 0.0;
                    validPts.Add((pt.X, pt.Y, z));
                    validZMask.Add(zKnown);
                }
                if (validPts.Count < 2) continue;

                bool isClosed = (validPts.Count >= 3 &&
                                 Math.Abs(validPts[0].X - validPts[^1].X) < 1e-4 &&
                                 Math.Abs(validPts[0].Y - validPts[^1].Y) < 1e-4) ||
                                obj?.GeomKind == ObjGeometryKind.Polygon ||
                                obj?.GeomKind == ObjGeometryKind.Rect90;

                int vCount = (isClosed && validPts.Count >= 3 &&
                              Math.Abs(validPts[0].X - validPts[^1].X) < 1e-4 &&
                              Math.Abs(validPts[0].Y - validPts[^1].Y) < 1e-4)
                    ? validPts.Count - 1
                    : validPts.Count;

                if (vCount < 2) continue;

                AddPair(0, "POLYLINE");
                AddPair(5, BuildDxfHandle(ent));
                AddPair(8, layer);
                AddPair(6, ltype);
                AddPair(62, aci.ToString(inv));
                AddPair(66, "1");
                AddPair(10, "0.000");
                AddPair(20, "0.000");
                AddPair(30, "0.000");
                AddPair(40, widthM.ToString("F3", inv));
                AddPair(41, widthM.ToString("F3", inv));
                bool has3dZ = validPts.Any(p => Math.Abs(p.Z) > 0.05);
                int polyFlags = (isClosed ? 1 : 0) | (has3dZ ? 8 : 0); // 8 = 3D-полилиния AutoCAD/Civil 3D, 9 = замкнутая 3D-полилиния

                AddPair(70, polyFlags.ToString(inv));
                EmitDxfXData(AddPair, ent, string.Concat(validZMask.Take(vCount).Select(v => v ? "1" : "0")), obj);

                for (int i = 0; i < vCount; i++)
                {
                    AddPair(0, "VERTEX");
                    AddPair(8, layer);
                    AddPair(62, aci.ToString(inv));
                    AddPair(10, validPts[i].X.ToString("F3", inv));
                    AddPair(20, validPts[i].Y.ToString("F3", inv));
                    AddPair(30, validPts[i].Z.ToString("F3", inv));
                    AddPair(40, widthM.ToString("F3", inv));
                    AddPair(41, widthM.ToString("F3", inv));
                }

                AddPair(0, "SEQEND");
                AddPair(8, layer);

                // Декор вдоль линий по ГОСТ
                if (obj != null)
                {
                    EmitLineDecorationsToDxf(AddPair, layer, aci, validPts, obj.Code, scaleK, inv);

                    if (isClosed && vCount >= 3)
                        EmitAreaHatchBlocksToDxf(AddPair, layer, aci, validPts.Take(vCount).ToList(), obj.Code, scaleK, inv);
                }

                exportedCount++;
            }

            foreach (var label in labelsToExport)
            {
                if (!IsValidCoord(label.X, label.Y)) continue;
                string labelLayer = labelLayerMap[label];
                int labelColor = layerColorMap.TryGetValue(labelLayer, out int c) ? c : 7;
                double height = double.IsFinite(label.Height) && label.Height > 0 ? label.Height : 1.2 * scaleK;
                double z = double.IsFinite(label.Z) ? label.Z : 0.0;
                EmitDxfText(AddPair, labelLayer, labelColor, label.X, label.Y, height, label.Text, inv, z, label.RotationDeg);
                exportedCount++;
            }

            AddPair(0, "ENDSEC");
            AddPair(0, "EOF");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            File.WriteAllText(dxfPath, string.Join("\r\n", lines) + "\r\n", Encoding.GetEncoding(1251));

            if (wantDwg)
            {
                string? oda = FindOdaConverter();
                if (oda != null)
                {
                    string inDir = Path.GetDirectoryName(dxfPath)!;
                    string tmpIn = Path.Combine(inDir, "_oda_in");
                    Directory.CreateDirectory(tmpIn);
                    string tmpDxf = Path.Combine(tmpIn, Path.GetFileName(dxfPath));
                    File.Copy(dxfPath, tmpDxf, true);

                    var psi = new ProcessStartInfo(oda, $"\"{tmpIn}\" \"{inDir}\" ACAD2018 DWG 0 1")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    Process.Start(psi)?.WaitForExit(15000);
                    try { Directory.Delete(tmpIn, true); } catch { }

                    if (File.Exists(targetPath))
                        return $"Экспорт в AutoCAD DWG выполнен ({exportedCount} объектов): {targetPath}";
                }
                return $"Сохранено в DXF с цветами, толщинами, условными знаками и семантическими XDATA (АРГО / AutoCAD, {exportedCount} объектов): {dxfPath}";
            }

            return $"Экспорт в DXF выполнен; нормативные соответствия проверяются отдельно ({exportedCount} объектов): {dxfPath}";
        }

        private static string ResolveDxfLayerName(CadPolylineEntity entity, ObjClassifierItem? item, string sourceLayer)
        {
            string layer = !string.IsNullOrWhiteSpace(item?.DxfLayerName) ? item.DxfLayerName :
                (!string.IsNullOrWhiteSpace(item?.LayerName) ? item.LayerName : sourceLayer);
            if ((entity.WorkStatus == EngineeringWorkStatus.Projected || sourceLayer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase)) &&
                !layer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase))
                layer += "_Проект";
            return string.IsNullOrWhiteSpace(layer) ? "0" : layer;
        }

        private static string BuildDxfHandle(CadPolylineEntity entity)
        {
            var key = entity.HandleId + "|" + entity.SourceFileName + "|" + entity.Material + "|" +
                string.Join(";", entity.Points.Select(p => p.X.ToString("R", CultureInfo.InvariantCulture) + "," + p.Y.ToString("R", CultureInfo.InvariantCulture)));
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key));
            return Convert.ToHexString(hash.AsSpan(0, 6));
        }
        private static void EmitDxfXData(Action<int, string> add, CadPolylineEntity entity, string zMask, ObjClassifierItem? item)
        {
            static string Clip(string value)
            {
                value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                return value.Length > 240 ? value.Substring(0, 240) : value;
            }
            add(1001, "EXPERTNORMCAD");
            add(1000, "EN_CODE=" + Clip(entity.Material));
            add(1000, "EN_ID=" + Clip(entity.HandleId));
            add(1000, "EN_LAYER=" + Clip(entity.LayerName));
            add(1000, "EN_BLOCK=" + Clip(entity.BlockName));
            add(1000, "EN_FIELD=" + Clip(entity.FieldSemantics));
            add(1000, "EN_STATUS=" + entity.WorkStatus.ToString());
            add(1000, "EN_HOLDER=" + Clip(entity.BalanceHolder));
            add(1000, "EN_EXT_CODE=" + Clip(entity.ExternalCode));
            add(1000, "EN_CODE_SYS=" + Clip(entity.ExternalCodeSystem));
            add(1000, "EN_NORM=" + Clip(!string.IsNullOrWhiteSpace(entity.NormativeSymbolNumber) ? entity.NormativeSymbolNumber : (item?.NormativeSymbolNumber ?? "")));
            add(1000, "EN_NORM_SRC=" + Clip(!string.IsNullOrWhiteSpace(entity.NormativeSource) ? entity.NormativeSource : (item?.NormativeReference ?? "")));
            add(1000, "EN_Z_MASK=" + Clip(zMask));
        }

        private static void EmitDxfLine(Action<int, string> add, string layer, int aci, double x1, double y1, double x2, double y2, CultureInfo inv)
        {
            add(0, "LINE"); add(8, layer); add(62, aci.ToString(inv));
            add(10, x1.ToString("F3", inv)); add(20, y1.ToString("F3", inv)); add(30, "0.000");
            add(11, x2.ToString("F3", inv)); add(21, y2.ToString("F3", inv)); add(31, "0.000");
        }

        private static void EmitDxfCircle(Action<int, string> add, string layer, int aci, double cx, double cy, double r, CultureInfo inv)
        {
            add(0, "CIRCLE"); add(8, layer); add(62, aci.ToString(inv));
            add(10, cx.ToString("F3", inv)); add(20, cy.ToString("F3", inv)); add(30, "0.000");
            add(40, r.ToString("F3", inv));
        }

        private static void EmitDxfText(Action<int, string> add, string layer, int aci, double x, double y, double h, string text, CultureInfo inv, double z = 0.0, double rotationDeg = 0.0)
        {
            add(0, "TEXT"); add(8, layer); add(7, "STANDARD"); add(62, aci.ToString(inv));
            add(10, x.ToString("F3", inv)); add(20, y.ToString("F3", inv)); add(30, z.ToString("F3", inv));
            add(40, h.ToString("F3", inv)); add(1, SanitizeDxfText(text)); add(50, rotationDeg.ToString("F3", inv));
        }

        private static void EmitGostPointToDxf(Action<int, string> add, string layer, int aci, double widthM, double x, double y, double z, string code, double k, CultureInfo inv, CadPolylineEntity entity, bool zKnown, ObjClassifierItem? item)
        {
            add(0, "POINT"); add(5, BuildDxfHandle(entity)); add(8, layer); add(62, aci.ToString(inv));
            add(10, x.ToString("F3", inv)); add(20, y.ToString("F3", inv)); add(30, z.ToString("F3", inv));
            EmitDxfXData(add, entity, zKnown ? "1" : "0", item);

            if (code.StartsWith("111"))
            {
                double r = 0.85 * k;
                EmitDxfLine(add, layer, aci, x, y + r, x + r * 0.9, y - r * 0.7, inv);
                EmitDxfLine(add, layer, aci, x + r * 0.9, y - r * 0.7, x - r * 0.9, y - r * 0.7, inv);
                EmitDxfLine(add, layer, aci, x - r * 0.9, y - r * 0.7, x, y + r, inv);
                EmitDxfCircle(add, layer, aci, x, y, 0.15 * k, inv);
            }
            else if (code.StartsWith("112"))
            {
                double r = 0.65 * k;
                EmitDxfLine(add, layer, aci, x - r, y - r, x + r, y - r, inv);
                EmitDxfLine(add, layer, aci, x + r, y - r, x + r, y + r, inv);
                EmitDxfLine(add, layer, aci, x + r, y + r, x - r, y + r, inv);
                EmitDxfLine(add, layer, aci, x - r, y + r, x - r, y - r, inv);
            }
            else if (code.StartsWith("71400010"))
            {
                EmitDxfCircle(add, layer, aci, x, y, 0.55 * k, inv);
                EmitDxfCircle(add, layer, aci, x, y, 0.22 * k, inv);
            }
            else if (code.StartsWith("71400020"))
            {
                EmitDxfCircle(add, layer, aci, x, y, 0.45 * k, inv);
                EmitDxfLine(add, layer, aci, x - 0.85 * k, y, x + 0.85 * k, y, inv);
            }
            else if (code.StartsWith("91100040"))
            {
                EmitDxfCircle(add, layer, aci, x, y, 0.65 * k, inv);
                EmitDxfLine(add, layer, aci, x, y - 0.65 * k, x + 0.45 * k, y - 1.15 * k, inv);
            }

            if (Math.Abs(z) > 1e-3)
                EmitDxfText(add, layer, aci, x + 0.7 * k, y + 0.2 * k, 0.9 * k, z.ToString("0.00", inv), inv, z);
        }

        private static void EmitLineDecorationsToDxf(Action<int, string> add, string layer, int aci, List<(double X, double Y, double Z)> pts, string code, double k, CultureInfo inv)
        {
            string? netLetter = code switch
            {
                "71100010" => "В",
                "71100020" => "К",
                "71100030" => "КЛ",
                "71100040" => "Т",
                "71100050" => "Г",
                "71200010" => "Э",
                "71200020" => "СС",
                _ => null
            };

            bool isSlope = code == "31200010" || code == "31200020";
            bool isCliff = code == "31200040" || code == "31200050";
            bool isRail = code.StartsWith("811");
            bool isFence = code.StartsWith("921");
            if (netLetter == null && !isSlope && !isCliff && !isRail && !isFence) return;

            double stepM = (netLetter != null ? 16.0 : (isSlope ? 2.5 : 3.5)) * k;
            double acc = stepM * 0.5;
            int tickIdx = 0;

            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double x1 = pts[i].X, y1 = pts[i].Y, x2 = pts[i + 1].X, y2 = pts[i + 1].Y;
                double dx = x2 - x1, dy = y2 - y1;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 0.3) continue;

                double ux = dx / len, uy = dy / len;
                double nx = -uy, ny = ux;

                while (acc < len)
                {
                    double px = x1 + ux * acc, py = y1 + uy * acc;

                    if (netLetter != null)
                    {
                        EmitDxfText(add, layer, aci, px + nx * 0.4 * k, py + ny * 0.4 * k, 1.0 * k, netLetter, inv);
                    }
                    else if (isSlope)
                    {
                        double tLen = ((tickIdx % 2 == 0) ? 1.4 : 0.7) * k;
                        EmitDxfLine(add, layer, aci, px, py, px + nx * tLen, py + ny * tLen, inv);
                    }
                    else if (isCliff)
                    {
                        double half = 0.45 * k, h = 1.0 * k;
                        EmitDxfLine(add, layer, aci, px - ux * half, py - uy * half, px + nx * h, py + ny * h, inv);
                        EmitDxfLine(add, layer, aci, px + ux * half, py + uy * half, px + nx * h, py + ny * h, inv);
                    }
                    else if (isRail)
                    {
                        double half = 0.65 * k;
                        EmitDxfLine(add, layer, aci, px - nx * half, py - ny * half, px + nx * half, py + ny * half, inv);
                    }
                    else if (isFence)
                    {
                        double half = 0.45 * k;
                        EmitDxfLine(add, layer, aci, px - nx * half, py - ny * half, px + nx * half, py + ny * half, inv);
                    }

                    tickIdx++;
                    acc += stepM;
                }
                acc -= len;
            }
        }

        private static void EmitAreaHatchBlocksToDxf(Action<int, string> add, string layer, int aci, List<(double X, double Y, double Z)> poly, string code, double k, CultureInfo inv)
        {
            bool isSwamp = code.StartsWith("611");
            bool isSand = code.StartsWith("612");
            bool isForest = code.StartsWith("911");
            bool isMeadow = code.StartsWith("912");
            if (!isSwamp && !isSand && !isForest && !isMeadow) return;

            double minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X);
            double minY = poly.Min(p => p.Y), maxY = poly.Max(p => p.Y);
            if (maxX - minX < 2.0 || maxY - minY < 2.0 || maxX - minX > 2000 || maxY - minY > 2000) return;

            double stepX = (isSwamp ? 5.0 : (isSand ? 3.5 : 6.0)) * k;
            double stepY = (isSwamp ? 3.0 : (isSand ? 3.5 : 5.5)) * k;
            int row = 0, placed = 0;

            for (double y = minY + stepY * 0.5; y < maxY - stepY * 0.3 && placed < 1500; y += stepY)
            {
                double offX = (row % 2 == 1) ? stepX * 0.5 : 0.0;
                for (double x = minX + stepX * 0.5 + offX; x < maxX - stepX * 0.3 && placed < 1500; x += stepX)
                {
                    if (!IsPointInPolygon(x, y, poly)) continue;
                    placed++;

                    if (isSwamp)
                    {
                        EmitDxfLine(add, layer, aci, x - 1.1 * k, y, x + 1.1 * k, y, inv);
                        if (code == "61100010")
                            EmitDxfLine(add, layer, aci, x - 0.8 * k, y - 0.45 * k, x + 0.8 * k, y - 0.45 * k, inv);
                    }
                    else if (code == "91100010")
                    {
                        EmitDxfCircle(add, layer, aci, x, y, 0.65 * k, inv);
                        EmitDxfLine(add, layer, aci, x, y - 0.65 * k, x, y - 1.15 * k, inv);
                    }
                    else if (code == "91100020")
                    {
                        EmitDxfCircle(add, layer, aci, x, y, 0.42 * k, inv);
                    }
                    else if (code == "91200010")
                    {
                        EmitDxfLine(add, layer, aci, x - 0.3 * k, y - 0.45 * k, x - 0.3 * k, y + 0.45 * k, inv);
                        EmitDxfLine(add, layer, aci, x + 0.3 * k, y - 0.45 * k, x + 0.3 * k, y + 0.45 * k, inv);
                    }
                    else
                    {
                        EmitDxfCircle(add, layer, aci, x, y, 0.25 * k, inv);
                    }
                }
                row++;
            }
        }

        private static bool IsPointInPolygon(double x, double y, List<(double X, double Y, double Z)> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if (((poly[i].Y > y) != (poly[j].Y > y)) &&
                    (x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                    inside = !inside;
            }
            return inside;
        }

        private static int HexToNearestAcadColor(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return 7;
            string h = hex.Trim().TrimStart('#');
            if (h.Length == 8) h = h[2..];
            if (h.Length != 6) return 7;

            if (!int.TryParse(h[..2], NumberStyles.HexNumber, null, out int r) ||
                !int.TryParse(h[2..4], NumberStyles.HexNumber, null, out int g) ||
                !int.TryParse(h[4..6], NumberStyles.HexNumber, null, out int b))
                return 7;

            (int Aci, int R, int G, int B)[] palette =
            {
                (1, 255, 0, 0),
                (2, 255, 255, 0),
                (3, 0, 220, 0),
                (4, 0, 220, 220),
                (5, 30, 120, 255),
                (6, 220, 0, 220),
                (30, 255, 140, 0),
                (32, 180, 110, 50),
                (14, 190, 40, 70),
                (8, 140, 140, 140),
                (7, 240, 240, 240)
            };

            int bestAci = 7, bestDist = int.MaxValue;
            foreach (var p in palette)
            {
                int d = (r - p.R) * (r - p.R) + (g - p.G) * (g - p.G) + (b - p.B) * (b - p.B);
                if (d < bestDist) { bestDist = d; bestAci = p.Aci; }
            }
            return bestAci;
        }

        /// <summary>
        /// Объединяет семантику объекта: BlockName (кроме маркера автосшивки AUTO_VISION) и FieldSemantics.
        /// </summary>
        private static string CombineEntitySemantics(CadPolylineEntity ent)
        {
            string blockSem = string.Equals(ent.BlockName, "AUTO_VISION", StringComparison.Ordinal)
                ? string.Empty
                : (ent.BlockName ?? string.Empty);

            return string.Join(";", new[] { blockSem, ent.FieldSemantics }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        private static bool IsValidCoord(double x, double y)
            => double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) < 1e12 && Math.Abs(y) < 1e12;

        private static string SanitizeDxfSymbolName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Layer_0";

            string cleaned = Regex.Replace(name.Trim(), @"[<>/\\"":;?*|=\[\]\s]+", "").Trim();
            if (string.IsNullOrWhiteSpace(cleaned)) return "Layer_0";
            return cleaned.Length > 64 ? cleaned[..64] : cleaned;
        }
        private static string SanitizeDxfText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Replace("\r", " ").Replace("\n", " ").Trim();
        }
        public static string ExportToMapInfoMifMid(string mifPath, UnifiedProjectModel project)
        {
            string midPath = Path.ChangeExtension(mifPath, ".mid");
            var inv = CultureInfo.InvariantCulture;
            var mif = new StringBuilder();
            var mid = new StringBuilder();

            mif.AppendLine("Version 300\r\nCharset \"WindowsCyrillic\"\r\nDelimiter \";\"\r\nCoordSys NonEarth Units \"m\"\r\nColumns 5");
            mif.AppendLine("  CODE_OBJ Char(16)\r\n  NAME_GOST Char(80)\r\n  LAYER_GOST Char(64)\r\n  STATUS Char(20)\r\n  SEMANTICS Char(160)\r\nData");

            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count == 0) continue;
            if (DigitalMapRules.IsServiceEntity(ent)) continue;
                var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
                string status = ent.WorkStatus == EngineeringWorkStatus.Projected ? "Проект" : "Сущ";

                mid.AppendLine($"{ent.Material};{obj?.Name ?? ent.LayerName};{ent.LayerName};{status};{CombineEntitySemantics(ent)}");

                if (ent.Points.Count == 1 || obj?.GeomKind == ObjGeometryKind.Point)
                {
                    mif.AppendLine($"Point {ent.Points[0].X.ToString("F3", inv)} {ent.Points[0].Y.ToString("F3", inv)}");
                }
                else
                {
                    bool isArea = (ent.Points.Count >= 3 && ent.Points[0] == ent.Points[^1]) ||
                                  obj?.GeomKind == ObjGeometryKind.Polygon || obj?.GeomKind == ObjGeometryKind.Rect90;
                    if (isArea)
                    {
                        mif.AppendLine($"Region 1\r\n  {ent.Points.Count}");
                        foreach (var p in ent.Points) mif.AppendLine($"{p.X.ToString("F3", inv)} {p.Y.ToString("F3", inv)}");
                    }
                    else
                    {
                        mif.AppendLine($"Pline {ent.Points.Count}");
                        foreach (var p in ent.Points) mif.AppendLine($"{p.X.ToString("F3", inv)} {p.Y.ToString("F3", inv)}");
                    }
                }
            }

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var win1251 = Encoding.GetEncoding(1251);
            File.WriteAllText(mifPath, mif.ToString(), win1251);
            File.WriteAllText(midPath, mid.ToString(), win1251);
            return $"Экспорт в MapInfo MIF/MID выполнен: {mifPath}";
        }
        private static int ResolveAcadColorIndex(string layer)
        {
            string s = layer ?? string.Empty;
            if (s.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase)) return 1; // Красный
            if (s.Contains("Дефект", StringComparison.OrdinalIgnoreCase) || s.Contains("Обрыв", StringComparison.OrdinalIgnoreCase) || s.Contains("ЛЭП", StringComparison.OrdinalIgnoreCase) || s.Contains("Кабель", StringComparison.OrdinalIgnoreCase)) return 1; // Красный
            if (s.Contains("Газ", StringComparison.OrdinalIgnoreCase) || s.Contains("Песк", StringComparison.OrdinalIgnoreCase) || s.Contains("Грунт", StringComparison.OrdinalIgnoreCase)) return 2; // Жёлтый
            if (s.Contains("Растительн", StringComparison.OrdinalIgnoreCase) || s.Contains("Болот", StringComparison.OrdinalIgnoreCase) || s.Contains("Лес", StringComparison.OrdinalIgnoreCase) || s.Contains("Луг", StringComparison.OrdinalIgnoreCase) || s.Contains("Связь", StringComparison.OrdinalIgnoreCase)) return 3; // Зелёный
            if (s.Contains("Водопровод", StringComparison.OrdinalIgnoreCase) || s.Contains("К2", StringComparison.OrdinalIgnoreCase)) return 4; // Голубой (Cyan)
            if (s.Contains("Гидрограф", StringComparison.OrdinalIgnoreCase) || s.Contains("Река", StringComparison.OrdinalIgnoreCase) || s.Contains("Ручей", StringComparison.OrdinalIgnoreCase)) return 5; // Синий
            if (s.Contains("Границ", StringComparison.OrdinalIgnoreCase) || s.Contains("Огражд", StringComparison.OrdinalIgnoreCase)) return 6; // Пурпурный (Magenta)
            if (s.Contains("Тепло", StringComparison.OrdinalIgnoreCase) || s.Contains("Рельеф", StringComparison.OrdinalIgnoreCase) || s.Contains("Горизонтал", StringComparison.OrdinalIgnoreCase)) return 30; // Оранжевый
            if (s.Contains("Дорог", StringComparison.OrdinalIgnoreCase) || s.Contains("Мост", StringComparison.OrdinalIgnoreCase) || s.Contains("Труб", StringComparison.OrdinalIgnoreCase)) return 32; // Коричневый
            if (s.Contains("Строен", StringComparison.OrdinalIgnoreCase) || s.Contains("Здан", StringComparison.OrdinalIgnoreCase)) return 14; // Бордовый
            return 7;
        }
        private static string? FindOdaConverter()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string odaRoot = Path.Combine(pf, "ODA");
            if (!Directory.Exists(odaRoot)) return null;
            return Directory.GetFiles(odaRoot, "ODAFileConverter.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
    }
}
