using ExpertNormCAD.Engines;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ExpertNormCAD
{
    public partial class MainWindow
    {
        private async Task UploadDiagnosticsFromSettingsAsync()
        {
            // The normal diagnostics path is fully automatic: no project exports,
            // photos, videos, or other user-selected attachments are required.
            var confirmation = MessageBox.Show(this,
                "Отправить автоматический диагностический пакет ExpertNormCAD в приватный репозиторий?\\n\\n" +
                "Программа сама соберёт журналы текущего сеанса (включая blackbox), сведения о версии и системе, " +
                "состояние интерфейса и доступные диагностические материалы HCE600/COLMAP/OpenMVS.\\n\\n" +
                "Выбирать файлы, фотографии или видео не нужно. Исходные фотографии и видео не отправляются. " +
                "Журналы могут содержать пути к рабочим папкам, имена файлов и координаты.\\n\\n" +
                "Продолжить?",
                "Отправка диагностики", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirmation != MessageBoxResult.Yes) return;

            var password = new PasswordBox
            {
                Width = 390,
                Padding = new Thickness(7),
                Margin = new Thickness(0, 8, 0, 12)
            };
            var ok = new Button
            {
                Content = "Отправить",
                IsDefault = true,
                Padding = new Thickness(12, 6, 12, 6),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var panel = new StackPanel { Margin = new Thickness(16), Width = 420 };
            panel.Children.Add(new TextBlock
            {
                Text = "GitHub token (fine-grained, github_pat_…):",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(password);
            panel.Children.Add(ok);

            var tokenWindow = new Window
            {
                Title = "Авторизация отправки диагностики",
                Owner = this,
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize
            };
            ok.Click += (_, _) =>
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
                MessageBox.Show(this,
                    "Ожидается Fine-grained Personal Access Token формата github_pat_…",
                    "Проверка токена", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string? zipPath = null;
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                zipPath = DiagnosticsUploaderEngine.CreatePackage(
                    Array.Empty<string>(), Array.Empty<string>());
                string link = await DiagnosticsUploaderEngine.UploadAsync(
                    zipPath, Array.Empty<string>(), token);

                MessageBox.Show(this,
                    "Диагностический пакет успешно отправлен в приватный репозиторий.\\n\\n" + link,
                    "Диагностика отправлена", MessageBoxButton.OK, MessageBoxImage.Information);
                SessionBlackBoxLogger.Log("Диагностика",
                    "Автоматический диагностический пакет отправлен в приватный GitHub-репозиторий",
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["Файлов_экспорта"] = "0",
                        ["Медиа_файлов"] = "0"
                    });
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogError("Диагностика",
                    "Не удалось отправить автоматический диагностический пакет", ex);
                MessageBox.Show(this,
                    "Не удалось отправить диагностику.\\n\\n" + ex.Message,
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