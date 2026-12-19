using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Loss-preserving reader for header-based CSV/TSV/DAT/TXT field exports.
/// It deliberately does not assign engineering meaning, units or coordinate systems to columns.
/// </summary>
public static class FieldDelimitedTableParser
{
    public static FieldDelimitedTableResult Parse(string? text)
    {
        var result = new FieldDelimitedTableResult();
        if (string.IsNullOrWhiteSpace(text))
        {
            result.Errors.Add("Файл пуст.");
            return result;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            result.Errors.Add("Не найдена строка заголовка.");
            return result;
        }

        char delimiter = DetectDelimiter(lines[0]);
        var headers = ParseLine(lines[0], delimiter);
        if (headers.Count == 0 || headers.All(string.IsNullOrWhiteSpace))
        {
            result.Errors.Add("Не удалось прочитать заголовок таблицы.");
            return result;
        }

        headers[0] = headers[0].TrimStart('\uFEFF').Trim();
        result.Delimiter = delimiter;
        result.Columns.AddRange(headers);
        var uniqueNames = MakeUniqueColumnNames(headers);

        for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
        {
            var values = ParseLine(lines[lineIndex], delimiter);
            if (values.All(string.IsNullOrWhiteSpace))
                continue;

            var row = new FieldDelimitedTableRow { SourceLineNumber = lineIndex + 1 };
            row.Values.AddRange(values);
            for (int i = 0; i < uniqueNames.Count; i++)
                row.Fields[uniqueNames[i]] = i < values.Count ? values[i] : string.Empty;
            if (values.Count < headers.Count)
                row.MissingValueCount = headers.Count - values.Count;
            if (values.Count > headers.Count)
                row.ExtraValues.AddRange(values.Skip(headers.Count));
            result.Rows.Add(row);
        }

        if (result.Rows.Count == 0)
            result.Warnings.Add("Заголовок найден, но строки данных отсутствуют.");
        if (result.Columns.Any(string.IsNullOrWhiteSpace))
            result.Warnings.Add("В заголовке есть пустые имена столбцов; они доступны по индексу в Columns/Values.");

        return result;
    }

    private static List<string> MakeUniqueColumnNames(IReadOnlyList<string> headers)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(headers.Count);
        foreach (string raw in headers)
        {
            string name = string.IsNullOrWhiteSpace(raw) ? "(без имени)" : raw.Trim();
            counts.TryGetValue(name, out int count);
            count++;
            counts[name] = count;
            names.Add(count == 1 ? name : name + "#" + count);
        }
        return names;
    }

    private static char DetectDelimiter(string header)
    {
        char[] candidates = { '\t', ',', ';', '|' };
        var best = candidates.Select(c => (Delimiter: c, Count: CountOutsideQuotes(header, c)))
            .OrderByDescending(x => x.Count).First();
        return best.Count > 0 ? best.Delimiter : ',';
    }

    private static int CountOutsideQuotes(string line, char delimiter)
    {
        bool quoted = false;
        int count = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] != '"') continue;
            if (quoted && i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
            quoted = !quoted;
        }
        // Count delimiters separately so quoted delimiters remain part of a field.
        quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
                quoted = !quoted;
            }
            else if (!quoted && line[i] == delimiter) count++;
        }
        return count;
    }

    private static List<string> ParseLine(string line, char delimiter)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else quoted = !quoted;
            }
            else if (ch == delimiter && !quoted)
            {
                values.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(ch);
        }
        values.Add(current.ToString().Trim());
        return values;
    }
}

public sealed class FieldDelimitedTableResult
{
    public char Delimiter { get; set; } = ',';
    public List<string> Columns { get; } = new();
    public List<FieldDelimitedTableRow> Rows { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}

public sealed class FieldDelimitedTableRow
{
    public int SourceLineNumber { get; set; }
    public List<string> Values { get; } = new();
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ExtraValues { get; } = new();
    public int MissingValueCount { get; set; }
}
