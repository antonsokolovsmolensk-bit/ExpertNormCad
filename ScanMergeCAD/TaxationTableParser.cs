using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FrankenPlan
{
    public enum TaxationPlantType
    {
        Tree = 0,       // Дерево -> Чёрный
        Bush = 1,       // Куст / кустарник -> Синий
        RedBook = 2     // Краснокнижное -> Красный
    }

    public class TaxationRecord
    {
        public TaxationPlantType Type { get; set; } = TaxationPlantType.Tree;
        public string Species { get; set; } = ""; // Порода (Дуб монгольский, Ясень маньчжурский, Калопанакс и т.д.)
    }

    public static class TaxationTableParser
    {
        public static SKColor GetColor(TaxationPlantType type) => type switch
        {
            TaxationPlantType.Bush => new SKColor(20, 65, 210),     // Синий
            TaxationPlantType.RedBook => new SKColor(210, 25, 25),  // Красный
            _ => SKColors.Black                                     // Чёрный (дерево)
        };

        public static Dictionary<int, TaxationRecord> LoadFromFile(string filePath)
        {
            var result = new Dictionary<int, TaxationRecord>();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return result;

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            var allSheets = ext == ".xlsx"
                ? ReadAllXlsxSheets(filePath)
                : new List<List<List<string>>> { ReadTextRows(filePath) };

            foreach (var rows in allSheets)
            {
                int colSchemeNum = 1; // По умолчанию столбец B ("№ по схеме" / "№ насаждения")
                int colSpecies = 2;   // По умолчанию столбец C ("Наименование вида")
                int colTreeQty = 3;   // По умолчанию столбец D ("дерево")
                int colBushQty = 4;   // По умолчанию столбец E ("куст")

                // Ищем шапку таблицы в первых 10 строках листа
                for (int r = 0; r < Math.Min(10, rows.Count); r++)
                {
                    var hdr = rows.ElementAt(r);
                    for (int c = 0; c < hdr.Count; c++)
                    {
                        string h = (hdr.ElementAt(c) ?? "").Trim().ToLowerInvariant();
                        if (h.Contains("схем") || h.Contains("насажден")) colSchemeNum = c;
                        else if (h.Contains("наимен") || h.Contains("пород") || h.Contains("вид")) colSpecies = c;
                        else if (h == "дерево" || h.Contains("дерев")) colTreeQty = c;
                        else if (h == "куст" || h.Contains("кустарн")) colBushQty = c;
                    }
                }

                foreach (var row in rows)
                {
                    if (row.Count == 0) continue;

                    // Извлекаем номер по схеме / номер насаждения
                    string numCell = colSchemeNum < row.Count ? row.ElementAt(colSchemeNum) : "";
                    if (string.IsNullOrWhiteSpace(numCell) && row.Count > 0)
                        numCell = row.ElementAt(0);

                    numCell = (numCell ?? "").Trim();
                    int startNum = -1, endNum = -1;

                    var rangeMatch = Regex.Match(numCell, @"^№?\s*(\d{1,6})\s*[-–—]\s*(\d{1,6})$");
                    if (rangeMatch.Success &&
                        int.TryParse(rangeMatch.Groups.Values.ElementAt(1).Value, out int sN) &&
                        int.TryParse(rangeMatch.Groups.Values.ElementAt(2).Value, out int eN) &&
                        eN >= sN && (eN - sN) <= 500)
                    {
                        startNum = sN;
                        endNum = eN;
                    }
                    else
                    {
                        var singleMatch = Regex.Match(numCell, @"^№?\s*(\d{1,6})$");
                        if (singleMatch.Success && int.TryParse(singleMatch.Groups.Values.ElementAt(1).Value, out int oneN))
                            startNum = endNum = oneN;
                    }

                    if (startNum < 0) continue;

                    string species = colSpecies < row.Count ? (row.ElementAt(colSpecies) ?? "").Trim().ToLowerInvariant() : "";
                    if (species.Contains("наимен") || species.Contains("пород") || species == "итого") continue;

                    string bushQtyStr = colBushQty < row.Count ? (row.ElementAt(colBushQty) ?? "").Trim() : "";
                    string joinedLower = string.Join(" ", row).ToLowerInvariant();

                    TaxationPlantType type = TaxationPlantType.Tree;
                    if (joinedLower.Contains("красн") || joinedLower.Contains("кр.книга") || joinedLower.Contains("кр. книга") ||
                        joinedLower.Contains("кк ") || joinedLower.Contains("ккрф") || joinedLower.Contains("ккпк") ||
                        joinedLower.Contains("редк") || joinedLower.Contains("охраняем") || joinedLower.Contains("калопанакс"))
                    {
                        type = TaxationPlantType.RedBook;
                    }
                    else if (!string.IsNullOrEmpty(bushQtyStr) && bushQtyStr != "0" && bushQtyStr != "-")
                    {
                        type = TaxationPlantType.Bush;
                    }
                    else if (joinedLower.Contains("куст") || joinedLower.Contains("кустарн") || joinedLower.Contains("леспедец"))
                    {
                        type = TaxationPlantType.Bush;
                    }

                    var rec = new TaxationRecord { Type = type, Species = species };
                    for (int n = startNum; n <= endNum; n++)
                        result[n] = rec;
                }
            }

            return result;
        }

        private static List<List<string>> ReadTextRows(string path)
        {
            var rows = new List<List<string>>();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string[] lines;
            try
            {
                lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Any(l => l.Contains('\uFFFD')))
                    lines = File.ReadAllLines(path, Encoding.GetEncoding(1251));
            }
            catch
            {
                lines = File.ReadAllLines(path);
            }

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                char sep = line.Contains(';') ? ';' : (line.Contains('\t') ? '\t' : ',');
                rows.Add(line.Split(sep).Select(s => s.Trim().Trim('"')).ToList());
            }
            return rows;
        }

        private static int ColumnLettersToIndex(string cellRef)
        {
            int col = 0;
            foreach (char ch in cellRef)
            {
                if (char.IsLetter(ch))
                    col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
                else
                    break;
            }
            return Math.Max(0, col - 1);
        }

        private static List<List<List<string>>> ReadAllXlsxSheets(string path)
        {
            var sheets = new List<List<List<string>>>();
            using var zip = ZipFile.OpenRead(path);

            var sharedStrings = new List<string>();
            var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (ssEntry != null)
            {
                using var s = ssEntry.Open();
                var doc = XDocument.Load(s);
                foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
                {
                    string txt = string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
                    sharedStrings.Add(txt);
                }
            }

            var sheetEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml"))
                .OrderBy(e => e.FullName)
                .ToList();

            foreach (var sheetEntry in sheetEntries)
            {
                var rows = new List<List<string>>();
                using var sheetStream = sheetEntry.Open();
                var sheetDoc = XDocument.Load(sheetStream);
                foreach (var rowEl in sheetDoc.Descendants().Where(e => e.Name.LocalName == "row"))
                {
                    var cells = new List<string>();
                    foreach (var cEl in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
                    {
                        string? rAttr = cEl.Attribute("r")?.Value;
                        if (!string.IsNullOrEmpty(rAttr))
                        {
                            int targetCol = ColumnLettersToIndex(rAttr);
                            while (cells.Count < targetCol) cells.Add("");
                        }

                        string? typeAttr = cEl.Attribute("t")?.Value;
                        var vEl = cEl.Elements().FirstOrDefault(e => e.Name.LocalName == "v");
                        var isEl = cEl.Elements().FirstOrDefault(e => e.Name.LocalName == "is");

                        string val = "";
                        if (typeAttr == "s" && vEl != null && int.TryParse(vEl.Value, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                            val = sharedStrings.ElementAt(idx);
                        else if (typeAttr == "inlineStr" && isEl != null)
                            val = string.Concat(isEl.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
                        else if (vEl != null)
                            val = vEl.Value;

                        cells.Add(val);
                    }
                    if (cells.Count > 0) rows.Add(cells);
                }
                if (rows.Count > 0) sheets.Add(rows);
            }
            return sheets;
        }
    }
}