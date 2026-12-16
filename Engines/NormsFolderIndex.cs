using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Документ локальной базы нормативов.</summary>
    public sealed class NormDocument
    {
        public string FileName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// Локальная библиотека нормативов: читает файлы из папки Norms рядом с программой
    /// (txt, md, pdf) и ищет по тексту без интернета. Индекс кэшируется в JSON.
    /// </summary>
    public static class NormsFolderIndex
    {
        public static string FolderPath =>
            Path.Combine(AppContext.BaseDirectory, "Norms");

        private static readonly List<NormDocument> _docs = new();
        public static IReadOnlyList<NormDocument> Documents => _docs;
        public static string LastReport { get; private set; } = "База ещё не загружена.";

        /// <summary>Прочитать все документы из папки Norms (txt/md/pdf).</summary>
        public static int Load(out string report)
        {
            _docs.Clear();
            var errors = new List<string>();

            try
            {
                Directory.CreateDirectory(FolderPath);
            }
            catch (Exception ex)
            {
                report = "Не удалось создать папку Norms: " + ex.Message;
                LastReport = report;
                return 0;
            }

            foreach (var file in Directory.EnumerateFiles(FolderPath, "*.*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                try
                {
                    string? text = ext switch
                    {
                        ".txt" or ".md" or ".csv" => File.ReadAllText(file, Encoding.UTF8),
                        ".pdf" => ReadPdf(file),
                        _ => null
                    };

                    if (string.IsNullOrWhiteSpace(text)) continue;

                    _docs.Add(new NormDocument
                    {
                        FileName = Path.GetFileName(file),
                        Title = Path.GetFileNameWithoutExtension(file),
                        Text = text
                    });
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Загружено документов: {_docs.Count}");
            sb.AppendLine($"Папка: {FolderPath}");
            if (errors.Count > 0)
            {
                sb.AppendLine($"Ошибок чтения: {errors.Count}");
                foreach (var e in errors.Take(5)) sb.AppendLine("  • " + e);
            }
            sb.AppendLine("Поддерживаются текстовые PDF, TXT, MD и CSV. PDF-сканы без текстового слоя требуют предварительного OCR.");

            report = sb.ToString();
            LastReport = report;
            return _docs.Count;
        }

        private static string? ReadPdf(string path)
        {
            try
            {
                using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
                var sb = new StringBuilder();
                foreach (var page in pdf.GetPages())
                {
                    sb.AppendLine(page.Text);
                    if (sb.Length > 2_000_000) break;
                }
                if (string.IsNullOrWhiteSpace(sb.ToString()))
                    throw new InvalidDataException("PDF не содержит извлекаемого текстового слоя; вероятно, это скан без OCR.");
                return sb.ToString();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Не удалось извлечь текст из PDF: " + ex.Message, ex);
            }
        }

        /// <summary>Поиск по загруженным документам с подсветкой фрагмента.</summary>
        public static List<(NormDocument Doc, string Snippet, int Hits)> Search(string query, int limit = 20)
        {
            var result = new List<(NormDocument, string, int)>();
            if (_docs.Count == 0 || string.IsNullOrWhiteSpace(query)) return result;

            var words = query.ToLowerInvariant()
                .Split(new[] { ' ', ',', '.', ';', '—', '-', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length > 2).ToArray();

            if (words.Length == 0) return result;

            foreach (var doc in _docs)
            {
                string lower = doc.Text.ToLowerInvariant();
                int hits = words.Sum(w => CountOccurrences(lower, w));
                if (hits == 0) continue;

                string snippet = MakeSnippet(doc.Text, words, 220);
                result.Add((doc, snippet, hits));
            }

            return result.OrderByDescending(r => r.Item3).Take(limit).ToList();
        }

        private static int CountOccurrences(string text, string word)
        {
            int count = 0, idx = 0;
            while ((idx = text.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += word.Length;
                if (count > 500) break;
            }
            return count;
        }

        private static string MakeSnippet(string text, string[] words, int length)
        {
            int pos = -1;
            foreach (var w in words)
            {
                pos = text.IndexOf(w, StringComparison.OrdinalIgnoreCase);
                if (pos >= 0) break;
            }
            if (pos < 0) pos = 0;

            int start = Math.Max(0, pos - length / 3);
            int take = Math.Min(length, text.Length - start);
            string snippet = text.Substring(start, take).Replace("\r", " ").Replace("\n", " ");
            while (snippet.Contains("  ")) snippet = snippet.Replace("  ", " ");
            return (start > 0 ? "… " : string.Empty) + snippet.Trim() + " …";
        }
    }
}
