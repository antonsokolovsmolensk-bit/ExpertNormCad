using ExpertNormCAD.Engines;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        private async Task UploadDiagnosticsFromSettingsAsync()
        {
            var picker = new OpenFileDialog
            {
                Title = "Вложения к диагностике — можно выбрать файлы любого формата",
                Filter = "Все файлы (*.*)|*.*",
                Multiselect = true,
                CheckFileExists = true,
                CheckPathExists = true
            };
            string[] attachments = picker.ShowDialog(this) == true
                ? (picker.FileNames ?? Array.Empty<string>())
                : Array.Empty<string>();
            var password = new PasswordBox
            {
                Width = 390,
                Padding = new Thickness(7),
                Margin = new Thickness(0, 8, 0, 12)
            };
            var send = new Button
            {
                Content = "Отправить диагностику",
                IsDefault = true,
                Padding = new Thickness(12, 6, 12, 6),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var panel = new StackPanel { Margin = new Thickness(16), Width = 440 };
            panel.Children.Add(new TextBlock
            {
                Text = $"Будет отправлен один пакет: автоматические журналы и диагностика ExpertNormCAD, плюс выбранные вложения ({attachments.Length}).\nФормат файлов не ограничен. Вложения будут добавлены без изменения содержимого.",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = "GitHub token (fine-grained, github_pat_…):",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0)
            });
            panel.Children.Add(password);
            panel.Children.Add(send);

            var tokenWindow = new Window
            {
                Title = "Отправка диагностики",
                Owner = this,
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize
            };
            send.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(password.Password))
                {
                    MessageBox.Show(tokenWindow, "Введите GitHub token.");
                    return;
                }
                tokenWindow.DialogResult = true;
            };
            if (tokenWindow.ShowDialog() != true) return;

            string token = password.Password.Trim();
            if (!token.StartsWith("github_pat_", StringComparison.Ordinal))
            {
                MessageBox.Show(this, "Ожидается Fine-grained Personal Access Token формата github_pat_…",
                    "Проверка токена", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string? zipPath = null;
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                zipPath = DiagnosticsUploaderEngine.CreatePackage(attachments, Array.Empty<string>());
                string link = await DiagnosticsUploaderEngine.UploadAsync(
                    zipPath, Array.Empty<string>(), token);

                MessageBox.Show(this,
                    "Диагностический пакет успешно отправлен.\n\n" + link,
                    "Диагностика отправлена", MessageBoxButton.OK, MessageBoxImage.Information);
                SessionBlackBoxLogger.Log("Диагностика",
                    "Единый пакет диагностики с пользовательскими вложениями отправлен",
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["Вложений"] = attachments.Length.ToString(),
                        ["Форматы"] = "Любые; без фильтра по расширению"
                    });
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogError("Диагностика",
                    "Не удалось отправить единый диагностический пакет", ex);
                MessageBox.Show(this, "Не удалось отправить диагностику.\n\n" + ex.Message,
                    "Ошибка выгрузки", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Mouse.OverrideCursor = null;
                if (!string.IsNullOrWhiteSpace(zipPath))
                {
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                }
            }
        }
    }
}