using System;
using System.IO;
using System.Text;
using System.Text.Json;
using ExpertNormCAD.Shared;

namespace FrankenPlan
{
    /// <summary>
    /// Общая лицензия ExpertNormCAD: один HWID, один ключ, три календарных месяца от даты выпуска.
    /// </summary>
    public static class LicenseManager
    {
        // Совместимость с layout engine; демо-ограничения для общей лицензии отключены.
        public const int DemoMaxPages = int.MaxValue;
        private static readonly string SharedLicensePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD", "license.dat");

        public static bool IsLicenseSystemProvisioned => LicenseTokenValidator.IsPublicKeyAvailable;
        public static bool IsActivated => ValidateKey(GetHardwareId(), ReadSharedKey());

        public static string GetStatusBanner() =>
            IsActivated ? " [ОБЩАЯ ЛИЦЕНЗИЯ ExpertNormCAD]" : " [НЕТ ОБЩЕЙ ЛИЦЕНЗИИ — АКТИВИРУЙТЕ ExpertNormCAD]";

        public static string GetHardwareId() => LicenseTokenValidator.GetHardwareId();

        public static bool ValidateKey(string hwid, string? key) =>
            LicenseTokenValidator.ValidateKey(hwid, key);

        // Совместимость со старым кодом: отдельное окно активации не открывается.
        public static bool ShowActivationDialog() => IsActivated;

        private static string ReadSharedKey()
        {
            try
            {
                if (!File.Exists(SharedLicensePath)) return string.Empty;
                using var doc = JsonDocument.Parse(File.ReadAllText(SharedLicensePath, Encoding.UTF8));
                return doc.RootElement.TryGetProperty("Token", out var key) ? key.GetString() ?? string.Empty : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
