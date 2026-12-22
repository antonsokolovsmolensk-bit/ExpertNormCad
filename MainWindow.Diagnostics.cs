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
            var fullPackageChoice = MessageBox.Show(this,
                "Собрать и отправить полный автоматический комплект диагностики текущего сеанса и состояния приложения?\\n\\n" +
                "В комплект войдут журналы, сведения о версии и среде, состояние интерфейса, " +
                "доступные материалы фотограмметрии и привязка отчёта к установленной сборке. " +
                "Исходный код и оригинальные фотографии автоматически не отправляются.\\n\\n" +
                "Продолжить сборку полного комплекта?",
                "Полная диагностика GitHub", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (fullPackageChoice != MessageBoxResult.Yes) return;

            MessageBox.Show(this,
                "Для отправки нужен отдельный Fine-grained Personal Access Token GitHub.\\n\\n" +
                "Создайте токен на https://github.com/settings/personal-access-tokens/new\\n" +
                "Repository access: Only select repositories → ExpertNormCAD-Diagnostics.\\n" +
                "Repository permissions: Contents → Read and write. Metadata оставьте Read-only.\\n\\n" +
                "Токен используется только в памяти на время этой отправки и не сохраняется на компьютере, в app_settings.json или исходном коде.",
                "Безопасная авторизация диагностики", MessageBoxButton.OK, MessageBoxImage.Information);

            var password = new PasswordBox { Width = 390, Padding = new Thickness(7), Margin = new Thickness(0, 8, 0, 12) };
            var ok = new Button { Content = "Продолжить", IsDefault = true, Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right };
            var panel = new StackPanel { Margin = new Thickness(16), Width = 420 };
            panel.Children.Add(new TextBlock { Text = "Вставьте GitHub token (github_pat_…):", TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(password);
            panel.Children.Add(ok);
            var tokenWindow = new Window
            {
                Title = "GitHub — отправка диагностики",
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
            string token = password.Password.Trim();
            if (!token.StartsWith("github_pat_", StringComparison.Ordinal))
            {
                MessageBox.Show(this, "Ожидается Fine-grained Personal Access Token формата github_pat_…",
                    "Проверка токена", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string[] selectedFiles = Array.Empty<string>();
            string[] mediaFiles = Array.Empty<string>();
            var addFilesChoice = MessageBox.Show(this,
                "Добавить к автоматически собранной диагностике дополнительные файлы проекта или результаты обработки?\\n\\n" +
                "Если выбрать «Нет», полный автоматический комплект будет отправлен без ручных вложений.",
                "Дополнительные файлы", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (addFilesChoice == MessageBoxResult.Yes)
            {
                var picker = new OpenFileDialog
                {
                    Title = "Выберите дополнительные файлы проекта и результаты (можно отменить)",
                    Filter = "Файлы проекта, экспорта и исходники|*.dxf;*.dwg;*.encproj;*.otxf;*.md;*.csv;*.xlsx;*.pdf;*.cs;*.xaml;*.json;*.txt|Все файлы|*.*",
                    Multiselect = true,
                    CheckFileExists = true
                };
                selectedFiles = picker.ShowDialog(this) == true ? picker.FileNames : Array.Empty<string>();
                string[] mediaExtensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp", ".gif", ".webp", ".360", ".mp4" };
                string[] mediaFromGeneralPicker = selectedFiles
                    .Where(f => mediaExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .ToArray();
                selectedFiles = selectedFiles.Except(mediaFromGeneralPicker, StringComparer.OrdinalIgnoreCase).ToArray();

                var mediaPicker = new OpenFileDialog
                {
                    Title = "Отдельно выберите оригинальные фото и видео (при необходимости, можно отменить)",
                    Filter = "Фото и видео|*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.bmp;*.gif;*.webp;*.360;*.mp4|Все файлы|*.*",
                    Multiselect = true,
                    CheckFileExists = true
                };
                string[] separatelySelectedMedia = mediaPicker.ShowDialog(this) == true ? mediaPicker.FileNames : Array.Empty<string>();
                mediaFiles = mediaFromGeneralPicker.Concat(separatelySelectedMedia)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }

            string attachmentSummary = selectedFiles.Length == 0
                ? "Дополнительные экспорты не выбраны."
                : string.Join("\\n", selectedFiles.Select(f => " • " + Path.GetFileName(f)));
            string mediaSummary = mediaFiles.Length == 0
                ? "Фото и видео отдельно не выбраны."
                : string.Join("\\n", mediaFiles.Select(f => " • " + Path.GetFileName(f)));
            string preview =
                "Будет сформирован диагностический ZIP и отправлен в приватный репозиторий GitHub. Фото и видео будут загружены отдельными оригинальными файлами.\\n\\n" +
                "В пакет войдут:\\n" +
                " • полный журнал текущего сеанса в Markdown (.md);\\n" +
                " • последние журналы и отчёт о сбое, если есть;\\n" +
                " • версия программы, ОС и список файлов приложения (без исходного кода);\\n" +
                " • equipment-integration.json — статусы интеграции и итоги последнего ручного поиска/импорта, без нового сканирования устройств;\\n" +
                " • дополнительные файлы по вашему выбору (необязательно):\\n" + attachmentSummary + "\\n\\n" +
                "Дополнительные фото/видео (без перекодирования, необязательно):\\n" + mediaSummary +
                "\\n\\nАвтоматический сбор фотограмметрии: " + DiagnosticsUploaderEngine.DescribeAutomaticArtifacts() + ". " +
                "В архив будут включены доступные журналы COLMAP/OpenMVS, модели и база реконструкции, манифест отбора кадров, " +
                "контактный лист подготовленных секторов и последнее ортофото с world-файлом (в пределах лимита размера). " +
                "Исходные фото и видео автоматически не копируются. " +
                "\\n\\nДля каждого вручную выбранного медиафайла сохраняются исходные байты, размер и SHA-256. Будет создана обзорная контактная таблица. " +
                "В журналах и пространственных манифестах могут быть координаты, названия объектов и рабочие данные. " +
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
                MessageBox.Show(this, "Диагностический пакет успешно отправлен в приватный репозиторий.\\n\\n" + link,
                    "Диагностика отправлена", MessageBoxButton.OK, MessageBoxImage.Information);
                SessionBlackBoxLogger.Log("Диагностика", "Пакет отправлен в приватный GitHub-репозиторий",
                    new System.Collections.Generic.Dictionary<string, string> { ["Файлов_экспорта"] = selectedFiles.Length.ToString(), ["Медиа_файлов"] = mediaFiles.Length.ToString() });
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogError("Диагностика", "Не удалось отправить диагностический пакет", ex);
                MessageBox.Show(this, "Не удалось отправить диагностику.\\n\\n" + ex.Message,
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