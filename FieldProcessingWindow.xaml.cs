using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class FieldProcessingWindow : Window
    {
        private string? _selectedRoot;
        private bool _isAnalyzing;

        public FieldProcessingWindow()
        {
            InitializeComponent();
        }

        private void BtnChooseFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Выберите корневую папку экспортированного проекта LandStar / i30VR",
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            _selectedRoot = dialog.FolderName;
            TxtSelectedFolder.Text = _selectedRoot;
            BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
            TxtInventory.Clear();
            TxtScanStatus.Text = "Папка выбрана. Содержимое будет прочитано только после нажатия кнопки проверки.";
        }

        private async void BtnAnalyze_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Проверяю выбранную папку…";
            try
            {
                string report = await Task.Run(() => BuildInventory(_selectedRoot));
                TxtInventory.Text = report;
                TxtScanStatus.Text = "Инвентаризация завершена. Исходные файлы не изменялись.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Ошибка инвентаризации: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private static string BuildInventory(string root)
        {
            var files = new List<string>();
            var inaccessible = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                string current = pending.Pop();
                try
                {
                    foreach (string directory in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(directory);
                            if ((attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push(directory);
                        }
                        catch (Exception ex) { inaccessible.Add(directory + " — " + ex.Message); }
                    }
                    foreach (string file in Directory.EnumerateFiles(current))
                        files.Add(file);
                }
                catch (Exception ex) { inaccessible.Add(current + " — " + ex.Message); }
            }

            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Видео"] = new(),
                ["Фотографии"] = new(),
                ["Координаты и ориентация камер"] = new(),
                ["Базы / проекты LandStar"] = new(),
                ["GNSS / сырые наблюдения"] = new(),
                ["Архивы и прочее"] = new()
            };

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                string ext = Path.GetExtension(file);
                string lower = name.ToLowerInvariant();
                string group;
                if (new[] { ".mp4", ".mov", ".avi", ".mkv", ".insv", ".360" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Видео";
                else if (new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".heic", ".webp" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Фотографии";
                else if (lower.Contains("posfile") || lower.Contains("imagetask") || lower.Contains("camera") ||
                         lower.Contains("trajectory") || lower.Contains("event") || lower.EndsWith(".mrk"))
                    group = "Координаты и ориентация камер";
                else if (new[] { ".db", ".sqlite", ".sqlite3", ".dat", ".csv", ".txt", ".xml", ".json" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Базы / проекты LandStar";
                else if (new[] { ".hcn", ".obs", ".o", ".nav", ".25o", ".26o", ".rinex" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "GNSS / сырые наблюдения";
                else
                    group = "Архивы и прочее";
                groups[group].Add(file);
            }

            var sb = new StringBuilder();
            sb.AppendLine("КОРНЕВАЯ ПАПКА: " + root);
            sb.AppendLine("Всего файлов: " + files.Count);
            sb.AppendLine("Недоступных каталогов: " + inaccessible.Count);
            sb.AppendLine("Проверка только состава и имён; содержимое баз и файлов ещё не разбиралось.");
            sb.AppendLine();

            foreach (var group in groups)
            {
                sb.AppendLine($"[{group.Key}] — {group.Value.Count}");
                foreach (string file in group.Value.Take(250))
                    sb.AppendLine("  " + Path.GetRelativePath(root, file));
                if (group.Value.Count > 250)
                    sb.AppendLine($"  … ещё {group.Value.Count - 250} файлов");
                sb.AppendLine();
            }

            if (inaccessible.Count > 0)
            {
                sb.AppendLine("[НЕДОСТУПНЫЕ КАТАЛОГИ]");
                foreach (string item in inaccessible.Take(100))
                    sb.AppendLine("  " + item);
            }
            return sb.ToString();
        }
    }
}