using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class ProjectObjectCluster
    {
        public string ClusterId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string RoleBadge { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
        public bool IsForeignObject { get; set; }
        public List<string> FilePaths { get; set; } = new();
        public int FileCount => FilePaths.Count;
        public string SampleFiles => string.Join(", ", FilePaths.Take(4).Select(Path.GetFileName));
        public string ObjectTitle { get; set; } = string.Empty;
    }

    public sealed class ProjectObjectFilterWindow : Window
    {
        private readonly List<ProjectObjectCluster> _clusters;
        private readonly CheckBox _chkReportUnselectedAsDefect;

        public List<string> SelectedFiles { get; private set; } = new();
        public List<string> UnselectedForeignWarnings { get; private set; } = new();
        public string SelectedMainTitle { get; private set; } = string.Empty;

        public ProjectObjectFilterWindow(List<ProjectObjectCluster> clusters)
        {
            _clusters = clusters;
            Title = "Фильтр объектов в папке — что берём в расчёт";
            Width = 860;
            Height = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(24, 28, 36));
            Foreground = Brushes.White;

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new TextBlock
            {
                Text = "В выбранной папке обнаружено несколько объектов или вспомогательных групп чертежей.\nОтметьте галочками ТОЛЬКО те объекты, которые должны участвовать в расчётах, на схеме и в сметах:",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                Foreground = new SolidColorBrush(Color.FromRgb(220, 230, 245)),
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var stack = new StackPanel();

            foreach (var cl in _clusters)
            {
                var card = new Border
                {
                    Background = new SolidColorBrush(cl.IsSelected ? Color.FromRgb(34, 46, 64) : Color.FromRgb(32, 35, 44)),
                    BorderBrush = new SolidColorBrush(cl.IsSelected ? Color.FromRgb(74, 144, 226) : Color.FromRgb(65, 72, 85)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 8)
                };

                var cardPanel = new StackPanel();
                var topRow = new DockPanel();

                var chk = new CheckBox
                {
                    IsChecked = cl.IsSelected,
                    Content = $"{cl.DisplayName}  ({cl.FileCount} файлов)",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13.5,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center
                };
                chk.Checked += (_, _) => { cl.IsSelected = true; card.Background = new SolidColorBrush(Color.FromRgb(34, 46, 64)); };
                chk.Unchecked += (_, _) => { cl.IsSelected = false; card.Background = new SolidColorBrush(Color.FromRgb(32, 35, 44)); };

                var badge = new TextBlock
                {
                    Text = cl.RoleBadge,
                    FontSize = 11.5,
                    Foreground = cl.IsSelected
                        ? new SolidColorBrush(Color.FromRgb(110, 231, 183))
                        : new SolidColorBrush(Color.FromRgb(252, 211, 77)),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(badge, Dock.Right);
                topRow.Children.Add(badge);
                topRow.Children.Add(chk);
                cardPanel.Children.Add(topRow);

                var filesHint = new TextBlock
                {
                    Text = $"Примеры файлов: {cl.SampleFiles}",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(165, 178, 198)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(24, 4, 0, 0)
                };
                cardPanel.Children.Add(filesHint);

                card.Child = cardPanel;
                stack.Children.Add(card);
            }

            scroll.Content = stack;
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            _chkReportUnselectedAsDefect = new CheckBox
            {
                IsChecked = true,
                Content = "Фиксировать снятые посторонние объекты в отчёте «Светофора» как замечание комплектности (без загрузки их чертежей и смет)",
                Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)),
                FontSize = 12,
                Margin = new Thickness(0, 10, 0, 12)
            };
            Grid.SetRow(_chkReportUnselectedAsDefect, 2);
            root.Children.Add(_chkReportUnselectedAsDefect);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnCancel = new Button { Content = "Отмена", Width = 110, Height = 32, Margin = new Thickness(0, 0, 10, 0) };
            btnCancel.Click += (_, _) => { DialogResult = false; Close(); };

            var btnOk = new Button
            {
                Content = "Загрузить выбранное в расчёт",
                Width = 230,
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            btnOk.Click += (_, _) =>
            {
                SelectedFiles = _clusters.Where(c => c.IsSelected).SelectMany(c => c.FilePaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (SelectedFiles.Count == 0)
                {
                    MessageBox.Show("Выберите хотя бы один объект для загрузки.", "Фильтр объектов");
                    return;
                }

                SelectedMainTitle = _clusters
                    .Where(c => c.IsSelected && !c.IsForeignObject && !string.IsNullOrWhiteSpace(c.ObjectTitle))
                    .Select(c => c.ObjectTitle)
                    .FirstOrDefault() ?? string.Empty;

                UnselectedForeignWarnings.Clear();
                if (_chkReportUnselectedAsDefect.IsChecked == true)
                {
                    foreach (var un in _clusters.Where(c => !c.IsSelected && c.IsForeignObject))
                    {
                        UnselectedForeignWarnings.Add(
                            $"В исходной папке проекта обнаружены документы постороннего объекта «{un.DisplayName}» ({un.FileCount} шт., например: {un.SampleFiles}) — исключены из расчёта.");
                    }
                }

                DialogResult = true;
                Close();
            };

            btnRow.Children.Add(btnCancel);
            btnRow.Children.Add(btnOk);
            Grid.SetRow(btnRow, 3);
            root.Children.Add(btnRow);

            Content = root;
        }

        public static List<ProjectObjectCluster> BuildClustersFromFolder(string folderPath)
        {
            var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".dwg", ".dxf", ".mif", ".tab", ".pdf", ".xlsx", ".xlsm", ".csv", ".txt", ".docx", ".xml"
            };

            var rawFiles = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(f => supportedExts.Contains(Path.GetExtension(f)))
                .Where(f => !IsBasicJunkFile(f))
                .ToList();

            var swBuild = System.Diagnostics.Stopwatch.StartNew();

            var deduped = ExpertNormCAD.Engines.DossierHarvesterEngine.DeduplicateByNormalizedRussianTitle(rawFiles);

            // Универсальный шаблон базового шифра объекта (24.087-05, 12-2025, 45/24 и т. п. — без суффиксов разделов)
            var rxBaseCode = new Regex(@"(?<![0-9])(\d{2,4}[./-]\d{2,4}(?:-\d{2})?)(?![0-9])", RegexOptions.Compiled);
            var codeGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var uncodedFiles = new List<string>();

            foreach (var f in deduped)
            {
                string name = Path.GetFileName(f);
                var m = rxBaseCode.Match(name);
                if (m.Success)
                {
                    string code = m.Groups[1].Value;
                    if (!codeGroups.TryGetValue(code, out var list))
                    {
                        list = new List<string>();
                        codeGroups[code] = list;
                    }
                    list.Add(f);
                }
                else
                {
                    uncodedFiles.Add(f);
                }
            }

            // Случайные мелкие числа (1 файл) не считаем шифром объекта
            var realCodes = codeGroups.Where(kv => kv.Value.Count >= 2)
                .OrderByDescending(kv => kv.Value.Count)
                .ToList();

            string? dominantCode = realCodes.FirstOrDefault().Key;
            string folderObjectTitle = GetCachedOrExtractTitle(folderPath, dominantCode != null ? codeGroups[dominantCode] : deduped);

            var clusters = new List<ProjectObjectCluster>();

            if (dominantCode != null)
            {
                var mainFiles = new List<string>(codeGroups[dominantCode]);
                var pprAuxFiles = new List<string>();
                var foreignFiles = new List<string>();

                foreach (var single in codeGroups.Where(kv => kv.Value.Count < 2))
                    uncodedFiles.AddRange(single.Value);

                bool mainIsKns = mainFiles.Any(p => Regex.IsMatch(Path.GetFileName(p), @"(?<![А-ЯA-Z])КНС(?![А-ЯA-Z])", RegexOptions.IgnoreCase));

                foreach (var uf in uncodedFiles)
                {
                    string uName = Path.GetFileName(uf);
                    string uPathLow = uf.ToLowerInvariant();
                    string ext = Path.GetExtension(uf).ToLowerInvariant();

                    bool hasKns = Regex.IsMatch(uName, @"(?<![А-ЯA-Z])КНС(?![А-ЯA-Z])", RegexOptions.IgnoreCase) ||
                                  uPathLow.Contains(@"\кнс\");
                    if (!mainIsKns && hasKns)
                    {
                        foreignFiles.Add(uf);
                        continue;
                    }

                    bool isAuxPpr = (ext is ".dwg" or ".dxf") &&
                                    Regex.IsMatch(uName, @"(?<![А-ЯA-Z])(?:ППР|ОТС|ПОС|СТРОЙГЕНПЛАН|УЗЕЛ|СХЕМА_ПРОИЗВ)(?![А-ЯA-Z])", RegexOptions.IgnoreCase);
                    if (isAuxPpr)
                    {
                        pprAuxFiles.Add(uf);
                        continue;
                    }

                    mainFiles.Add(uf);
                }

                clusters.Add(new ProjectObjectCluster
                {
                    ClusterId = dominantCode,
                    ObjectTitle = folderObjectTitle,
                    DisplayName = $"Шифр {dominantCode} — {folderObjectTitle}",
                    RoleBadge = "🟢 Основной объект (в расчёт)",
                    IsSelected = true,
                    IsForeignObject = false,
                    FilePaths = mainFiles
                });

                if (pprAuxFiles.Count > 0)
                {
                    clusters.Add(new ProjectObjectCluster
                    {
                        ClusterId = "AUX_PPR",
                        DisplayName = "Вспомогательные схемы производства работ (ППР / ОТС)",
                        RoleBadge = "🟡 Вспомогательные схемы",
                        IsSelected = true,
                        IsForeignObject = false,
                        FilePaths = pprAuxFiles
                    });
                }

                if (foreignFiles.Count > 0)
                {
                    clusters.Add(new ProjectObjectCluster
                    {
                        ClusterId = "FOREIGN_TOPIC",
                        DisplayName = "Постороннее сооружение в папке (КНС / без шифра)",
                        RoleBadge = "🟠 Посторонний объект",
                        IsSelected = false,
                        IsForeignObject = true,
                        FilePaths = foreignFiles
                    });
                }

                foreach (var kv in realCodes.Skip(1))
                {
                    string foreignTitle = ExtractHumanObjectTitle(null, kv.Value);
                    clusters.Add(new ProjectObjectCluster
                    {
                        ClusterId = kv.Key,
                        DisplayName = $"Шифр {kv.Key} — {foreignTitle}",
                        RoleBadge = "🔴 Посторонний объект (чужой шифр)",
                        IsSelected = false,
                        IsForeignObject = true,
                        FilePaths = kv.Value
                    });
                }
            }
            else if (deduped.Count > 0)
            {
                clusters.Add(new ProjectObjectCluster
                {
                    ClusterId = "ALL",
                    ObjectTitle = folderObjectTitle,
                    DisplayName = $"Комплект документации — {folderObjectTitle}",
                    RoleBadge = "🟢 Основной объект (в расчёт)",
                    IsSelected = true,
                    IsForeignObject = false,
                    FilePaths = deduped
                });
            }

            try
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log(
                    "Подготовка фильтра",
                    $"Файлов: {deduped.Count}, групп: {clusters.Count}, время: {swBuild.ElapsedMilliseconds} мс");
            }
            catch { }

            return clusters;
        }

        private static string GetCachedOrExtractTitle(string? folderPath, List<string> files)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(folderPath))
                {
                    var map = ExpertNormCAD.Core.AppSettingsManager.Current.ObjectTitleByFolder;
                    foreach (var kv in map)
                    {
                        if (string.Equals(kv.Key, folderPath, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                            return kv.Value;
                    }
                }
            }
            catch { }

            string title = ExtractHumanObjectTitle(folderPath, files);

            try
            {
                if (!string.IsNullOrWhiteSpace(folderPath) && !string.IsNullOrWhiteSpace(title))
                {
                    var map = ExpertNormCAD.Core.AppSettingsManager.Current.ObjectTitleByFolder;
                    string? key = map.Keys.FirstOrDefault(k => string.Equals(k, folderPath, StringComparison.OrdinalIgnoreCase));
                    if (key != null) map.Remove(key);
                    map[folderPath] = title;
                    while (map.Count > 30) map.Remove(map.Keys.First());
                    ExpertNormCAD.Core.AppSettingsManager.Save();
                }
            }
            catch { }

            return title;
        }

        private static string ExtractHumanObjectTitle(string? folderPath, List<string> files)
        {
            var orderedCandidates = files
                .OrderBy(f =>
                {
                    string n = Path.GetFileName(f);
                    if (Regex.IsMatch(n, @"(?<![А-ЯA-Z])(?:ТЗ|Задание|Контракт|Договор)(?![А-ЯA-Z])", RegexOptions.IgnoreCase)) return 0;
                    if (Regex.IsMatch(n, @"(?<![А-ЯA-Z])ПЗ(?![А-ЯA-Z])", RegexOptions.IgnoreCase)) return 1;
                    if (Regex.IsMatch(n, @"(?<![А-ЯA-Z])(?:ПОС|ТКР|СМ|ИГИ)(?![А-ЯA-Z])", RegexOptions.IgnoreCase)) return 2;
                    return 3;
                })
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".pdf" or ".docx")
                .Where(f =>
                {
                    try { return new FileInfo(f).Length <= 40L * 1024 * 1024; }
                    catch { return false; }
                })
                .Take(3)
                .ToList();

            var swTitle = System.Diagnostics.Stopwatch.StartNew();

            foreach (var file in orderedCandidates)
            {
                // Жёсткий бюджет: не тратим на название больше 2 секунд
                if (swTitle.ElapsedMilliseconds > 2000) break;

                string firstPageText = ReadQuickFirstPageText(file);
                if (string.IsNullOrWhiteSpace(firstPageText)) continue;

                var mExplicit = Regex.Match(firstPageText,
                    @"(?:Наименование\s*объекта|Объект\s*капитального\s*строительства|Объект)\s*[:—-]\s*[«""]?([^\r\n»""]{12,180})",
                    RegexOptions.IgnoreCase);
                if (mExplicit.Success)
                {
                    string clean = Regex.Replace(mExplicit.Groups[1].Value, @"\s+", " ").Trim(' ', '.', ',', '"', '«', '»');
                    if (clean.Length >= 10)
                        return clean.Length > 95 ? clean[..95] + "…" : clean;
                }

                var mWorkType = Regex.Match(firstPageText,
                    @"((?:Капитальный\s+ремонт|Реконструкция|Строительство|Техническое\s+перевооружение|Благоустройство)\s+[^\r\n]{10,170})",
                    RegexOptions.IgnoreCase);
                if (mWorkType.Success)
                {
                    string clean = Regex.Replace(mWorkType.Groups[1].Value, @"\s+", " ").Trim(' ', '.', ',');
                    if (clean.Length >= 12)
                        return clean.Length > 95 ? clean[..95] + "…" : clean;
                }
            }

            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                string dirName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(dirName))
                    return dirName;
            }

            return "Наименование объекта не указано на титуле (только сканы)";
        }

        /// <summary>Быстрое чтение первых 2 страниц PDF или текста DOCX — без OCR.</summary>
        private static string ReadQuickFirstPageText(string filePath)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                if (ext == ".pdf")
                {
                    using var pdf = UglyToad.PdfPig.PdfDocument.Open(filePath);
                    int maxP = Math.Min(2, pdf.NumberOfPages);
                    var sb = new System.Text.StringBuilder();
                    for (int i = 1; i <= maxP; i++)
                        sb.AppendLine(pdf.GetPage(i).Text ?? string.Empty);
                    return sb.ToString();
                }
                if (ext == ".docx")
                {
                    using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(filePath, false);
                    return doc.MainDocumentPart?.Document?.Body?.InnerText ?? string.Empty;
                }
            }
            catch { }
            return string.Empty;
        }

        private static bool IsBasicJunkFile(string filePath)
        {
            string low = filePath.ToLowerInvariant();
            string name = Path.GetFileName(filePath).ToLowerInvariant();

            if (name.StartsWith("~$") || name.StartsWith(".~") || name.EndsWith(".bak") || name.EndsWith(".tmp"))
                return true;

            if (name.Contains("_recover") || name.Contains("без нуме") || name.Contains("без_нуме"))
                return true;

            if (low.Contains(@"\архив") || low.Contains(@"\старые") || low.Contains(@"\old") ||
                low.Contains(@"\backup") || low.Contains(@"\корзина") || low.Contains(@"\исходники"))
                return true;

            return false;
        
            // Собственные выходные файлы программы — не тома комплекта
            if (name.StartsWith("факты_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("сводный_отчет_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("пакет_пд_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("ведомость_исправлений_", StringComparison.OrdinalIgnoreCase))
                return true;
}
    }
}
