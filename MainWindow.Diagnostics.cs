using ExpertNormCAD.Engines;
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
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
            string? token = null;
            try { token = DiagnosticsUploaderEngine.ReadToken(); } catch { }

            if (!string.IsNullOrWhiteSpace(token))
            {
                var choice = MessageBox.Show(this,
                    "Найден сохранённый GitHub token.\n\nДа — использовать его.\nНет — заменить новым.\nОтмена — выйти.",
                    "Авторизация диагностики", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.No) token = null;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                MessageBox.Show(this,
                    "Для отправки нужен отдельный Fine-grained Personal Access Token GitHub.\n\n" +
                    "Создайте токен на https://github.com/settings/personal-access-tokens/new\n" +
                    "Repository access: Only select repositories → ExpertNormCAD-Diagnostics.\n" +
                    "Repository permissions: Contents → Read and write. Metadata оставьте Read-only.\n\n" +
                    "Токен будет сохранён только на этом компьютере в зашифрованном виде (Windows DPAPI). " +
                    "В app_settings.json и исходный код он не записывается.",
                    "Настройка безопасной выгрузки", MessageBoxButton.OK, MessageBoxImage.Information);

                var password = new PasswordBox { Width = 390, Padding = new Thickness(7), Margin = new Thickness(0, 8, 0, 12) };
                var ok = new Button { Content = "Сохранить токен", IsDefault = true, Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right };
                var panel = new StackPanel { Margin = new Thickness(16), Width = 420 };
                panel.Children.Add(new TextBlock { Text = "Вставьте GitHub token (ghp_… или github_pat_…):", TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(password);
                panel.Children.Add(ok);
                var tokenWindow = new Window
                {
                    Title = "Авторизация GitHub для диагностики",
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
                        MessageBox.Show(tokenWindow, "Токен не введён.");
                        return;
                    }
                    tokenWindow.DialogResult = true;
                };
                if (tokenWindow.ShowDialog() != true) return;
                token = password.Password.Trim();
                if (!token.StartsWith("github_pat_", StringComparison.Ordinal) &&
                    !token.StartsWith("ghp_", StringComparison.Ordinal))
                {
                    MessageBox.Show(this, "Формат токена не похож на GitHub Personal Access Token. Проверьте, что скопировали именно токен.",
                        "Проверка токена", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                DiagnosticsUploaderEngine.SaveToken(token);
            }

            var picker = new OpenFileDialog
            {
                Title = "Выберите файлы результата для прикрепления (можно отменить)",
                Filter = "Файлы проекта, экспорта и исходники|*.dxf;*.dwg;*.encproj;*.otxf;*.md;*.csv;*.xlsx;*.pdf;*.cs;*.xaml;*.json;*.txt|Все файлы|*.*",
                Multiselect = true,
                CheckFileExists = true
            };
            string[] selectedFiles = picker.ShowDialog(this) == true ? picker.FileNames : Array.Empty<string>();
            string[] mediaExtensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp", ".gif", ".webp", ".360", ".mp4" };
            string[] mediaFromGeneralPicker = selectedFiles
                .Where(f => mediaExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToArray();
            selectedFiles = selectedFiles.Except(mediaFromGeneralPicker, StringComparer.OrdinalIgnoreCase).ToArray();

            var mediaPicker = new OpenFileDialog
            {
                Title = "Отдельно выберите оригинальные фото и видео (можно отменить)",
                Filter = "Фото и видео|*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.bmp;*.gif;*.webp;*.360;*.mp4|Все файлы|*.*",
                Multiselect = true,
                CheckFileExists = true
            };
            string[] separatelySelectedMedia = mediaPicker.ShowDialog(this) == true ? mediaPicker.FileNames : Array.Empty<string>();
            string[] mediaFiles = mediaFromGeneralPicker.Concat(separatelySelectedMedia)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            string attachmentSummary = selectedFiles.Length == 0
                ? "Дополнительные экспорты не выбраны."
                : string.Join("\n", selectedFiles.Select(f => " • " + Path.GetFileName(f)));
            string mediaSummary = mediaFiles.Length == 0
                ? "Фото и видео отдельно не выбраны."
                : string.Join("\n", mediaFiles.Select(f => " • " + Path.GetFileName(f)));
            string preview =
                "Будет сформирован диагностический ZIP и отправлен в приватный репозиторий GitHub. Фото и видео будут загружены отдельными оригинальными файлами.\n\n" +
                "В пакет войдут:\n" +
                " • полный журнал текущего сеанса в Markdown (.md);\n" +
                " • последние журналы и отчёт о сбое, если есть;\n" +
                " • версия программы, ОС и список файлов приложения (без исходного кода);\n" +
                " • выбранные вами файлы:\n" + attachmentSummary + "\n\n" +
                "Отдельные фото/видео (без перекодирования):\n" + mediaSummary +
                "\n\nДля каждого медиафайла сохраняются исходные байты, размер и SHA-256. Будет создана обзорная контактная таблица. " +
                "В журналах или экспортах могут быть координаты, названия объектов и рабочие данные. " +
                "Проверьте выбранные файлы. Отправлять пакет?";
            if (MessageBox.Show(this, preview, "Предварительный просмотр диагностики",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            string? zipPath = null;
            try
            {
                Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                zipPath = DiagnosticsUploaderEngine.CreatePackage(selectedFiles, mediaFiles);
                string link = await DiagnosticsUploaderEngine.UploadAsync(zipPath, mediaFiles, token);
                MessageBox.Show(this, "Диагностический пакет успешно отправлен в приватный репозиторий.\n\n" + link,
                    "Диагностика отправлена", MessageBoxButton.OK, MessageBoxImage.Information);
                SessionBlackBoxLogger.Log("Диагностика", "Пакет отправлен в приватный GitHub-репозиторий",
                    new System.Collections.Generic.Dictionary<string, string> { ["Файлов_экспорта"] = selectedFiles.Length.ToString(), ["Медиа_файлов"] = mediaFiles.Length.ToString() });
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogError("Диагностика", "Не удалось отправить диагностический пакет", ex);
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
