using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD.Core
{
    /// <summary>
    /// Проверка автономной лицензии. Закрытого ключа и средств выпуска лицензий
    /// в пользовательской сборке нет: здесь хранится только открытый ключ проверки.
    /// </summary>
    public static class LicenseManager
    {
        private const string ProductId = "ExpertNormCAD";
        private const string PublicKeyResourceSuffix = "Core.license-public-key.pem";

        private static readonly string LicenseFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD",
            "license.dat");

        private static string? _cachedToken;
        private static string? _cachedPublicKey;

        public static string SavedKey
        {
            get
            {
                if (_cachedToken != null) return _cachedToken;
                try
                {
                    if (File.Exists(LicenseFilePath))
                    {
                        var data = JsonSerializer.Deserialize<LicenseStorage>(
                            File.ReadAllText(LicenseFilePath, Encoding.UTF8));
                        _cachedToken = data?.Token ?? string.Empty;
                        return _cachedToken;
                    }
                }
                catch { }
                _cachedToken = string.Empty;
                return _cachedToken;
            }
            set
            {
                _cachedToken = value?.Trim() ?? string.Empty;
                try
                {
                    string? dir = Path.GetDirectoryName(LicenseFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(LicenseFilePath,
                        JsonSerializer.Serialize(new LicenseStorage { Token = _cachedToken }),
                        Encoding.UTF8);
                }
                catch { }
            }
        }

        public static bool IsLicenseSystemProvisioned => !string.IsNullOrWhiteSpace(GetPublicKeyPem());

        public static bool IsActivated => ValidateKey(GetHardwareId(), SavedKey);

        /// <summary>Дата окончания действующей лицензии (UTC); null, если лицензия не подтверждена.</summary>
        public static DateTimeOffset? GetLicenseExpiryUtc()
        {
            string token = SavedKey;
            if (!ValidateKey(GetHardwareId(), token)) return null;

            try
            {
                string[] parts = token.Trim().Split('.');
                if (parts.Length != 2) return null;
                LicensePayload? payload = JsonSerializer.Deserialize<LicensePayload>(FromBase64Url(parts[0]));
                return payload?.ExpiresUtc;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Короткий код оборудования для передачи администратору.</summary>
        public static string GetHardwareId()
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Cryptography");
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

                // Пользовательские лицензии выдаются ровно на три календарных месяца.
                DateTimeOffset expectedExpiry = payload.IssuedUtc.AddMonths(3);
                return Math.Abs((payload.ExpiresUtc - expectedExpiry).TotalMinutes) <= 1;
            }
            catch
            {
                return false;
            }
        }

        private static string GetPublicKeyPem()
        {
            if (_cachedPublicKey != null) return _cachedPublicKey;
            try
            {
                Assembly assembly = typeof(LicenseManager).Assembly;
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

        private static string ToBase64Url(byte[] value) =>
            Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static bool ShowActivationDialog(Window? owner = null)
        {
            var win = new ActivationWindow(GetHardwareId());
            if (owner != null) win.Owner = owner;
            return win.ShowDialog() == true;
        }

        private sealed class LicenseStorage
        {
            public string Token { get; set; } = string.Empty;
        }

        private sealed class LicensePayload
        {
            public string Product { get; set; } = string.Empty;
            public string HardwareId { get; set; } = string.Empty;
            public string LicenseId { get; set; } = string.Empty;
            public DateTimeOffset IssuedUtc { get; set; }
            public DateTimeOffset ExpiresUtc { get; set; }
        }

        private static string ToBase64UrlForUi(byte[] value) => ToBase64Url(value);
    }

    public sealed class ActivationWindow : Window
    {
        private readonly TextBox _txtLicense;

        public ActivationWindow(string hwid)
        {
            Title = "Активация ExpertNormCAD";
            Width = 520;
            Height = 330;
            MinWidth = 460;
            MinHeight = 300;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ResizeMode = ResizeMode.NoResize;
            Background = new SolidColorBrush(Color.FromRgb(24, 26, 31));
            Foreground = Brushes.White;

            var root = new StackPanel { Margin = new Thickness(22) };
            root.Children.Add(new TextBlock
            {
                Text = "Активация ExpertNormCAD",
                FontSize = 19,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250)),
                Margin = new Thickness(0, 0, 0, 14)
            });
            root.Children.Add(new TextBlock
            {
                Text = "Код оборудования. Отправьте его администратору для получения лицензии:",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightGray
            });

            var hwidRow = new DockPanel { Margin = new Thickness(0, 7, 0, 18) };
            var btnCopy = new Button
            {
                Content = "Копировать код",
                Padding = new Thickness(11, 6, 11, 6),
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(btnCopy, Dock.Right);
            var txtHwid = new TextBox
            {
                Text = hwid,
                IsReadOnly = true,
                Padding = new Thickness(8, 7, 8, 7),
                FontFamily = new FontFamily("Consolas"),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = Brushes.White
            };
            btnCopy.Click += (_, _) =>
            {
                Clipboard.SetText(hwid);
                MessageBox.Show("Код оборудования скопирован.", "ExpertNormCAD");
            };
            hwidRow.Children.Add(btnCopy);
            hwidRow.Children.Add(txtHwid);
            root.Children.Add(hwidRow);

            root.Children.Add(new TextBlock
            {
                Text = "Лицензионный ключ:",
                Foreground = Brushes.LightGray
            });
            _txtLicense = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 78,
                Margin = new Thickness(0, 6, 0, 14),
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 72, 88))
            };
            root.Children.Add(_txtLicense);

            var actions = new DockPanel();
            var btnExit = new Button
            {
                Content = "Закрыть программу",
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 0, 8, 0)
            };
            btnExit.Click += (_, _) => { DialogResult = false; Close(); };
            DockPanel.SetDock(btnExit, Dock.Left);
            var btnActivate = new Button
            {
                Content = "Активировать",
                Padding = new Thickness(16, 7, 16, 7),
                Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            btnActivate.Click += (_, _) =>
            {
                if (!LicenseManager.ValidateKey(hwid, _txtLicense.Text))
                {
                    MessageBox.Show("Ключ недействителен, предназначен для другого компьютера или срок его действия истёк.",
                        "Не удалось активировать", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                LicenseManager.SavedKey = _txtLicense.Text.Trim();
                DialogResult = true;
                Close();
            };
            actions.Children.Add(btnExit);
            actions.Children.Add(btnActivate);
            root.Children.Add(actions);
            Content = root;
        }
    }
}
