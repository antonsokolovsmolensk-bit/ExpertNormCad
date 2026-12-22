using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class Program
{
    private const int Iterations = 600_000;
    private const string ProductId = "ExpertNormCAD";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 2;
            }

            return args[0].ToLowerInvariant() switch
            {
                "init" when args.Length == 2 => Initialize(args[1]),
                "issue" when args.Length == 3 => Issue(args[1], args[2]),
                _ => UsageError()
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Ошибка: " + ex.Message);
            return 1;
        }
    }

    private static int Initialize(string secureKeyDirectory)
    {
        string fullKeyDirectory = Path.GetFullPath(secureKeyDirectory);
        for (DirectoryInfo? current = new DirectoryInfo(fullKeyDirectory); current != null; current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git")))
                throw new InvalidOperationException("Для закрытого ключа выберите папку вне Git-репозитория.");
        }
        Directory.CreateDirectory(fullKeyDirectory);
        string privateKeyPath = Path.Combine(fullKeyDirectory, "issuer-private-key.json");
        if (File.Exists(privateKeyPath))
            throw new InvalidOperationException("Ключ администратора уже существует. Инициализация остановлена, чтобы не заменить его.");

        Console.WriteLine("Создание ключевой пары администратора ExpertNormCAD.");
        Console.WriteLine("Придумайте личное секретное кодовое слово. Оно не записывается в исходный код.");
        string password = ReadSecret("Секретное слово: ");
        string confirm = ReadSecret("Повторите секретное слово: ");
        if (password.Length < 10 || !string.Equals(password, confirm, StringComparison.Ordinal))
            throw new InvalidOperationException("Слова не совпадают или слишком короткие (минимум 10 символов).");

        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] privateBytes = signer.ExportPkcs8PrivateKey();
        byte[] publicBytes = signer.ExportSubjectPublicKeyInfo();

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        byte[] cipher = new byte[privateBytes.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, privateBytes, cipher, tag, Encoding.UTF8.GetBytes(ProductId));

        var vault = new EncryptedPrivateKey
        {
            Version = 1,
            Kdf = "PBKDF2-SHA256",
            Iterations = Iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Ciphertext = Convert.ToBase64String(cipher)
        };
        File.WriteAllText(privateKeyPath, JsonSerializer.Serialize(vault, JsonOptions), new UTF8Encoding(false));

        string publicPem = PemEncoding.WriteString("PUBLIC KEY", publicBytes);
        string publicKeyPath = Path.Combine(fullKeyDirectory, "license-public-key.pem");
        File.WriteAllText(publicKeyPath, publicPem, new UTF8Encoding(false));

        Console.WriteLine();
        Console.WriteLine("Ключ администратора создан.");
        Console.WriteLine("Закрытый ключ (зашифрован): " + privateKeyPath);
        Console.WriteLine("Открытый ключ для встраивания в ExpertNormCAD: " + publicKeyPath);
        Console.WriteLine("Сделайте резервную копию issuer-private-key.json и храните её отдельно.");
        Console.WriteLine("Передайте разработчику только license-public-key.pem для встраивания в сборку. Закрытый ключ никому не отправляйте.");
        return 0;
    }

    private static int Issue(string secureKeyDirectory, string hardwareId)
    {
        string privateKeyPath = Path.Combine(Path.GetFullPath(secureKeyDirectory), "issuer-private-key.json");
        if (!File.Exists(privateKeyPath))
            throw new FileNotFoundException("Не найден закрытый ключ администратора.", privateKeyPath);

        var vault = JsonSerializer.Deserialize<EncryptedPrivateKey>(File.ReadAllText(privateKeyPath))
            ?? throw new InvalidDataException("Файл закрытого ключа повреждён.");
        string password = ReadSecret("Секретное слово администратора: ");

        byte[] salt = Convert.FromBase64String(vault.Salt);
        byte[] nonce = Convert.FromBase64String(vault.Nonce);
        byte[] tag = Convert.FromBase64String(vault.Tag);
        byte[] cipher = Convert.FromBase64String(vault.Ciphertext);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, vault.Iterations, HashAlgorithmName.SHA256, 32);
        byte[] privateBytes = new byte[cipher.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(nonce, cipher, tag, privateBytes, Encoding.UTF8.GetBytes(ProductId));

        string normalizedHardwareId = hardwareId.Trim().ToUpperInvariant();
        if (!normalizedHardwareId.StartsWith("ENC-", StringComparison.Ordinal) || normalizedHardwareId.Length < 12)
            throw new ArgumentException("Код оборудования имеет неверный формат.");

        DateTimeOffset issued = DateTimeOffset.UtcNow;
        var payload = new LicensePayload
        {
            Product = ProductId,
            HardwareId = normalizedHardwareId,
            LicenseId = Guid.NewGuid().ToString("N").ToUpperInvariant(),
            IssuedUtc = issued,
            ExpiresUtc = issued.AddMonths(3)
        };
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using ECDsa signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(privateBytes, out _);
        byte[] signature = signer.SignData(payloadBytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        string token = Base64Url(payloadBytes) + "." + Base64Url(signature);
        Console.WriteLine();
        Console.WriteLine("Лицензия на три календарных месяца создана.");
        Console.WriteLine("Действует до (UTC): " + payload.ExpiresUtc.ToString("yyyy-MM-dd HH:mm:ss"));
        Console.WriteLine();
        Console.WriteLine(token);
        return 0;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string ReadSecret(string prompt)
    {
        Console.Write(prompt);
        var value = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0) value.Length--;
                continue;
            }
            if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
        Console.WriteLine();
        return value.ToString();
    }

    private static int UsageError()
    {
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Первичная настройка: LicenseIssuer init <защищённая-папка-администратора>");
        Console.WriteLine("Выдать лицензию:     LicenseIssuer issue <защищённая-папка-администратора> <код-оборудования>");
    }

    private sealed class EncryptedPrivateKey
    {
        public int Version { get; set; }
        public string Kdf { get; set; } = "";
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
