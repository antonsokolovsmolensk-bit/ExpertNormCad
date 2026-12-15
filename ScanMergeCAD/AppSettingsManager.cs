using System;
using System.IO;
using System.Text.Json;

namespace FrankenPlan
{
    public class AppSettingsData
    {
        public string LastOpenDir { get; set; } = "";
        public string LastSaveDir { get; set; } = "";
        public string LanguageCode { get; set; } = "ru";
        public string LicenseKey { get; set; } = "";
    }

    public static class AppSettingsManager
    {
        private static readonly string ConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FrankenPlan");

        private static readonly string ConfigPath = Path.Combine(ConfigDir, "settings.json");

        public static AppSettingsData Current { get; private set; } = Load();

        public static AppSettingsData Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath);
                    var data = JsonSerializer.Deserialize<AppSettingsData>(json);
                    if (data != null)
                    {
                        Current = data;
                        return Current;
                    }
                }
            }
            catch { }

            Current = new AppSettingsData();
            return Current;
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                string json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigPath, json);
            }
            catch { }
        }

        public static string GetValidOpenDir()
        {
            if (!string.IsNullOrWhiteSpace(Current.LastOpenDir) && Directory.Exists(Current.LastOpenDir))
                return Current.LastOpenDir;
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        public static string GetValidSaveDir()
        {
            if (!string.IsNullOrWhiteSpace(Current.LastSaveDir) && Directory.Exists(Current.LastSaveDir))
                return Current.LastSaveDir;

            string defaultReady = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ScanMergeCAD_Ready");
            Directory.CreateDirectory(defaultReady);
            return defaultReady;
        }

        public static void RememberOpenPath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Current.LastOpenDir = dir;
                Save();
            }
        }

        public static void RememberSavePath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Current.LastSaveDir = dir;
                Save();
            }
        }
    }
}
