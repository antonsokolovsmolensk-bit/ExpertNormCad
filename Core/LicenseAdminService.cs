using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core
{
    /// <summary>
    /// Локальный выпуск лицензий на компьютере владельца.
    /// Закрытый ключ хранится только в зашифрованном виде вне каталога приложения/репозитория.
    /// </summary>
    public static class LicenseAdminService
    {
        private const string ProductId = "ExpertNormCAD";
        private const int Iterations = 600_000;
        private static readonly string AdminDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "LicenseAdmin");
        private static string VaultPath => Path.Combine(AdminDirectory, "issuer-private-key.json");
        private static string PublicKeyPath => Path.Combine(AdminDirectory, "license-public-key.pem");

        public static bool IsInitialized => File.Exists(VaultPath);
        public static string PublicPemPath => PublicKeyPath;

        public static string Initialize(string password, string confirmation)
        {
            if (string.IsNullOrWhiteSpace(password) || password.Length < 10)
                throw new ArgumentException("Секретное слово должно содержать не менее 10 символов.");
            if (!string.Equals(password, confirmation, StringComparison.Ordinal))
                throw new ArgumentException("Секретные слова не совпадают.");
            Directory.CreateDirectory(AdminDirectory);
            if (File.Exists(VaultPath))
                throw new InvalidOperationException("Ключ администратора уже создан. Повторная инициализация запрещена.");

            using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] privateBytes = signer.ExportPkcs8PrivateKey();
            byte[] publicBytes = signer.ExportSubjectPublicKeyInfo();
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] aesKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
            byte[] cipher = new byte[privateBytes.Length];
            byte[] tag = new byte[16];
            using (var aes = new AesGcm(aesKey, 16))
                aes.Encrypt(nonce, privateBytes, cipher, tag, Encoding.UTF8.GetBytes(ProductId));

            var vault = new Vault
            {
                Version = 1, Iterations = Iterations,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Tag = Convert.ToBase64String(tag),
                Ciphertext = Convert.ToBase64String(cipher)
            };
            string tempVault = VaultPath + ".tmp";
            File.WriteAllText(tempVault, JsonSerializer.Serialize(vault, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tempVault, VaultPath);
            File.WriteAllText(PublicKeyPath, PemEncoding.WriteString("PUBLIC KEY", publicBytes), new UTF8Encoding(false));
            CryptographicOperations.ZeroMemory(privateBytes);
            CryptographicOperations.ZeroMemory(aesKey);
            return PublicKeyPath;
        }

        public static string Issue(string hardwareId, string password)
        {
            if (!File.Exists(VaultPath))
                throw new InvalidOperationException("Сначала создайте ключевую пару администратора.");
            string normalizedHwid = (hardwareId ?? string.Empty).Trim().ToUpperInvariant();
            if (!normalizedHwid.StartsWith("ENC-", StringComparison.Ordinal) || normalizedHwid.Length < 12)
                throw new ArgumentException("Проверьте код оборудования: формат должен начинаться с ENC-.");

            Vault vault = JsonSerializer.Deserialize<Vault>(File.ReadAllText(VaultPath))
                ?? throw new InvalidDataException("Хранилище закрытого ключа повреждено.");
            byte[] salt = Convert.FromBase64String(vault.Salt);
            byte[] nonce = Convert.FromBase64String(vault.Nonce);
            byte[] tag = Convert.FromBase64String(vault.Tag);
            byte[] cipher = Convert.FromBase64String(vault.Ciphertext);
            byte[] aesKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, vault.Iterations, HashAlgorithmName.SHA256, 32);
            byte[] privateBytes = new byte[cipher.Length];
            using (var aes = new AesGcm(aesKey, 16))
                aes.Decrypt(nonce, cipher, tag, privateBytes, Encoding.UTF8.GetBytes(ProductId));

            DateTimeOffset issued = DateTimeOffset.UtcNow;
            var payload = new LicensePayload
            {
                Product = ProductId,
                HardwareId = normalizedHwid,
                LicenseId = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                IssuedUtc = issued,
                ExpiresUtc = issued.AddMonths(3)
            };
            byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            using ECDsa signer = ECDsa.Create();
            signer.ImportPkcs8PrivateKey(privateBytes, out _);
            byte[] signature = signer.SignData(payloadBytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            CryptographicOperations.ZeroMemory(privateBytes);
            CryptographicOperations.ZeroMemory(aesKey);
            return Base64Url(payloadBytes) + "." + Base64Url(signature);
        }

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private sealed class Vault
        {
            public int Version { get; set; }
            public int Iterations { get; set; }
            public string Salt { get; set; } = "";
            public string Nonce { get; set; } = "";
            public string Tag { get; set; } = "";
            public string Ciphertext { get; set; } = "";
        }

        private sealed class LicensePayload
        {
            public string Product { get; set; } = "";
            public string HardwareId { get; set; } = "";
            public string LicenseId { get; set; } = "";
            public DateTimeOffset IssuedUtc { get; set; }
            public DateTimeOffset ExpiresUtc { get; set; }
        }
    }
}