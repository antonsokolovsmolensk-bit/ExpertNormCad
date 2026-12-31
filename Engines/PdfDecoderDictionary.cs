using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Engines
{
    public static class PdfDecoderDictionary
    {
        private static readonly string DictPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "pdf_decoder_rules.json");

        private static Dictionary<string, string>? _rules;

        public static Dictionary<string, string> LoadRules()
        {
            if (_rules != null) return _rules;
            try
            {
                if (File.Exists(DictPath))
                {
                    string json = File.ReadAllText(DictPath, Encoding.UTF8);
                    _rules = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
                }
                else
                {
                    _rules = new Dictionary<string, string>(StringComparer.Ordinal);
                }
            }
            catch
            {
                _rules = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            return _rules;
        }

        public static void AddOrUpdateRule(string garbledFragment, string cleanReplacement)
        {
            if (string.IsNullOrWhiteSpace(garbledFragment)) return;
            var rules = LoadRules();
            rules[garbledFragment.Trim()] = (cleanReplacement ?? string.Empty).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(DictPath)!);
            File.WriteAllText(DictPath, JsonSerializer.Serialize(rules, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }

        public static string ApplyLearnedFixes(string text, out bool hadGarbledHits)
        {
            hadGarbledHits = false;
            if (string.IsNullOrEmpty(text)) return text;

            var rules = LoadRules();
            string res = text;
            foreach (var kv in rules)
            {
                if (!string.IsNullOrEmpty(kv.Key) && res.Contains(kv.Key, StringComparison.Ordinal))
                {
                    hadGarbledHits = true;
                    if (!string.IsNullOrEmpty(kv.Value))
                        res = res.Replace(kv.Key, kv.Value, StringComparison.Ordinal);
                }
            }
            return res;
        }
    }
}
