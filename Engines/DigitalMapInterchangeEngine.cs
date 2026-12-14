using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Единый обменный слой ExpertNormCAD для MapInfo MIF/MID.
    /// Внутренний код ExpertNormCAD хранится отдельно от нормативного кода/обозначения.
    /// Координаты не преобразуются: система координат переносится как метаданные.
    /// </summary>
    public static class DigitalMapInterchangeEngine
    {
        private sealed class Feature
        {
            public string Kind = "";
            public List<List<(double X, double Y)>> Rings = new();
            public double X, Y, X2, Y2;
            public string Text = "";
        }

        public static string ExportMapInfo(string targetPath, UnifiedProjectModel project)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string mifPath = Path.ChangeExtension(targetPath, ".mif");
            string midPath = Path.ChangeExtension(targetPath, ".mid");
            string zPath = Path.ChangeExtension(targetPath, ".z.csv");
            var inv = CultureInfo.InvariantCulture;
            var visibleLayers = new HashSet<string>(project.LayerStates.Where(l => l.IsVisible).Select(l => l.LayerName), StringComparer.OrdinalIgnoreCase);
            var includedFiles = new HashSet<string>(project.SourceFiles.Where(sf => sf.IsIncluded)
                .Select(sf => sf.FilePath ?? sf.FileName ?? string.Empty).Where(v => !string.IsNullOrWhiteSpace(v)), StringComparer.OrdinalIgnoreCase);
            var includedNames = new HashSet<string>(includedFiles.Select(Path.GetFileName).Where(v => !string.IsNullOrWhiteSpace(v))!, StringComparer.OrdinalIgnoreCase);
            bool SourceIncluded(string? source) => includedFiles.Count == 0 || string.IsNullOrWhiteSpace(source) ||
                includedFiles.Contains(source) || includedNames.Contains(Path.GetFileName(source));
            int invalidGeometrySkipped = project.CadEntities.Count(e => e.IsVisible && e.Points.Count > 0 && e.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)));
            var entities = project.CadEntities.Where(e => e.IsVisible && e.Points.Count > 0 && e.Points.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y)) &&
                (visibleLayers.Count == 0 || visibleLayers.Contains(e.LayerName) || e.IsUserEdited) &&
                (SourceIncluded(e.SourceFileName) || e.IsUserEdited)).ToList();
            var labels = project.TextLabels.Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text) &&
                (visibleLayers.Count == 0 || visibleLayers.Contains(t.LayerName)) && SourceIncluded(t.SourceFile)).ToList();

            using var mif = new StreamWriter(mifPath, false, Encoding.GetEncoding(1251));
            using var mid = new StreamWriter(midPath, false, Encoding.GetEncoding(1251));
            using var zWriter = new StreamWriter(zPath, false, new UTF8Encoding(true));
            zWriter.WriteLine("EN_ID,VERTEX_INDEX,Z,IS_EXPLICIT");
            mif.WriteLine("Version 300");
            mif.WriteLine("Charset \"WindowsCyrillic\"");
            mif.WriteLine("Delimiter \",\"");
            mif.WriteLine("CoordSys " + (string.IsNullOrWhiteSpace(project.MapInfoCoordSys)
                ? "NonEarth Units \"m\"" : project.MapInfoCoordSys.Trim()));
            mif.WriteLine("Columns 21");
            mif.WriteLine("  EN_ID Char(64)");
            mif.WriteLine("  EN_CODE Char(32)");
            mif.WriteLine("  EN_NAME Char(254)");
            mif.WriteLine("  EN_LAYER Char(254)");
            mif.WriteLine("  EN_BLOCK Char(254)");
            mif.WriteLine("  EN_FIELD Char(254)");
            mif.WriteLine("  EN_STATUS Char(24)");
            mif.WriteLine("  EN_HOLDER Char(254)");
            mif.WriteLine("  EN_ZS Char(254)");
            mif.WriteLine("  EN_DIAM Float");
            mif.WriteLine("  EN_SLOPE Float");
            mif.WriteLine("  EN_DEPTH Float");
            mif.WriteLine("  EN_SOURCE Char(254)");
            mif.WriteLine("  EN_NORM Char(254)");
            mif.WriteLine("  EN_EXT_CODE Char(64)");
            mif.WriteLine("  EN_CODE_SYS Char(128)");
            mif.WriteLine("  EN_NORM_SRC Char(254)");
            mif.WriteLine("  EN_VDATUM Char(128)");
            mif.WriteLine("  EN_SOURCE_LAYER Char(254)");
            mif.WriteLine("  EN_TEXT_H Float");
            mif.WriteLine("  EN_TEXT_ROT Float");
            mif.WriteLine("Data");

            int count = 0;
            foreach (var e in entities)
            {
                var obj = FindCatalogItem(e.Material);
                string id = string.IsNullOrWhiteSpace(e.HandleId) ? "ENC_" + count.ToString(inv) : e.HandleId;
                string name = obj?.Name ?? e.NetworkType ?? "Объект без классификации";
                int zCount = IsPointGeometry(e) ? 1 : e.Points.Count;
                for (int zi = 0; zi < zCount; zi++)
                {
                    bool zKnown = zi < e.PointZ.Count && double.IsFinite(e.PointZ[zi]) &&
                        (zi >= e.PointZIsExplicit.Count || e.PointZIsExplicit[zi]);
                    string zValue = zKnown ? F(e.PointZ[zi]) : "";
                    zWriter.WriteLine(CsvField(id) + "," + zi.ToString(inv) + "," + zValue + "," + (zKnown ? "1" : "0"));
                }
                string sourceLayer = string.IsNullOrWhiteSpace(e.OriginalLayerName) ? e.LayerName : e.OriginalLayerName;
                string mapInfoLayer = !string.IsNullOrWhiteSpace(obj?.MapInfoLayerName) ? obj.MapInfoLayerName :
                    (!string.IsNullOrWhiteSpace(obj?.LayerName) ? obj.LayerName : e.LayerName);
                if ((e.WorkStatus == EngineeringWorkStatus.Projected || sourceLayer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase)) &&
                    !mapInfoLayer.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase)) mapInfoLayer += "_Проект";
                bool isPoint = e.Points.Count == 1 || obj?.GeomKind == ObjGeometryKind.Point;
                bool closed = e.Points.Count >= 3 &&
                    Math.Abs(e.Points[0].X - e.Points[^1].X) < 0.001 &&
                    Math.Abs(e.Points[0].Y - e.Points[^1].Y) < 0.001;
                if (isPoint)
                {
                    var p = e.Points[0];
                    if (e.Points.Count >= 2) p = ((e.Points[0].X + e.Points[1].X) * 0.5, (e.Points[0].Y + e.Points[1].Y) * 0.5);
                    mif.WriteLine($"Point {F(p.X)} {F(p.Y)}");
                    mif.WriteLine("  Symbol (35, 0, 10)");
                }
                else if (closed || obj?.GeomKind is ObjGeometryKind.Polygon or ObjGeometryKind.Rect90)
                {
                    var pts = e.Points.ToList();
                    if (pts.Count > 2 && (Math.Abs(pts[0].X - pts[^1].X) > 0.001 || Math.Abs(pts[0].Y - pts[^1].Y) > 0.001))
                        pts.Add(pts[0]);
                    mif.WriteLine("Region 1");
                    mif.WriteLine("  " + pts.Count.ToString(inv));
                    foreach (var p in pts) mif.WriteLine($"  {F(p.X)} {F(p.Y)}");
                    mif.WriteLine("  Pen (1, 2, 0)");
                    mif.WriteLine("  Brush (2, 0, 16777215)");
                }
                else if (e.Points.Count == 2)
                {
                    mif.WriteLine($"Line {F(e.Points[0].X)} {F(e.Points[0].Y)} {F(e.Points[1].X)} {F(e.Points[1].Y)}");
                    mif.WriteLine("  Pen (1, 2, 0)");
                }
                else
                {
                    mif.WriteLine($"Pline {e.Points.Count}");
                    foreach (var p in e.Points) mif.WriteLine($"  {F(p.X)} {F(p.Y)}");
                    mif.WriteLine("  Pen (1, 2, 0)");
                }

                string zs = isPoint
                    ? (e.PointZ.Count > 0 && double.IsFinite(e.PointZ[0]) ? F(e.PointZ[0]) : "")
                    : string.Join(";", Enumerable.Range(0, e.Points.Count)
                        .Select(i => i < e.PointZ.Count && double.IsFinite(e.PointZ[i]) ? F(e.PointZ[i]) : ""));
                if (zs.Length > 240) zs = ""; // полная Z-последовательность хранится в отдельном sidecar CSV
                string normSymbol = !string.IsNullOrWhiteSpace(e.NormativeSymbolNumber) ? e.NormativeSymbolNumber : (obj?.NormativeSymbolNumber ?? "");
                string normSource = !string.IsNullOrWhiteSpace(e.NormativeSource) ? e.NormativeSource : (obj?.NormativeReference ?? "");
                WriteMid(mid, id, e.Material, name, mapInfoLayer, e.BlockName, e.FieldSemantics,
                    e.WorkStatus.ToString(), e.BalanceHolder, zs, F(e.DiameterMm), F(e.SlopePermille),
                    F(e.InvertDepthM), e.SourceFileName, normSymbol, e.ExternalCode,
                    e.ExternalCodeSystem, normSource, project.VerticalCoordinateSystem, sourceLayer, "", "");
                count++;
            }

            foreach (var t in labels)
            {
                mif.WriteLine($"Text \"{MifEscape(t.Text)}\" {F(t.X)} {F(t.Y)} {F(t.X)} {F(t.Y)}");
                mif.WriteLine("  Font (\"Arial\", 0, 10, 0)");
                mif.WriteLine("  Angle " + F(t.RotationDeg));
                WriteMid(mid, "TXT_" + count.ToString(inv), "99100010", "Подпись", t.LayerName,
                    t.Text, "", "Existing", "", F(t.Z), "", "", "", t.SourceFile, "", "", "", "", project.VerticalCoordinateSystem, t.LayerName, F(t.Height), F(t.RotationDeg));
                count++;
            }

            zWriter.Flush();
            string metadataPath = Path.ChangeExtension(mifPath, ".metadata.xml");
            WriteMetadataXml(metadataPath, project, count, ValidateExchange(project), zPath);
            return $"MapInfo MIF/MID экспортирован: {count} объектов; пропущено объектов с некорректными XY: {invalidGeometrySkipped}. Файлы: {mifPath}, {midPath}, {zPath} и {metadataPath}. " +
                   (string.IsNullOrWhiteSpace(project.MapInfoCoordSys)
                       ? "Внимание: система координат не задана — записаны плоские координаты в метрах (NonEarth); геопривязка не подтверждена."
                       : "Система координат сохранена без преобразования.");
        }

        public static int ImportMapInfo(string mifPath, UnifiedProjectModel project)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string[] lines = File.ReadAllLines(mifPath, Encoding.GetEncoding(1251));
            string midPath = Path.ChangeExtension(mifPath, ".mid");
            var columns = new List<string>();
            string coordSys = "";
            int dataLine = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("CoordSys", StringComparison.OrdinalIgnoreCase)) coordSys = line.Substring(8).Trim();
                if (line.StartsWith("Columns", StringComparison.OrdinalIgnoreCase))
                {
                    int n = 0;
                    int.TryParse(line.Substring(7).Trim(), out n);
                    for (int c = 0; c < n && i + 1 < lines.Length; c++)
                    {
                        string def = lines[++i].Trim();
                        var m = Regex.Match(def, @"^([A-Za-z_][A-Za-z0-9_]*)");
                        columns.Add(m.Success ? m.Groups[1].Value : "FIELD" + c);
                    }
                }
                if (line.Equals("Data", StringComparison.OrdinalIgnoreCase)) { dataLine = i + 1; break; }
            }
            if (dataLine < 0) throw new InvalidDataException("В MIF не найден раздел Data.");

            int startEntityIndex = project.CadEntities.Count;
            var features = new List<Feature>();
            for (int i = dataLine; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (line.StartsWith("Point ", StringComparison.OrdinalIgnoreCase))
                {
                    var n = Numbers(line);
                    if (n.Count >= 2) features.Add(new Feature { Kind = "Point", X = n[0], Y = n[1] });
                }
                else if (line.StartsWith("Line ", StringComparison.OrdinalIgnoreCase))
                {
                    var n = Numbers(line);
                    if (n.Count >= 4) features.Add(new Feature { Kind = "Line", Rings = { new() { (n[0], n[1]), (n[2], n[3]) } } });
                }
                else if (line.StartsWith("Pline", StringComparison.OrdinalIgnoreCase))
                {
                    int count = ReadTrailingInt(line);
                    if (line.Contains("Multiple", StringComparison.OrdinalIgnoreCase))
                    {
                        int parts = count;
                        var multi = new Feature { Kind = "Pline" };
                        for (int p = 0; p < parts && i + 1 < lines.Length; p++)
                        {
                            int vertices = ReadCountLine(lines, ref i);
                            var ring = ReadPoints(lines, ref i, vertices);
                            if (ring.Count >= 2) multi.Rings.Add(ring);
                        }
                        if (multi.Rings.Count > 0) features.Add(multi);
                    }
                    else
                    {
                        var ring = ReadPoints(lines, ref i, count);
                        if (ring.Count >= 2) { var f = new Feature { Kind = "Pline" }; f.Rings.Add(ring); features.Add(f); }
                    }
                }
                else if (line.StartsWith("Region ", StringComparison.OrdinalIgnoreCase))
                {
                    int rings = ReadTrailingInt(line);
                    var f = new Feature { Kind = "Region" };
                    for (int r = 0; r < rings && i + 1 < lines.Length; r++)
                    {
                        int vertices = ReadCountLine(lines, ref i);
                        var ring = ReadPoints(lines, ref i, vertices);
                        if (ring.Count >= 3) f.Rings.Add(ring);
                    }
                    if (f.Rings.Count > 0) features.Add(f);
                }
                else if (line.StartsWith("Text ", StringComparison.OrdinalIgnoreCase))
                {
                    var m = Regex.Match(line, "^Text\\s+\"(?<t>(?:[^\"\\\\]|\\\\.)*)\"\\s+(?<x>-?[0-9.Ee+]+)\\s+(?<y>-?[0-9.Ee+]+)");
                    if (m.Success && double.TryParse(m.Groups["x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                        double.TryParse(m.Groups["y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                        features.Add(new Feature { Kind = "Text", Text = m.Groups["t"].Value.Replace("\\\"", "\""), X = x, Y = y });
                }
            }

            var rows = File.Exists(midPath) ? File.ReadAllLines(midPath, Encoding.GetEncoding(1251)) : Array.Empty<string>();
            int added = 0;
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                var values = i < rows.Length ? ParseCsv(rows[i]) : new List<string>();
                string Get(string name)
                {
                    int ix = columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
                    return ix >= 0 && ix < values.Count ? values[ix] : "";
                }
                if (f.Kind == "Text")
                {
                    double.TryParse(Get("EN_ZS"), NumberStyles.Float, CultureInfo.InvariantCulture, out double textZ);
                    double.TryParse(Get("EN_TEXT_H"), NumberStyles.Float, CultureInfo.InvariantCulture, out double textHeight);
                    double.TryParse(Get("EN_TEXT_ROT"), NumberStyles.Float, CultureInfo.InvariantCulture, out double textRotation);
                    project.TextLabels.Add(new CadTextLabel
                    {
                        Text = string.IsNullOrWhiteSpace(Get("EN_BLOCK")) ? f.Text : Get("EN_BLOCK"),
                        X = f.X, Y = f.Y, Z = textZ, Height = textHeight, RotationDeg = textRotation,
                        LayerName = Get("EN_LAYER"), SourceFile = Path.GetFileName(mifPath)
                    });
                    added++;
                    continue;
                }

                var e = new CadPolylineEntity
                {
                    HandleId = string.IsNullOrWhiteSpace(Get("EN_ID")) ? "MIF_" + (i + 1).ToString(CultureInfo.InvariantCulture) : Get("EN_ID"),
                    Material = Get("EN_CODE"),
                    ExternalCode = FirstValue(Get("EN_EXT_CODE"), Get("CODE"), Get("KOD"), Get("OBJECT_CODE")),
                    ExternalCodeSystem = FirstValue(Get("EN_CODE_SYS"), "MapInfo"),
                    NormativeSymbolNumber = FirstValue(Get("EN_NORM"), Get("SYMBOL_NO")),
                    NormativeSource = FirstValue(Get("EN_NORM_SRC"), Get("NORMATIVE")),
                    LayerName = string.IsNullOrWhiteSpace(Get("EN_LAYER")) ? Path.GetFileNameWithoutExtension(mifPath) : Get("EN_LAYER"),
                    OriginalLayerName = Get("EN_SOURCE_LAYER"),
                    BlockName = Get("EN_BLOCK"),
                    FieldSemantics = Get("EN_FIELD"),
                    BalanceHolder = string.IsNullOrWhiteSpace(Get("EN_HOLDER")) ? "Не определён" : Get("EN_HOLDER"),
                    SourceFileName = Path.GetFileName(mifPath)
                };
                if (Enum.TryParse(Get("EN_STATUS"), true, out EngineeringWorkStatus status)) e.WorkStatus = status;
                if (double.TryParse(Get("EN_DIAM"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) e.DiameterMm = d;
                if (double.TryParse(Get("EN_SLOPE"), NumberStyles.Float, CultureInfo.InvariantCulture, out double sl)) e.SlopePermille = sl;
                if (double.TryParse(Get("EN_DEPTH"), NumberStyles.Float, CultureInfo.InvariantCulture, out double dep)) e.InvertDepthM = dep;
                if (string.IsNullOrWhiteSpace(e.Material))
                {
                    var mapped = CameralClassifierEngineV2.FindByExternalCode(e.ExternalCode, e.ExternalCodeSystem);
                    if (mapped != null) e.Material = mapped.Code;
                }

                if (f.Kind == "Point") e.Points.Add((f.X, f.Y));
                else if (f.Rings.Count > 0)
                {
                    foreach (var p in f.Rings[0]) e.Points.Add(p);
                    if (f.Kind == "Region" && f.Rings.Count > 1)
                        e.FieldSemantics = (e.FieldSemantics + ";MIF_INNER_RINGS=" + (f.Rings.Count - 1)).Trim(';');
                }
                foreach (var z in Get("EN_ZS").Split(';'))
                {
                    if (double.TryParse(z, NumberStyles.Float, CultureInfo.InvariantCulture, out double zv))
                    { e.PointZ.Add(zv); e.PointZIsExplicit.Add(true); }
                    else { e.PointZ.Add(double.NaN); e.PointZIsExplicit.Add(false); }
                }
                while (e.PointZ.Count < e.Points.Count) { e.PointZ.Add(double.NaN); e.PointZIsExplicit.Add(false); }
                project.CadEntities.Add(e);
                added++;
                if (f.Kind == "Pline" && f.Rings.Count > 1)
                {
                    for (int partIndex = 1; partIndex < f.Rings.Count; partIndex++)
                    {
                        var part = new CadPolylineEntity
                        {
                            HandleId = e.HandleId + "_P" + (partIndex + 1).ToString(CultureInfo.InvariantCulture),
                            Material = e.Material,
                            ExternalCode = e.ExternalCode,
                            ExternalCodeSystem = e.ExternalCodeSystem,
                            NormativeSymbolNumber = e.NormativeSymbolNumber,
                            NormativeSource = e.NormativeSource,
                            LayerName = e.LayerName,
                            OriginalLayerName = e.OriginalLayerName,
                            BlockName = e.BlockName,
                            FieldSemantics = (e.FieldSemantics + ";MIF_MULTIPART_PART=" + (partIndex + 1)).Trim(';'),
                            BalanceHolder = e.BalanceHolder,
                            WorkStatus = e.WorkStatus,
                            SourceFileName = e.SourceFileName,
                            DiameterMm = e.DiameterMm,
                            SlopePermille = e.SlopePermille,
                            InvertDepthM = e.InvertDepthM,
                            NetworkType = e.NetworkType,
                            IsEngineeringNetwork = e.IsEngineeringNetwork
                        };
                        foreach (var point in f.Rings[partIndex]) part.Points.Add(point);
                        for (int zi = 0; zi < part.Points.Count; zi++)
                        {
                            part.PointZ.Add(double.NaN);
                            part.PointZIsExplicit.Add(false);
                        }
                        project.CadEntities.Add(part);
                        added++;
                    }
                }
            }

            ImportElevationSidecar(mifPath, project, startEntityIndex);
            if (!string.IsNullOrWhiteSpace(coordSys)) project.MapInfoCoordSys = coordSys;
            if (columns.Contains("EN_VDATUM", StringComparer.OrdinalIgnoreCase) && rows.Length > 0)
            {
                var first = ParseCsv(rows[0]);
                int vd = columns.FindIndex(c => c.Equals("EN_VDATUM", StringComparison.OrdinalIgnoreCase));
                if (vd >= 0 && vd < first.Count && !string.IsNullOrWhiteSpace(first[vd])) project.VerticalCoordinateSystem = first[vd];
            }
            int unmatchedExternal = project.CadEntities.Skip(startEntityIndex)
                .Count(e => !string.IsNullOrWhiteSpace(e.ExternalCode) && string.IsNullOrWhiteSpace(e.Material));
            if (unmatchedExternal > 0)
            {
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Warning,
                    Category = IssueCategory.NormativesAndText,
                    Location = Path.GetFileName(mifPath),
                    NormativeReference = "Таблица явного сопоставления внешних кодов MapInfo с каталогом ExpertNormCAD",
                    ProblemDescription = $"Не сопоставлено внешних кодов MapInfo: {unmatchedExternal}. Исходные коды сохранены; автоматическая переклассификация по сходству названий не выполнялась.",
                    ProposedImprovement = "Добавить точное соответствие кода и системы кодирования после проверки классификатора источника."
                });
            }
            if (string.IsNullOrWhiteSpace(coordSys))
            {
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Warning,
                    Category = IssueCategory.NormativesAndText,
                    Location = Path.GetFileName(mifPath),
                    ProblemDescription = "В импортированном MIF не указана система координат. Числовые координаты сохранены без преобразования.",
                    ProposedImprovement = "Уточнить систему координат по исходному проекту/метаданным."
                });
            }
            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = mifPath, FileName = Path.GetFileName(mifPath), FormatType = "MapInfo MIF/MID",
                DetectedDiscipline = "ГИС MapInfo",
                Summary = $"Загружено объектов: {added}; внешних кодов без сопоставления: {unmatchedExternal}. Система координат: " +
                    (string.IsNullOrWhiteSpace(coordSys) ? "не указана" : coordSys) +
                    (rows.Length < features.Count ? $". В MID отсутствуют строки для {features.Count - rows.Length} объектов." : "")
            });
            return added;
        }

        public static List<string> ValidateExchange(UnifiedProjectModel project)
        {
            var issues = new List<string>();
            if (string.IsNullOrWhiteSpace(project.MapInfoCoordSys))
                issues.Add("Не задана система координат/проекция. Обмен сохранит числовые координаты, но геопривязка MapInfo не подтверждена.");
            int unknown = 0, unverifiedNormative = 0, invalid = 0, missingZ = 0;
            foreach (var e in project.CadEntities.Where(x => x.IsVisible))
            {
                if (e.Points.Count == 0 || e.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) invalid++;
                var item = FindCatalogItem(e.Material);
                if (string.IsNullOrWhiteSpace(e.Material) || item == null) unknown++;
                else if (!string.Equals(item.NormativeStatus, "Verified", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(item.NormativeSymbolNumber)) unverifiedNormative++;
                if (e.PointZ.Count < e.Points.Count || e.PointZ.Take(e.Points.Count).Any(z => !double.IsFinite(z))) missingZ++;
            }
            if (invalid > 0) issues.Add($"Объекты с пустой/некорректной метрикой: {invalid}.");
            if (unknown > 0) issues.Add($"Объекты без сопоставления внутреннему каталогу: {unknown}. Их исходные коды и семантика сохраняются без автоматической переклассификации.");
            if (unverifiedNormative > 0) issues.Add($"Объекты с внутренним кодом, но без подтверждённого нормативного номера/источника: {unverifiedNormative}. Графическое оформление нельзя считать официально подтверждённым.");
            if (missingZ > 0) issues.Add($"Объекты с отсутствующими высотами: {missingZ}. Отсутствующие Z нельзя трактовать как отметку 0.00.");
            return issues;
        }

        private static bool IsPointGeometry(CadPolylineEntity entity)
        {
            var item = FindCatalogItem(entity.Material);
            return entity.Points.Count == 1 || item?.GeomKind == ObjGeometryKind.Point;
        }

        private static string CsvField(string value)
            => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";

        private static void ImportElevationSidecar(string mifPath, UnifiedProjectModel project, int startEntityIndex)
        {
            string path = Path.ChangeExtension(mifPath, ".z.csv");
            if (!File.Exists(path)) return;
            var zValues = new Dictionary<(string Id, int Index), (double Z, bool Explicit)>();
            foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
            {
                var fields = ParseCsv(line);
                if (fields.Count < 4 || !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                    continue;
                double z = double.NaN;
                bool known = fields[3] == "1" && double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out z);
                zValues[(fields[0], index)] = (known ? z : double.NaN, known);
            }
            foreach (var entity in project.CadEntities.Skip(startEntityIndex))
            {
                for (int i = 0; i < entity.Points.Count; i++)
                {
                    if (zValues.TryGetValue((entity.HandleId, i), out var value))
                    {
                        while (entity.PointZ.Count <= i) entity.PointZ.Add(double.NaN);
                        while (entity.PointZIsExplicit.Count <= i) entity.PointZIsExplicit.Add(false);
                        entity.PointZ[i] = value.Z;
                        entity.PointZIsExplicit[i] = value.Explicit;
                    }
                }
            }
        }

        private static void WriteMetadataXml(string path, UnifiedProjectModel project, int objectCount, List<string> warnings, string zSidecarPath)
        {
            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", "yes"),
                new XElement("ExpertNormCADDigitalProduct", new XAttribute("schemaVersion", "1.0"),
                    new XElement("Product",
                        new XElement("Name", project.ProjectName),
                        new XElement("ScaleDenominator", project.MapScaleDenominator),
                        new XElement("ContourIntervalMeters", F(project.ContourIntervalMeters)),
                        new XElement("HorizontalCoordinateSystem", project.MapInfoCoordSys),
                        new XElement("VerticalCoordinateSystem", project.VerticalCoordinateSystem),
                        new XElement("SurveyDate", project.SurveyDate),
                        new XElement("SurveyMethod", project.SurveyMethod),
                        new XElement("SurveyOrganization", project.SurveyOrganization),
                        new XElement("ObjectCount", objectCount),
                        new XElement("ElevationSidecar", Path.GetFileName(zSidecarPath))),
                    new XElement("NormativeBasis",
                        new XElement("Reference", "СП 317.1325800.2017, пункты 5.3.3.5–5.3.3.6 (цифровой инженерно-топографический план и топологические связи)"),
                        new XElement("Reference", "ГОСТ Р 52440-2005 (цифровые модели местности)"),
                        new XElement("Reference", "Каталог условных топографических знаков для масштабов 1:5000, 1:2000, 1:1000 и 1:500; конкретное соответствие знаков проверяется отдельно")),
                    new XElement("Sources", project.SourceFiles.Select(src =>
                        new XElement("Source", new XAttribute("name", src.FileName), new XAttribute("format", src.FormatType),
                            new XAttribute("included", src.IsIncluded), src.Summary))),
                    new XElement("ClassifierMappings", project.CadEntities.Select(e => e.Material).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).Select(code => FindCatalogItem(code)).Where(item => item != null).Select(item =>
                        new XElement("ObjectClass", new XAttribute("internalCode", item!.Code), new XAttribute("normativeStatus", item.NormativeStatus),
                            new XElement("Name", item.Name), new XElement("NormativeSymbolNumber", item.NormativeSymbolNumber),
                            new XElement("NormativeReference", item.NormativeReference), new XElement("CatalogOrigin", item.CatalogOrigin)))),
                    new XElement("QualityCheck", warnings.Select(w => new XElement("Warning", w)))));
            doc.Save(path);
        }

        private static string FirstValue(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

        private static ObjClassifierItem? FindCatalogItem(string code)
            => string.IsNullOrWhiteSpace(code) ? null : CameralClassifierEngineV2.FindByCode(code);

        private static string F(double v) => double.IsFinite(v) ? v.ToString("0.########", CultureInfo.InvariantCulture) : "";

        private static void WriteMid(StreamWriter w, params string[] fields)
            => w.WriteLine(string.Join(",", fields.Select((v, i) => i is 9 or 10 or 11 or 19 or 20
                ? (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? F(n) : "")
                : "\"" + (v ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\"", "\"\"") + "\"")));

        private static string MifEscape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");

        private static List<double> Numbers(string line)
            => Regex.Matches(line, @"[-+]?(?:\d+\.?\d*|\.\d+)(?:[Ee][-+]?\d+)?")
                .Select(m => double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN)
                .Where(double.IsFinite).ToList();

        private static int ReadTrailingInt(string line)
        {
            var m = Regex.Match(line, @"(\d+)\s*$");
            return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? Math.Clamp(n, 0, 1000000) : 0;
        }

        private static int ReadCountLine(string[] lines, ref int i)
        {
            while (i + 1 < lines.Length)
            {
                string s = lines[++i].Trim();
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return Math.Clamp(n, 0, 1000000);
            }
            return 0;
        }

        private static List<(double X, double Y)> ReadPoints(string[] lines, ref int i, int count)
        {
            var result = new List<(double X, double Y)>();
            for (int k = 0; k < count && i + 1 < lines.Length; k++)
            {
                var n = Numbers(lines[++i]);
                if (n.Count >= 2) result.Add((n[0], n[1]));
            }
            return result;
        }

        private static List<string> ParseCsv(string line)
        {
            var result = new List<string>();
            var b = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"') { b.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (c == ',' && !quoted) { result.Add(b.ToString()); b.Clear(); }
                else b.Append(c);
            }
            result.Add(b.ToString());
            return result;
        }
    }
}
