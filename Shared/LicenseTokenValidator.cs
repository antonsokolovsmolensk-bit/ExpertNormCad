using Microsoft.Win32;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Shared
{
    /// <summary>
    /// Единственный контракт лицензии для ExpertNormCAD и ScanMergeCAD.
    /// Ключ содержит дату выпуска и дату окончания (ровно три календарных месяца).
    /// </summary>
    public static class LicenseTokenValidator
    {
        private const string SigningSecret = "EXPERTNORMCAD_INTERKARTO_GORYNYCH_2026";
        public const int ValidityMonths = 3;

        public static string GetHardwareId()
        {
            try
            {
                string raw = Environment.MachineName + "|" + Environment.ProcessorCount + "|";
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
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

        public static string GenerateKeyForHardwareId(string hwid) =>
            GenerateKeyForHardwareId(hwid, DateTime.UtcNow.Date);

        public static string GenerateKeyForHardwareId(string hwid, DateTime issuedUtcDate)
        {
            string cleanHwid = (hwid ?? string.Empty).Trim().ToUpperInvariant();
            DateTime issued = issuedUtcDate.Date;
            DateTime expires = issued.AddMonths(ValidityMonths);
            string issuedText = issued.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            string expiresText = expires.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            string payload = $"ENC3|{cleanHwid}|{issuedText}|{expiresText}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SigningSecret));
            string signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))[..20];
            return $"ENC3-{issuedText}-{expiresText}-{signature}";
        }

        public static bool ValidateKey(string hwid, string? key, DateTime? utcNow = null)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            string[] parts = key.Trim().ToUpperInvariant().Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || parts[0] != "ENC3" ||
                !DateTime.TryParseExact(parts[1], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var issued) ||
                !DateTime.TryParseExact(parts[2], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var expires))
                return false;

            if (parts[3].Length != 20 || expires.Date != issued.Date.AddMonths(ValidityMonths))
                return false;

            DateTime today = (utcNow ?? DateTime.UtcNow).Date;
            if (issued.Date > today || today > expires.Date) return false;

            string cleanHwid = (hwid ?? string.Empty).Trim().ToUpperInvariant();
            string issuedText = issued.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            string expiresText = expires.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            string payload = $"ENC3|{cleanHwid}|{issuedText}|{expiresText}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(SigningSecret));
            string expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))[..20];
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected),
                Encoding.ASCII.GetBytes(parts[3]));
        }
    }
}
