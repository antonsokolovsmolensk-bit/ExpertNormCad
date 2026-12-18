using ExpertNormCAD.Engines;
using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private void BtnConvert360Tool_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "🌐 Конвертер и импорт панорам 360° (Insta360 .insp → формат GoPro .jpg)",
                Width = 600,
                Height = 400,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = new SolidColorBrush(Color.FromRgb(22, 27, 36)),
                Foreground = Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(16) };

            sp.Children.Add(new TextBlock
            {
                Text = "1. Исходная папка или файлы съёмки Insta360 (.insp):",
                Foreground = Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var srcRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var tbSrc = new TextBox { Padding = new Thickness(6, 4, 6, 4), IsReadOnly = true };
            var tbDst = new TextBox { Padding = new Thickness(6, 4, 6, 4) };

            var btnPickFolder = new Button { Content = "📁 Папка...", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
            var btnPickFiles = new Button { Content = "🖼 Файлы...", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(btnPickFiles, Dock.Right);
            DockPanel.SetDock(btnPickFolder, Dock.Right);
            srcRow.Children.Add(btnPickFiles);
            srcRow.Children.Add(btnPickFolder);
            srcRow.Children.Add(tbSrc);
            sp.Children.Add(srcRow);

            var selectedInputs = new List<string>();
            var selectedTracks = new List<string>();

            btnPickFolder.Click += (_, _) =>
            {
                var fd = new OpenFolderDialog { Title = "Выберите папку со снимками Insta360 (.insp)" };
                if (fd.ShowDialog() == true)
                {
                    var all = Directory.EnumerateFiles(fd.FolderName, "*.*", SearchOption.AllDirectories).ToList();
                    selectedInputs.Clear();
                    selectedTracks.Clear();
                    selectedInputs.AddRange(all.Where(f =>
                        f.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)));
                    selectedTracks.AddRange(all.Where(f =>
                        f.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)));
                    tbSrc.Text = $"{fd.FolderName} (изображений: {selectedInputs.Count}, GPS-треков: {selectedTracks.Count})";
                    if (string.IsNullOrWhiteSpace(tbDst.Text))
                        tbDst.Text = Path.Combine(fd.FolderName, "GoPro_360_Export");
                }
            };

            btnPickFiles.Click += (_, _) =>
            {
                var ofd = new OpenFileDialog
                {
                    Title = "Выберите снимки Insta360 (.insp)",
                    Multiselect = true,
                    Filter = "Панорамы и GPS-треки (*.insp;*.jpg;*.jpeg;*.gpx;*.csv)|*.insp;*.jpg;*.jpeg;*.gpx;*.csv|Все файлы (*.*)|*.*"
                };
                if (ofd.ShowDialog() == true)
                {
                    selectedInputs.Clear();
                    selectedTracks.Clear();
                    selectedInputs.AddRange(ofd.FileNames.Where(f =>
                        f.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)));
                    selectedTracks.AddRange(ofd.FileNames.Where(f =>
                        f.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)));
                    tbSrc.Text = $"Изображений: {selectedInputs.Count}, GPS-треков: {selectedTracks.Count}";
                    if (string.IsNullOrWhiteSpace(tbDst.Text) && selectedInputs.Count > 0)
                        tbDst.Text = Path.Combine(Path.GetDirectoryName(selectedInputs[0]) ?? "", "GoPro_360_Export");
                }
            };

            sp.Children.Add(new TextBlock
            {
                Text = "2. Папка для сохранения на компьютере (куда экспортировать):",
                Foreground = Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var dstRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var btnPickDst = new Button { Content = "📂 Обзор...", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(btnPickDst, Dock.Right);
            dstRow.Children.Add(btnPickDst);
            dstRow.Children.Add(tbDst);
            sp.Children.Add(dstRow);

            btnPickDst.Click += (_, _) =>
            {
                var fd = new OpenFolderDialog { Title = "Куда сохранить панорамы формата GoPro" };
                if (fd.ShowDialog() == true) tbDst.Text = fd.FolderName;
            };

            sp.Children.Add(new TextBlock
            {
                Text = "3. Выходной формат:",
                Foreground = Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbFormat = new ComboBox { Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
            cmbFormat.Items.Add(new ComboBoxItem { Content = "Панорама GoPro MAX 360° (.jpg 2:1 с XMP GPano и GPS) — рекомендуется", Tag = "GOPRO", IsSelected = true });
            cmbFormat.Items.Add(new ComboBoxItem { Content = "Сферический JPEG 2:1 без XMP-заголовков (.jpg)", Tag = "PLAIN" });
            sp.Children.Add(cmbFormat);

            var chkOpenAfter = new CheckBox
            {
                Content = "Сразу загрузить в проект и открыть в просмотре 360°",
                IsChecked = false,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 0, 0, 12)
            };
            sp.Children.Add(chkOpenAfter);

            var txtProgress = new TextBlock { Text = "Выберите папку с .insp и нажмите «Перекодировать и сохранить».", Foreground = Brushes.Gold, Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(txtProgress);

            var btnRun = new Button
            {
                Content = "▶ Перекодировать и сохранить",
                Padding = new Thickness(14, 7, 14, 7),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            sp.Children.Add(btnRun);

            btnRun.Click += async (_, _) =>
            {
                if (selectedInputs.Count == 0)
                {
                    MessageBox.Show("Сначала выберите папку или файлы .insp.", "Конвертер 360°");
                    return;
                }

                string outDir = tbDst.Text.Trim();
                if (string.IsNullOrWhiteSpace(outDir))
                {
                    MessageBox.Show("Укажите папку для сохранения.", "Конвертер 360°");
                    return;
                }

                bool asGoPro = (cmbFormat.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "GOPRO";
                btnRun.IsEnabled = false;
                int processed = 0;
                var bag = new ConcurrentBag<string>();
                var failures = new ConcurrentBag<string>();
                var warnings = new ConcurrentBag<string>();
                IProgress<string> uiProgress = new Progress<string>(msg => txtProgress.Text = msg);

                await Task.Run(() =>
                {
                    foreach (string trackPath in selectedTracks)
                    {
                        try
                        {
                            var track = trackPath.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase)
                                ? GroundMediaEngine.ParseGpxTrack(trackPath)
                                : GroundMediaEngine.ParseCsvTrack(trackPath);
                            if (track != null && track.Samples.Count >= 2)
                            {
                                GroundMediaEngine.Tracks.RemoveAll(t =>
                                    string.Equals(t.SourceFilePath, track.SourceFilePath, StringComparison.OrdinalIgnoreCase));
                                GroundMediaEngine.Tracks.Add(track);
                            }
                            else
                            {
                                failures.Add($"{Path.GetFileName(trackPath)}: не удалось прочитать GPS-трек или в нём меньше двух точек.");
                            }
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"{Path.GetFileName(trackPath)}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }

                    Parallel.ForEach(
                        selectedInputs,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) },
                        src =>
                        {
                            try
                            {
                                string outJpg = Insta360ToGoProPanoConverter.ConvertInspToGoProJpg(src, outDir, asGoPro);
                                bag.Add(outJpg);
                                var exportedMeta = GroundMediaEngine.ReadPanoramaOrPhotoMetadata(outJpg, GroundMediaEngine.Tracks);
                                if (exportedMeta == null)
                                    warnings.Add($"{Path.GetFileName(src)}: JPG создан, но координаты не определены. Для геопривязанной сшивки нужен GPX/CSV с совпадающим временем либо GPS в исходном файле.");
                            }
                            catch (Exception ex)
                            {
                                failures.Add($"{Path.GetFileName(src)}: {ex.GetType().Name}: {ex.Message}");
                            }

                            int cur = System.Threading.Interlocked.Increment(ref processed);
                            uiProgress.Report($"Перекодировано {cur} из {selectedInputs.Count}...");
                        });
                });

                var exportedFiles = bag.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                btnRun.IsEnabled = true;
                txtProgress.Text = $"Готово! Сконвертировано: {exportedFiles.Count} из {selectedInputs.Count}; ошибок: {failures.Count}; без GPS: {warnings.Count}.";
                TxtCameralStatus.Text = $"Конвертация 360°: {exportedFiles.Count}/{selectedInputs.Count}; ошибок {failures.Count}; без GPS {warnings.Count}. Папка: {outDir}";
                if (!warnings.IsEmpty)
                {
                    string warningDetails = string.Join("\n", warnings.Take(12));
                    MessageBox.Show(
                        $"Файлы созданы, но у {warnings.Count} панорам не определены координаты. Они не попадут в геопривязанную сшивку до привязки треком.\n\n{warningDetails}",
                        "Панорамы без GPS",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                if (!failures.IsEmpty)
                {
                    string details = string.Join("\n", failures.Take(12));
                    MessageBox.Show(
                        $"Не удалось обработать {failures.Count} файлов. Первые ошибки:\n\n{details}",
                        "Ошибки конвертации Insta360",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                if (exportedFiles.Count > 0 && chkOpenAfter.IsChecked == true)
                {
                    GroundMediaEngine.ImportFilesAndFolders(exportedFiles, _project, null);
                    CameralCanvas?.InvalidateVisual();
                    dlg.Close();
                    GroundMediaEngine.OpenViewerWindow(this, _project, null, () => CameralCanvas?.InvalidateVisual());
                }
                else if (exportedFiles.Count > 0)
                {
                    MessageBox.Show($"Сконвертировано файлов: {exportedFiles.Count}\nПапка: {outDir}", "Экспорт 360° завершён");
                    try { Process.Start(new ProcessStartInfo(outDir) { UseShellExecute = true }); } catch { }
                }
            };

            dlg.Content = sp;
            dlg.ShowDialog();
        }
    }
}
