using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Shared
{
    /// <summary>
    /// Общая проверка лицензии для ExpertNormCAD и ScanMergeCAD.
    /// Использует тот же ECDSA-токен и открытый ключ, что и основное приложение.
    /// Закрытый ключ и код выпуска лицензий в клиентские приложения не входят.
    /// </summary>
    public static class LicenseTokenValidator
    {
        private const string ProductId = "ExpertNormCAD";
        private const string PublicKeyResourceSuffix = "Core.license-public-key.pem";
        private static string? _cachedPublicKey;

        public static string GetHardwareId()
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                string machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(machineGuid))
                    machineGuid = Environment.MachineName;
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(
                    ProductId + "|" + machineGuid.Trim().ToUpperInvariant()));
                return "ENC-" + Convert.ToHexString(hash.AsSpan(0, 12));
            }
            catch
            {
                return "ENC-UNAVAILABLE";
            }
        }

        public static bool ValidateKey(string hwid, string? token)
        {
            if (string.IsNullOrWhiteSpace(hwid) || string.IsNullOrWhiteSpace(token))
                return false;

            try
            {
                string[] parts = token.Trim().Split('.');
                if (parts.Length != 2) return false;

                byte[] payloadBytes = FromBase64Url(parts[0]);
                byte[] signature = FromBase64Url(parts[1]);
                string publicKey = GetPublicKeyPem();
                if (string.IsNullOrWhiteSpace(publicKey)) return false;

                using ECDsa verifier = ECDsa.Create();
                verifier.ImportFromPem(publicKey);
                if (!verifier.VerifyData(payloadBytes, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                    return false;

                LicensePayload? payload = JsonSerializer.Deserialize<LicensePayload>(payloadBytes);
                if (payload == null ||
                    !string.Equals(payload.Product, ProductId, StringComparison.Ordinal) ||
                    !string.Equals(payload.HardwareId, hwid, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(payload.LicenseId))
                    return false;

                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (payload.IssuedUtc > now.AddMinutes(10) || payload.ExpiresUtc <= now)
                    return false;

                DateTimeOffset expectedExpiry = payload.IssuedUtc.AddMonths(3);
                return Math.Abs((payload.ExpiresUtc - expectedExpiry).TotalMinutes) <= 1;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsPublicKeyAvailable => !string.IsNullOrWhiteSpace(GetPublicKeyPem());

        private static string GetPublicKeyPem()
        {
            if (_cachedPublicKey != null) return _cachedPublicKey;
            try
            {
                Assembly assembly = typeof(LicenseTokenValidator).Assembly;
                string? resource = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(PublicKeyResourceSuffix, StringComparison.OrdinalIgnoreCase));
                if (resource == null) return _cachedPublicKey = string.Empty;
                using Stream? stream = assembly.GetManifestResourceStream(resource);
                if (stream == null) return _cachedPublicKey = string.Empty;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return _cachedPublicKey = reader.ReadToEnd();
            }
            catch
            {
                return _cachedPublicKey = string.Empty;
            }
        }

        private static byte[] FromBase64Url(string value)
        {
            string s = value.Replace('-', '+').Replace('_', '/');
            s = s.PadRight(s.Length + ((4 - s.Length % 4) % 4), '=');
            return Convert.FromBase64String(s);
        }

        private sealed class LicensePayload
        {
            public string Product { get; set; } = string.Empty;
            public string HardwareId { get; set; } = string.Empty;
            public string LicenseId { get; set; } = string.Empty;
            public DateTimeOffset IssuedUtc { get; set; }
            public DateTimeOffset ExpiresUtc { get; set; }
        }
    }
}
