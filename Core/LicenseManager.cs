using Microsoft.Win32;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ExpertNormCAD.Core
{
    public static class LicenseManager
    {
        private const string MasterSecret = "EXPERTNORMCAD_INTERKARTO_GORYNYCH_2026";
        public const string MasterPhrase = "GORYNYCH-MASTER";

        private static readonly string LicenseFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD",
            "license.dat");

        private static string? _cachedKey;

        public static string SavedKey
        {
            get
            {
                if (_cachedKey != null) return _cachedKey;
                try
                {
                    if (File.Exists(LicenseFilePath))
                    {
                        var json = File.ReadAllText(LicenseFilePath, Encoding.UTF8);
                        var data = JsonSerializer.Deserialize<LicenseStorage>(json);
                        _cachedKey = data?.Key ?? string.Empty;
                        return _cachedKey;
                    }
                }
                catch { }
                _cachedKey = string.Empty;
                return _cachedKey;
            }
            set
            {
                _cachedKey = value ?? string.Empty;
                try
                {
                    var dir = Path.GetDirectoryName(LicenseFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var json = JsonSerializer.Serialize(new LicenseStorage { Key = _cachedKey });
                    File.WriteAllText(LicenseFilePath, json, Encoding.UTF8);
                }
                catch { }
            }
        }

        public static bool IsActivated => ValidateKey(GetHardwareId(), SavedKey);

        public static string GetHardwareId()
        {
            try
            {
                string raw = Environment.MachineName + "|" + Environment.ProcessorCount + "|";
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                string? guid = key?.GetValue("MachineGuid")?.ToString();
                raw += !string.IsNullOrWhiteSpace(guid) ? guid : Environment.UserName;

                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
                string hex = Convert.ToHexString(hash);
                return $"ENC-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
            }
            catch
            {
                return "ENC-0000-0000-0000";
            }
        }

        public static string GenerateKeyForHardwareId(string hwid)
        {
            string cleanHwid = (hwid ?? string.Empty).Trim().ToUpperInvariant();
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(MasterSecret));
            byte[] sig = hmac.ComputeHash(Encoding.UTF8.GetBytes(cleanHwid));
            string hex = Convert.ToHexString(sig);
            return $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
        }

        public static bool ValidateKey(string hwid, string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            string expected = GenerateKeyForHardwareId(hwid);
            string actual = key.Trim().ToUpperInvariant();
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }

        public static bool ShowActivationDialog(Window? owner = null)
        {
            var win = new ActivationWindow(GetHardwareId());
            if (owner != null) win.Owner = owner;
            return win.ShowDialog() == true;
        }

        private sealed class LicenseStorage
        {
            public string Key { get; set; } = string.Empty;
        }
    }

    public sealed class ActivationWindow : Window
    {
        private readonly string _hwid;
        private readonly TextBox _txtKey;
        private readonly StackPanel _masterPanel;
        private readonly TextBox _txtTargetHwid;
        private readonly TextBox _txtGeneratedKey;

        public ActivationWindow(string hwid)
        {
            _hwid = hwid;
            Title = "Активация ExpertNormCAD";
            Width = 480;
            Height = 360;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = new SolidColorBrush(Color.FromRgb(24, 26, 31));
            Foreground = Brushes.White;

            var root = new StackPanel { Margin = new Thickness(20) };

            root.Children.Add(new TextBlock
            {
                Text = "Лицензия и активация ExpertNormCAD",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250)),
                Margin = new Thickness(0, 0, 0, 12)
            });

            root.Children.Add(new TextBlock
            {
                Text = "Код оборудования (HWID):",
                FontSize = 12,
                Foreground = Brushes.LightGray
            });

            var hwidRow = new DockPanel { Margin = new Thickness(0, 4, 0, 12) };
            var btnCopy = new Button
            {
                Content = "Копировать ID",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(8, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(45, 50, 62)),
                Foreground = Brushes.White
            };
            DockPanel.SetDock(btnCopy, Dock.Right);
            btnCopy.Click += (_, _) =>
            {
                Clipboard.SetText(_hwid);
                MessageBox.Show("Код оборудования скопирован в буфер обмена.", "ExpertNormCAD");
            };

            var txtHwid = new TextBox
            {
                Text = _hwid,
                IsReadOnly = true,
                Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 72, 88))
            };
            hwidRow.Children.Add(btnCopy);
            hwidRow.Children.Add(txtHwid);
            root.Children.Add(hwidRow);

            root.Children.Add(new TextBlock
            {
                Text = "Лицензионный ключ (или мастер-код):",
                FontSize = 12,
                Foreground = Brushes.LightGray
            });

            _txtKey = new TextBox
            {
                Text = LicenseManager.SavedKey,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 4, 0, 12),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 72, 88))
            };
            root.Children.Add(_txtKey);

            var btnActivate = new Button
            {
                Content = "Активировать программу",
                Padding = new Thickness(14, 8, 14, 8),
                Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            btnActivate.Click += OnActivateClick;
            root.Children.Add(btnActivate);

            _masterPanel = new StackPanel
            {
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 14, 0, 0)
            };

            _masterPanel.Children.Add(new TextBlock
            {
                Text = "Режим автора (Генератор ключей):",
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)),
                Margin = new Thickness(0, 0, 0, 6)
            });

            var genRow = new DockPanel();
            var btnGen = new Button
            {
                Content = "Создать ключ",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(btnGen, Dock.Right);

            _txtTargetHwid = new TextBox
            {
                Text = _hwid,
                Padding = new Thickness(6, 5, 6, 5),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = Brushes.White
            };
            genRow.Children.Add(btnGen);
            genRow.Children.Add(_txtTargetHwid);
            _masterPanel.Children.Add(genRow);

            _txtGeneratedKey = new TextBox
            {
                IsReadOnly = true,
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(6, 5, 6, 5),
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 46)),
                Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128))
            };
            _masterPanel.Children.Add(_txtGeneratedKey);

            btnGen.Click += (_, _) =>
            {
                _txtGeneratedKey.Text = LicenseManager.GenerateKeyForHardwareId(_txtTargetHwid.Text);
            };

            root.Children.Add(_masterPanel);
            Content = root;

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.G && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
                {
                    _masterPanel.Visibility = Visibility.Visible;
                    Height = 460;
                }
            };
        }

        private void OnActivateClick(object sender, RoutedEventArgs e)
        {
            string input = _txtKey.Text.Trim();
            if (string.Equals(input, LicenseManager.MasterPhrase, StringComparison.OrdinalIgnoreCase))
            {
                _masterPanel.Visibility = Visibility.Visible;
                Height = 460;
                _txtGeneratedKey.Text = LicenseManager.GenerateKeyForHardwareId(_hwid);
                return;
            }
            if (LicenseManager.ValidateKey(_hwid, input))
            {
                LicenseManager.SavedKey = input.ToUpperInvariant();
                MessageBox.Show("Лицензия успешно активирована!", "ExpertNormCAD");
                DialogResult = true;
                Close();
            }
            else
            {
                MessageBox.Show("Неверный лицензионный ключ для данного оборудования.", "Ошибка активации");
            }
        }
    }
}