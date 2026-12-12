using ExpertNormCAD.Core;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

using Window = System.Windows.Window;

namespace ExpertNormCAD.Engines
{
    public sealed class WellPipeBranch
    {
        public string NetworkType { get; set; } = "Канализация (К1)";
        public double DiameterMm { get; set; } = 150;
        public string Material { get; set; } = "ПВХ / ПЭ";
        public double AzimuthDeg { get; set; }
        public double DepthFromLidM { get; set; } = 1.80;
        public string Status { get; set; } = "По чертежу (подтверждено)";
        public bool IsUnaccountedNew { get; set; }
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>
    /// Паспорт ревизии смотрового колодца: видео, схема шахты, автоподхват труб из чертежа,
    /// добавление неучтённых врезок, нанесение их на план МСК-25 и печать паспорта.
    /// </summary>
    public sealed partial class WellRevisionInspectorWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly FieldMediaItem _wellVideo;
        private readonly Action? _onSaved;
        private readonly double _wellE;
        private readonly double _wellN;
        private readonly double _lidElevationZ;

        private readonly MediaElement _player;
        private readonly SKElement _schemeCanvas;
        private readonly ObservableCollection<WellPipeBranch> _pipes = new();
        private readonly ObservableCollection<ExtractedWellFrame> _frames = new();
        private readonly DataGrid _gridPipes;
        private readonly ListBox _lstSnaps;
        private readonly TextBox _txtWellName;
        private readonly TextBox _txtLidZ;
        private readonly TextBox _txtCondition;
        private readonly TextBox _txtSnapCaption;
        private readonly System.Windows.Controls.Image _imgSnapPreview;
        private readonly CheckBox _chkAutoEnhance;

        private bool _isPlaying;
        private double _selectedAzimuthDeg = 90.0;

        public WellRevisionInspectorWindow(
            UnifiedProjectModel project,
            FieldMediaItem wellVideo,
            double groundElevationZ,
            Action? onSaved)
        {
            _project = project;
            _wellVideo = wellVideo;
            _onSaved = onSaved;

            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            _wellE = wellVideo.MskX + se;
            _wellN = wellVideo.MskY + sn;
            _lidElevationZ = groundElevationZ;

            Title = $"🕳 Паспорт ревизии колодца — {wellVideo.FileName} (МСК-25: E={_wellE:F2}; N={_wellN:F2})";
            Width = 1380;
            Height = 820;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(17, 21, 28));
            Foreground = Brushes.White;

            var root = new Grid { Margin = new Thickness(10) };
            // Видео слева ~45% крупнее, центр — компас и таблица, справа фото и экспорт
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.65, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.00, GridUnitType.Star) });

            // === ЛЕВАЯ КОЛОНКА: видеоплеер + автонарезка лучших кадров ===
            var leftDock = new DockPanel { Margin = new Thickness(0, 0, 8, 0) };
            var videoToolbar = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
            var btnPlay = new Button { Content = "⏯ Пуск/Пауза", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 5, 0) };
            var btnSnap = new Button { Content = "📸 Стоп-кадр + Улучшить", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 5, 0), Background = Brushes.RoyalBlue, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            var btnAutoCut = new Button { Content = "✨ Автоотбор 6 лучших кадров", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 5, 0), Background = Brushes.Teal, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            _chkAutoEnhance = new CheckBox { Content = "Автосвет (CLAHE)", IsChecked = true, Foreground = Brushes.LightGreen, VerticalAlignment = VerticalAlignment.Center };

            videoToolbar.Children.Add(btnPlay);
            videoToolbar.Children.Add(btnSnap);
            videoToolbar.Children.Add(btnAutoCut);
            videoToolbar.Children.Add(_chkAutoEnhance);

            // Скорость просмотра ревизии: 0.5x / 1x / 2x
            var wellSpeedPanel = new WrapPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var wellSpeedBtns = new List<Button>();

            foreach (double sp in new[] { 0.5, 1.0, 2.0 })
            {
                double localSp = sp;
                var btnSp = new Button
                {
                    Content = $"{localSp:0.##}×",
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(2, 0, 2, 0),
                    FontSize = 11,
                    Background = Math.Abs(localSp - 1.0) < 0.01 ? Brushes.RoyalBlue : Brushes.DimGray,
                    Foreground = Brushes.White
                };

                btnSp.Click += (_, _) =>
                {
                    try { _player.SpeedRatio = localSp; } catch { }

                    foreach (var b in wellSpeedBtns)
                        b.Background = Brushes.DimGray;
                    btnSp.Background = Brushes.RoyalBlue;
                };

                wellSpeedBtns.Add(btnSp);
                wellSpeedPanel.Children.Add(btnSp);
            }

            videoToolbar.Children.Add(wellSpeedPanel);

            var btnWellOpenExternal = new Button
            {
                Content = "↗ Внешний просмотр",
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(8, 0, 0, 0),
                Background = Brushes.SlateBlue,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                ToolTip = "Открыть исходное видео колодца в VLC / стандартном просмотрщике"
            };
            btnWellOpenExternal.Click += (_, _) =>
            {
                string path = _wellVideo?.FilePath ?? string.Empty;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось запустить внешнюю программу: {ex.Message}");
                }
            };
            videoToolbar.Children.Add(btnWellOpenExternal);
            DockPanel.SetDock(videoToolbar, Dock.Bottom);
            leftDock.Children.Add(videoToolbar);

            _player = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop,
                Stretch = Stretch.Uniform
            };
            _player.MediaOpened += (_, _) => { _player.Play(); _isPlaying = true; };

            // Зум видео колёсиком (1x - 8x)
            double wellVideoZoom = 1.0;
            var videoScale = new ScaleTransform(1.0, 1.0);
            _player.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            _player.RenderTransform = videoScale;

            var videoFrameBox = new Border
            {
                Background = Brushes.Black,
                ClipToBounds = true,
                Child = _player
            };

            videoFrameBox.MouseWheel += (_, ev) =>
            {
                wellVideoZoom = Math.Clamp(wellVideoZoom * (ev.Delta > 0 ? 1.2 : 0.85), 1.0, 8.0);
                videoScale.ScaleX = wellVideoZoom;
                videoScale.ScaleY = wellVideoZoom;
                ev.Handled = true;
            };

            leftDock.Children.Add(videoFrameBox);

            // Сплошная синяя полоса перемотки + счётчик времени
            var seekBarDock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 6, 0, 4) };

            var txtWellTime = new TextBlock
            {
                Text = "00:00 / 00:00",
                Foreground = Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(txtWellTime, Dock.Right);
            seekBarDock.Children.Add(txtWellTime);

            var blueSeekBar = new ProgressBar
            {
                Height = 12,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            void SeekFromMouse(System.Windows.Input.MouseEventArgs ev)
            {
                if (!_player.NaturalDuration.HasTimeSpan) return;

                double ratio = Math.Clamp(ev.GetPosition(blueSeekBar).X / Math.Max(1.0, blueSeekBar.ActualWidth), 0.0, 1.0);
                double totalSec = _player.NaturalDuration.TimeSpan.TotalSeconds;
                blueSeekBar.Value = ratio * 100.0;
                try { _player.Position = TimeSpan.FromSeconds(ratio * totalSec); } catch { }
            }

            blueSeekBar.MouseLeftButtonDown += (_, ev) => SeekFromMouse(ev);
            blueSeekBar.MouseMove += (_, ev) =>
            {
                if (ev.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
                    SeekFromMouse(ev);
            };

            seekBarDock.Children.Add(blueSeekBar);

            var wellTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            wellTimer.Tick += (_, _) =>
            {
                try
                {
                    if (!_player.NaturalDuration.HasTimeSpan) return;

                    var dur = _player.NaturalDuration.TimeSpan;
                    var pos = _player.Position;

                    if (dur.TotalSeconds > 0.1)
                        blueSeekBar.Value = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds * 100.0, 0.0, 100.0);

                    txtWellTime.Text = $"{pos:hh\\:mm\\:ss} / {dur:hh\\:mm\\:ss}";
                }
                catch { }
            };
            wellTimer.Start();
            Closed += (_, _) => wellTimer.Stop();

            DockPanel.SetDock(seekBarDock, Dock.Bottom);
            leftDock.Children.Add(seekBarDock);

            Grid.SetColumn(leftDock, 0);
            root.Children.Add(leftDock);

            // === ЦЕНТРАЛЬНАЯ КОЛОНКА: схема шахты (вид сверху) ===
            var centerDock = new DockPanel { Margin = new Thickness(0, 0, 8, 0) };
            var topMeta = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            topMeta.Children.Add(new TextBlock
            {
                Text = "ПАСПОРТ И СХЕМА ШАХТЫ (клик по кругу = угол врезки)",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold
            });

            var rowId = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
            rowId.Children.Add(new TextBlock { Text = "Колодец №:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            _txtWellName = new TextBox { Text = Path.GetFileNameWithoutExtension(wellVideo.FileName), Width = 120, Margin = new Thickness(0, 0, 10, 0) };
            rowId.Children.Add(_txtWellName);
            rowId.Children.Add(new TextBlock { Text = "Z крышки, м:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            _txtLidZ = new TextBox { Text = _lidElevationZ.ToString("F2", CultureInfo.InvariantCulture), Width = 75 };
            rowId.Children.Add(_txtLidZ);
            topMeta.Children.Add(rowId);

            _txtCondition = new TextBox { Text = "Состояние: сухой, люк на месте, скобы в наличии", Margin = new Thickness(0, 0, 0, 4) };
            topMeta.Children.Add(_txtCondition);
            DockPanel.SetDock(topMeta, Dock.Top);
            centerDock.Children.Add(topMeta);

            var btnAddPipe = new Button
            {
                Content = "➕ Добавить неучтённую трубу / связь по выбранному углу",
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 6, 0, 0),
                Background = Brushes.DarkOrange,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            DockPanel.SetDock(btnAddPipe, Dock.Bottom);
            centerDock.Children.Add(btnAddPipe);

            _schemeCanvas = new SKElement { Height = 240, MinHeight = 200 };
            _schemeCanvas.PaintSurface += SchemeCanvas_PaintSurface;
            _schemeCanvas.MouseLeftButtonDown += SchemeCanvas_MouseDown;
            centerDock.Children.Add(_schemeCanvas);

            Grid.SetColumn(centerDock, 1);
            root.Children.Add(centerDock);

            // === ПРАВАЯ КОЛОНКА: таблица труб + кадры ===
            var rightGrid = new Grid();
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.1, GridUnitType.Star) });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _gridPipes = new DataGrid
            {
                ItemsSource = _pipes,
                AutoGenerateColumns = false,
                CanUserAddRows = true,
                Background = new SolidColorBrush(Color.FromRgb(26, 32, 44)),
                Foreground = Brushes.White,
                RowBackground = new SolidColorBrush(Color.FromRgb(26, 32, 44)),
                AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(34, 41, 56))
            };
            _gridPipes.Columns.Add(new DataGridTextColumn { Header = "Сеть", Binding = new Binding("NetworkType"), Width = 135 });
            _gridPipes.Columns.Add(new DataGridTextColumn { Header = "Ø, мм", Binding = new Binding("DiameterMm"), Width = 55 });
            _gridPipes.Columns.Add(new DataGridTextColumn { Header = "Азимут°", Binding = new Binding("AzimuthDeg"), Width = 60 });
            _gridPipes.Columns.Add(new DataGridTextColumn { Header = "Глуб., м", Binding = new Binding("DepthFromLidM"), Width = 60 });
            _gridPipes.Columns.Add(new DataGridTextColumn { Header = "Статус / Факт", Binding = new Binding("Status"), Width = 140 });
            _gridPipes.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(() => _schemeCanvas.InvalidateVisual());
            Grid.SetRow(_gridPipes, 0);
            rightGrid.Children.Add(_gridPipes);

            var snapsDock = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            _txtSnapCaption = new TextBox { Text = "Подпись к выбранному снимку колодца", Margin = new Thickness(0, 4, 0, 0) };
            _txtSnapCaption.TextChanged += (_, _) =>
            {
                if (_lstSnaps.SelectedItem is ExtractedWellFrame ef) ef.Caption = _txtSnapCaption.Text;
            };
            DockPanel.SetDock(_txtSnapCaption, Dock.Bottom);
            snapsDock.Children.Add(_txtSnapCaption);

            _lstSnaps = new ListBox
            {
                ItemsSource = _frames,
                DisplayMemberPath = "Caption",
                Background = new SolidColorBrush(Color.FromRgb(26, 32, 44)),
                Foreground = Brushes.LightCyan
            };
            _lstSnaps.SelectionChanged += (_, _) =>
            {
                if (_lstSnaps.SelectedItem is ExtractedWellFrame ef)
                {
                    _txtSnapCaption.Text = ef.Caption;

                    if (File.Exists(ef.ImagePath))
                    {
                        try
                        {
                            var bi = new System.Windows.Media.Imaging.BitmapImage();
                            bi.BeginInit();
                            bi.UriSource = new Uri(ef.ImagePath, UriKind.Absolute);
                            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                            bi.EndInit();
                            _imgSnapPreview.Source = bi;
                        }
                        catch { }
                    }
                }
            };

            var snapTools = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
            var btnAddManualPhoto = new Button
            {
                Content = "📂 Добавить фото вручную...",
                Padding = new Thickness(8, 3, 8, 3),
                Background = Brushes.DimGray,
                Foreground = Brushes.White
            };
            btnAddManualPhoto.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Выберите фото ревизии колодца",
                    Filter = "Изображения (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png",
                    Multiselect = true
                };
                if (dlg.ShowDialog() != true) return;

                foreach (var file in dlg.FileNames)
                {
                    var item = new ExtractedWellFrame
                    {
                        ImagePath = file,
                        Caption = $"Фото ревизии: {Path.GetFileNameWithoutExtension(file)}"
                    };
                    _frames.Add(item);
                    _lstSnaps.SelectedItem = item;
                }
            };
            var btnCaptureFrame = new Button
            {
                Content = "📸 Стоп-кадр с видео",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 4),
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            btnCaptureFrame.Click += (_, _) => CaptureAndEnhanceCurrentVideoFrame();

            var btnRemovePhoto = new Button
            {
                Content = "🗑 Удалить фото",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 4),
                Background = Brushes.DarkRed,
                Foreground = Brushes.White
            };
            btnRemovePhoto.Click += (_, _) =>
            {
                if (_lstSnaps.SelectedItem is not ExtractedWellFrame sel)
                {
                    MessageBox.Show("Выберите снимок в списке справа, который нужно удалить.", "Ревизия колодца");
                    return;
                }

                _frames.Remove(sel);
                _imgSnapPreview.Source = null;
                _txtSnapCaption.Text = string.Empty;

                if (_frames.Count > 0)
                    _lstSnaps.SelectedIndex = 0;
            };

            snapTools.Children.Add(btnCaptureFrame);
            snapTools.Children.Add(btnRemovePhoto);
            snapTools.Children.Add(btnAddManualPhoto);
            DockPanel.SetDock(snapTools, Dock.Top);
            snapsDock.Children.Add(snapTools);

            _imgSnapPreview = new System.Windows.Controls.Image
            {
                Height = 135,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 4, 0, 4)
            };
            DockPanel.SetDock(_imgSnapPreview, Dock.Bottom);
            snapsDock.Children.Add(_imgSnapPreview);

            snapsDock.Children.Add(_lstSnaps);
            Grid.SetRow(snapsDock, 1);
            rightGrid.Children.Add(snapsDock);

            var bottomBtns = new WrapPanel();
            var btnSaveToCad = new Button { Content = "💾 Сохранить в проект + нанести сети на чертёж", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 6, 0), Background = Brushes.SeaGreen, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            var btnPrintDocx = new Button { Content = "🖨 Паспорт / Печать (.docx)", Padding = new Thickness(10, 6, 10, 6), Background = Brushes.MediumPurple, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            bottomBtns.Children.Add(btnSaveToCad);
            bottomBtns.Children.Add(btnPrintDocx);
            Grid.SetRow(bottomBtns, 2);
            rightGrid.Children.Add(bottomBtns);
            Grid.SetColumn(rightGrid, 2);
            root.Children.Add(rightGrid);

            Content = root;

            btnPlay.Click += (_, _) =>
            {
                if (_isPlaying) { _player.Pause(); _isPlaying = false; }
                else { _player.Play(); _isPlaying = true; }
            };
            btnSnap.Click += (_, _) => CaptureAndEnhanceCurrentVideoFrame();

            // Пошаговый алгоритм через «Помогатор»: подсветка следующего действия
            btnAutoCut.Click += async (_, _) =>
            {
                await RunAutoExtractBestFramesAsync();
                UiSpotlightHighlighter.Highlight(
                    btnAddPipe,
                    "Проверьте трубы в таблице; если есть неучтённый кабель/труба — кликните угол на круге и нажмите «➕ Добавить»",
                    null);
            };

            btnAddPipe.Click += (_, _) =>
            {
                ShowAddUnaccountedPipeDialog();
                UiSpotlightHighlighter.Highlight(
                    btnSaveToCad,
                    "Нажмите «💾 Сохранить в проект», чтобы нанести неучтённые ветки на чертёж МСК-25",
                    null);
            };

            btnSaveToCad.Click += (_, _) =>
            {
                SaveWellRevisionToProject();
                UiSpotlightHighlighter.Highlight(
                    btnPrintDocx,
                    "Данные нанесены на план! Нажмите «🖨 Паспорт (.docx)» для печати карточки обследования колодца",
                    null);
            };

            btnPrintDocx.Click += (_, _) => ExportAndPrintWellPassport();

            UiSpotlightHighlighter.Highlight(
                btnAutoCut,
                "Шаг 1: Нажмите «✨ Автоотбор 6 лучших кадров» (улучшение света CLAHE) или кликните по схеме шахты, чтобы задать угол новой врезки",
                null);

            AutoDetectDrawingPipesAtWell();

            if (File.Exists(wellVideo.FilePath))
            {
                _player.Source = new Uri(wellVideo.FilePath, UriKind.Absolute);
                _player.Play();
                _isPlaying = true;
            }
        }
    }
}
