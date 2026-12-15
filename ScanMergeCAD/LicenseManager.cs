using Microsoft.Win32;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FrankenPlan
{
    /// <summary>
    /// ScanMergeCAD reads the exact same ExpertNormCAD license file and validates
    /// the same hardware-bound key. Activation itself remains in ExpertNormCAD.
    /// </summary>
    public static class LicenseManager
    {
        // Compatibility with the original layout engine; trial limits are disabled for the shared licensed app.
        public const int DemoMaxPages = int.MaxValue;
        private const string SharedMasterSecret = "EXPERTNORMCAD_INTERKARTO_GORYNYCH_2026";
        private static readonly string SharedLicensePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD", "license.dat");

        public static bool IsActivated => ValidateKey(GetHardwareId(), ReadSharedKey());

        public static string GetStatusBanner() =>
            IsActivated ? " [ОБЩАЯ ЛИЦЕНЗИЯ ExpertNormCAD]" : " [НЕТ ОБЩЕЙ ЛИЦЕНЗИИ — АКТИВИРУЙТЕ ExpertNormCAD]";

        public static string GetHardwareId()
        {
            try
            {
                string raw = Environment.MachineName + "|" + Environment.ProcessorCount + "|";
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\\Microsoft\\Cryptography");
                string? guid = key?.GetValue("MachineGuid")?.ToString();
                raw += !string.IsNullOrWhiteSpace(guid) ? guid : Environment.UserName;
                string hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
                return $"ENC-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
            }
            catch
            {
                return "ENC-0000-0000-0000";
            }
        }

        public static bool ValidateKey(string hwid, string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            string cleanHwid = (hwid ?? string.Empty).Trim().ToUpperInvariant();
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SharedMasterSecret));
            string hex = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(cleanHwid)));
            string expected = $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
            return string.Equals(expected, key.Trim().ToUpperInvariant(), StringComparison.Ordinal);
        }

        // Compatibility shim: never opens a second activation dialog.
        public static bool ShowActivationDialog() => IsActivated;

        private static string ReadSharedKey()
        {
            try
            {
                if (!File.Exists(SharedLicensePath)) return string.Empty;
                using var doc = JsonDocument.Parse(File.ReadAllText(SharedLicensePath, Encoding.UTF8));
                return doc.RootElement.TryGetProperty("Key", out var key) ? key.GetString() ?? string.Empty : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
