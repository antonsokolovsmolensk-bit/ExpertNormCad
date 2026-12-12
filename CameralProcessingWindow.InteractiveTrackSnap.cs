using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private enum TrackVerifyState { Off, DrawingTrack, VerifyingPoints, RelocatingCurrentPoint }

        private TrackVerifyState _trackVerifyState = TrackVerifyState.Off;
        private readonly List<(double X, double Y)> _customUserTrack = new();
        private double[] _trackCumDist = Array.Empty<double>();
        private double _trackTotalLen;
        private List<FieldMediaItem> _verifyBatch = new();
        private int _verifyIndex;
        private bool _blinkPhase;
        private DispatcherTimer? _blinkTimer;
        private Window? _verifyPreviewPopup;
        private Image? _verifyPreviewImage;
        private TextBlock? _verifyPreviewCaption;

        private void InitInteractiveTrackSnapTool()
        {
            if (BtnCamClearTracks?.Parent is Panel panel)
            {
                var btn = new Button
                {
                    Name = "BtnDrawTrackAndVerify",
                    Content = "🧭 Трек + авторазнос фото",
                    Background = new SolidColorBrush(Color.FromRgb(14, 116, 144)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Нарисовать трек, расставить фото с привязкой машинного зрения и проверить пошагово"
                };
                btn.Click += BtnDrawTrackAndVerify_Click;

                int idx = panel.Children.IndexOf(BtnCamClearTracks);
                panel.Children.Insert(Math.Max(0, idx), btn);
            }
        }

        private void SetProminentTrackHint(string text, bool isAlert = false)
        {
            TxtCameralStatus.Text = text;
            if (TxtStepHint != null)
            {
                TxtStepHint.Text = text;
                TxtStepHint.Foreground = isAlert ? Brushes.Gold : Brushes.LightCyan;
            }
            if (BdStepHint != null)
            {
                BdStepHint.BorderBrush = isAlert ? Brushes.Gold : Brushes.DeepSkyBlue;
                BdStepHint.BorderThickness = new Thickness(1.6);
            }
        }

        private void BtnDrawTrackAndVerify_Click(object sender, RoutedEventArgs e)
        {
            if (_trackVerifyState != TrackVerifyState.Off)
            {
                bool shouldSave = _trackVerifyState != TrackVerifyState.DrawingTrack;
                StopTrackVerificationMode("Режим проверки трека завершён.", shouldSave);
                return;
            }

            var groups = FieldMediaEngine.LoadedMedia
                .Where(m => File.Exists(m.FilePath))
                .GroupBy(m => Path.GetDirectoryName(m.FilePath) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Folder = g.Key,
                    Title = Path.GetFileName(g.Key),
                    Items = g.OrderBy(x => x.CapturedAt).ThenBy(x => x.FileName, StringComparer.OrdinalIgnoreCase).ToList()
                })
                .OrderByDescending(x => x.Items.Count)
                .ToList();

            if (groups.Count == 0)
            {
                MessageBox.Show("В проекте не найдено снимков для расстановки по треку.", "Трек + авторазнос");
                return;
            }

            if (groups.Count == 1)
            {
                _verifyBatch = groups[0].Items;
            }
            else
            {
                var dlg = new Window
                {
                    Title = "🧭 Выберите серию снимков для расстановки по треку",
                    Width = 560, Height = 320,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    Background = new SolidColorBrush(Color.FromRgb(22, 26, 34)),
                    Foreground = Brushes.White
                };
                var root = new DockPanel { Margin = new Thickness(12) };
                var list = new ListBox
                {
                    Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)),
                    Foreground = Brushes.White
                };
                foreach (var g in groups)
                    list.Items.Add(new ListBoxItem { Content = $"📁 {g.Title} ({g.Items.Count} кадров) — {g.Folder}", Tag = g.Items });
                list.SelectedIndex = 0;

                var ok = new Button
                {
                    Content = "✏ Нарисовать трек на карте →",
                    Padding = new Thickness(12, 6, 12, 6),
                    Margin = new Thickness(0, 8, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = Brushes.SeaGreen,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold
                };
                ok.Click += (_, _) =>
                {
                    if (list.SelectedItem is ListBoxItem li && li.Tag is List<FieldMediaItem> b)
                    {
                        _verifyBatch = b;
                        dlg.DialogResult = true;
                    }
                };
                DockPanel.SetDock(ok, Dock.Bottom);
                root.Children.Add(ok);
                root.Children.Add(list);
                dlg.Content = root;
                if (dlg.ShowDialog() != true) return;
            }

            _customUserTrack.Clear();
            _draftPts.Clear();
            _trackVerifyState = TrackVerifyState.DrawingTrack;
            SetProminentTrackHint($"ШАГ 1: Нарисуйте трек ({_verifyBatch.Count} кадров) — кликайте ЛКМ по поворотам дороги, ПКМ — завершить и запустить машинное зрение.", true);
            CameralCanvas.InvalidateVisual();
        }
        private bool HandleInteractiveTrackMouseUp(double wx, double wy, MouseButton button, int clickCount)
        {
            if (_trackVerifyState == TrackVerifyState.Off) return false;

            if (_trackVerifyState == TrackVerifyState.DrawingTrack)
            {
                if (button == MouseButton.Left)
                {
                    _customUserTrack.Add((wx, wy));
                    _draftPts.Clear();
                    _draftPts.AddRange(_customUserTrack);
                    SetProminentTrackHint($"Точек трека: {_customUserTrack.Count}. ЛКМ — добавить поворот, ПКМ — закончить трек и расставить фото.", true);
                    CameralCanvas.InvalidateVisual();
                    return true;
                }

                if (button == MouseButton.Right)
                {
                    if (_customUserTrack.Count < 2)
                    {
                        SetProminentTrackHint("Укажите минимум 2 точки трека (начало и конец маршрута).", true);
                        return true;
                    }

                    string visionReport = AutoDistributeWithVisionAndTrack(_verifyBatch, _customUserTrack);
                    _draftPts.Clear();
                    StartPointByPointVerification(visionReport);
                    return true;
                }
            }

            if (_trackVerifyState == TrackVerifyState.VerifyingPoints &&
                button == MouseButton.Left && clickCount >= 2 && _verifyIndex < _verifyBatch.Count)
            {
                var cur = _verifyBatch[_verifyIndex];
                var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
                double rx = wx - (cur.MskX + se), ry = wy - (cur.MskY + sn);
                double distM = Math.Sqrt(rx * rx + ry * ry);
                if (distM <= 18.0 / Math.Max(0.15, _zoom))
                {
                    _trackVerifyState = TrackVerifyState.RelocatingCurrentPoint;
                    SetProminentTrackHint($"ПРАВКА КАДРА {_verifyIndex + 1}/{_verifyBatch.Count}: кликните 1 раз ЛКМ в нужное место на треке (хвост пересчитается строго по вашему треку).", true);
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }

            if (_trackVerifyState == TrackVerifyState.RelocatingCurrentPoint && button == MouseButton.Left)
            {
                if (_verifyIndex < _verifyBatch.Count)
                {
                    var cur = _verifyBatch[_verifyIndex];
                    var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
                    cur.MskX = wx - se;
                    cur.MskY = wy - sn;

                    var pano = GroundMediaEngine.Panoramas.FirstOrDefault(p =>
                        string.Equals(p.FilePath, cur.FilePath, StringComparison.OrdinalIgnoreCase));
                    if (pano != null) { pano.MskE = wx; pano.MskN = wy; }

                    // Пересчитываем оставшиеся кадры СТРОГО по дуге нарисованного трека _customUserTrack
                    RealignRemainingAlongUserTrack(_verifyIndex, wx, wy);
                }

                _trackVerifyState = TrackVerifyState.VerifyingPoints;
                AdvanceToNextVerifyPoint();
                return true;
            }

            return false;
        }

        private bool HandleInteractiveTrackKeyDown(Key key)
        {
            if (_trackVerifyState == TrackVerifyState.Off) return false;

            if (_trackVerifyState == TrackVerifyState.VerifyingPoints || _trackVerifyState == TrackVerifyState.RelocatingCurrentPoint)
            {
                if (key == Key.Right || key == Key.Down)
                {
                    _trackVerifyState = TrackVerifyState.VerifyingPoints;
                    AdvanceToNextVerifyPoint();
                    return true;
                }
                if (key == Key.Left || key == Key.Up)
                {
                    _trackVerifyState = TrackVerifyState.VerifyingPoints;
                    if (_verifyIndex > 0) _verifyIndex--;
                    ShowCurrentVerifyPointAndPhoto();
                    return true;
                }
                if (key == Key.Enter)
                {
                    StopTrackVerificationMode($"Принято всё сразу ({_verifyBatch.Count} кадров)!", saveToDisk: true);
                    _onProjectUpdated?.Invoke();
                    return true;
                }
            }

            if (key == Key.Escape)
            {
                bool shouldSave = _trackVerifyState != TrackVerifyState.DrawingTrack;
                StopTrackVerificationMode("Проверка трека завершена.", shouldSave);
                return true;
            }

            return false;
        }

        private void BuildTrackArcMetrics(List<(double X, double Y)> route)
        {
            _trackCumDist = new double[route.Count];
            _trackTotalLen = 0.0;
            for (int i = 1; i < route.Count; i++)
            {
                double dx = route[i].X - route[i - 1].X, dy = route[i].Y - route[i - 1].Y;
                _trackTotalLen += Math.Sqrt(dx * dx + dy * dy);
                _trackCumDist[i] = _trackTotalLen;
            }
        }

        private (double X, double Y, double AzDeg) SamplePointOnUserTrack(double distAlongTrack)
        {
            if (_customUserTrack.Count == 0) return (0, 0, 0);
            if (_customUserTrack.Count == 1 || _trackTotalLen < 1e-4)
                return (_customUserTrack[0].X, _customUserTrack[0].Y, 0);

            double d = Math.Clamp(distAlongTrack, 0.0, _trackTotalLen);
            int seg = 1;
            while (seg < _customUserTrack.Count - 1 && _trackCumDist[seg] < d) seg++;

            double s0 = _trackCumDist[seg - 1];
            double segLen = Math.Max(1e-6, _trackCumDist[seg] - s0);
            double lt = Math.Clamp((d - s0) / segLen, 0.0, 1.0);

            var p0 = _customUserTrack[seg - 1];
            var p1 = _customUserTrack[seg];
            double az = (Math.Atan2(p1.X - p0.X, p1.Y - p0.Y) * 180.0 / Math.PI + 360.0) % 360.0;
            return (p0.X + (p1.X - p0.X) * lt, p0.Y + (p1.Y - p0.Y) * lt, az);
        }

        private double ProjectWorldPointToTrackDistance(double wx, double wy)
        {
            if (_customUserTrack.Count < 2) return 0.0;
            double bestDistSq = double.MaxValue;
            double bestAlong = 0.0;

            for (int i = 1; i < _customUserTrack.Count; i++)
            {
                var a = _customUserTrack[i - 1];
                var b = _customUserTrack[i];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len2 = dx * dx + dy * dy;
                double t = len2 < 1e-8 ? 0.0 : Math.Clamp(((wx - a.X) * dx + (wy - a.Y) * dy) / len2, 0.0, 1.0);
                double px = a.X + t * dx, py = a.Y + t * dy;
                double dSq = (wx - px) * (wx - px) + (wy - py) * (wy - py);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestAlong = _trackCumDist[i - 1] + t * Math.Sqrt(len2);
                }
            }
            return bestAlong;
        }

        private string AutoDistributeWithVisionAndTrack(List<FieldMediaItem> batch, List<(double X, double Y)> route)
        {
            BuildTrackArcMetrics(route);
            if (_trackTotalLen < 0.2) return "Слишком короткий трек.";

            if (PhotogrammetryEngine.DxfControlPoints.Count == 0 && _project.CadEntities.Count > 0)
                PhotogrammetryEngine.ExtractDxfControlPoints(_project);
            if (CameralVisionEngine.SurveyPoints.Count == 0 && _project.CadEntities.Count > 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            bool hasSatelliteOrOrtho = GeoAndRasterEngine.IsSatelliteEnabled || _project.Orthophotos.Any(o => o.IsVisible);
            int dxfSnappedCount = 0;
            int satSnappedCount = 0;
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;

            for (int i = 0; i < batch.Count; i++)
            {
                double ratio = batch.Count == 1 ? 0.0 : (double)i / (batch.Count - 1);
                var pt = SamplePointOnUserTrack(ratio * _trackTotalLen);
                double wx = pt.X, wy = pt.Y;

                // 1. Приоритет: характерные ориентиры DXF (люки, опоры, углы) в коридоре ±2.0 м
                double bestDxfDist = 2.0;
                (double X, double Y)? bestAnchor = null;
                foreach (var gcp in PhotogrammetryEngine.DxfControlPoints)
                {
                    double d = Math.Sqrt((gcp.E - wx) * (gcp.E - wx) + (gcp.N - wy) * (gcp.N - wy));
                    if (d < bestDxfDist) { bestDxfDist = d; bestAnchor = (gcp.E, gcp.N); }
                }

                if (bestAnchor.HasValue)
                {
                    double projAlong = ProjectWorldPointToTrackDistance(bestAnchor.Value.X, bestAnchor.Value.Y);
                    var onTrack = SamplePointOnUserTrack(projAlong);
                    wx = onTrack.X;
                    wy = onTrack.Y;
                    dxfSnappedCount++;
                }
                else if (hasSatelliteOrOrtho)
                {
                    // 2. Машинное зрение по космоснимку / ортофото (с учётом выполненного сдвига спутника):
                    // ищем максимальный градиент яркости покрытия (кромка асфальта/бордюр/разметка) вдоль оси трека ±2.0 м
                    double baseAlong = ratio * _trackTotalLen;
                    double rad = pt.AzDeg * Math.PI / 180.0;
                    double ux = Math.Sin(rad), uy = Math.Cos(rad);
                    double nx = -uy, ny = ux;

                    double bestGrad = 32.0; // порог контраста покрытия
                    double bestAlong = baseAlong;

                    for (double dAlong = -2.0; dAlong <= 2.0; dAlong += 0.4)
                    {
                        var samplePt = SamplePointOnUserTrack(baseAlong + dAlong);
                        var cL = GeoAndRasterEngine.SampleTerrainColorAtMsk25(samplePt.X - nx * 0.45, samplePt.Y - ny * 0.45, _project.Orthophotos);
                        var cR = GeoAndRasterEngine.SampleTerrainColorAtMsk25(samplePt.X + nx * 0.45, samplePt.Y + ny * 0.45, _project.Orthophotos);
                        if (!cL.HasValue || !cR.HasValue) continue;

                        double grad = Math.Abs(cL.Value.Red - cR.Value.Red) +
                                      Math.Abs(cL.Value.Green - cR.Value.Green) +
                                      Math.Abs(cL.Value.Blue - cR.Value.Blue);
                        if (grad > bestGrad)
                        {
                            bestGrad = grad;
                            bestAlong = baseAlong + dAlong;
                        }
                    }

                    if (Math.Abs(bestAlong - baseAlong) > 0.1)
                    {
                        var satPt = SamplePointOnUserTrack(bestAlong);
                        wx = satPt.X;
                        wy = satPt.Y;
                        satSnappedCount++;
                    }
                }

                batch[i].MskX = wx - se;
                batch[i].MskY = wy - sn;
                batch[i].HeadingDeg = pt.AzDeg;

                var pano = GroundMediaEngine.Panoramas.FirstOrDefault(p =>
                    string.Equals(p.FilePath, batch[i].FilePath, StringComparison.OrdinalIgnoreCase));
                if (pano != null) { pano.MskE = wx; pano.MskN = wy; pano.PoseHeadingDeg = pt.AzDeg; }
            }

            if (hasSatelliteOrOrtho)
                return $"Машинное зрение (Космос + DXF): по космоснимку {satSnappedCount} шт., по DXF {dxfSnappedCount} шт. из {batch.Count}";

            return $"Машинное зрение (DXF / очерёдность): привязано {dxfSnappedCount} из {batch.Count} кадров";
        }

        private void RealignRemainingAlongUserTrack(int movedIdx, double newWx, double newWy)
        {
            int remCount = _verifyBatch.Count - 1 - movedIdx;
            if (remCount <= 0 || _customUserTrack.Count < 2) return;

            double startAlong = ProjectWorldPointToTrackDistance(newWx, newWy);
            double remLen = Math.Max(0.0, _trackTotalLen - startAlong);
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;

            for (int k = 1; k <= remCount; k++)
            {
                double dist = startAlong + remLen * ((double)k / remCount);
                var pt = SamplePointOnUserTrack(dist);
                var item = _verifyBatch[movedIdx + k];
                item.MskX = pt.X - se;
                item.MskY = pt.Y - sn;
                item.HeadingDeg = pt.AzDeg;

                var pano = GroundMediaEngine.Panoramas.FirstOrDefault(p =>
                    string.Equals(p.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase));
                if (pano != null) { pano.MskE = pt.X; pano.MskN = pt.Y; pano.PoseHeadingDeg = pt.AzDeg; }
            }
        }

        private void StartPointByPointVerification(string visionSummary)
        {
            _verifyIndex = 0;
            _trackVerifyState = TrackVerifyState.VerifyingPoints;
            _blinkTimer?.Stop();
            _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
            _blinkTimer.Tick += (_, _) => { _blinkPhase = !_blinkPhase; CameralCanvas.InvalidateVisual(); };
            _blinkTimer.Start();
            ShowCurrentVerifyPointAndPhoto(visionSummary);
        }

        private void AdvanceToNextVerifyPoint()
        {
            _verifyIndex++;
            if (_verifyIndex >= _verifyBatch.Count)
            {
                StopTrackVerificationMode($"Готово! Все {_verifyBatch.Count} кадров расставлены и сохранены.", saveToDisk: true);
                _onProjectUpdated?.Invoke();
                return;
            }
            ShowCurrentVerifyPointAndPhoto();
        }

        private void ShowCurrentVerifyPointAndPhoto(string? prefixBanner = null)
        {
            if (_verifyIndex < 0 || _verifyIndex >= _verifyBatch.Count) return;
            var cur = _verifyBatch[_verifyIndex];
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            double wx = cur.MskX + se, wy = cur.MskY + sn;

            FieldMediaEngine.SetActiveMediaSelection(cur.FilePath, cur.CapturedAt);

            double w = CameralCanvas.ActualWidth, h = CameralCanvas.ActualHeight;
            if (w > 0 && h > 0)
            {
                var sp = WorldToScreen(wx, wy);
                if (sp.SX < 80 || sp.SX > w - 80 || sp.SY < 80 || sp.SY > h - 80)
                {
                    _panX = (float)(w * 0.5 - wx * _zoom);
                    _panY = (float)(h * 0.5 + wy * _zoom);
                }
            }

            string prefix = string.IsNullOrWhiteSpace(prefixBanner) ? "" : $"{prefixBanner} | ";
            SetProminentTrackHint($"{prefix}Кадр {_verifyIndex + 1}/{_verifyBatch.Count}: [→] принять и дальше | [←] назад | [2×ЛКМ по мигающей точке → 1×ЛКМ] подвинуть | [Enter] принять всё и сохранить", false);
            OpenOrUpdateVerifyPhotoPopup(cur);
            _sceneCacheDirty = true;
            CameralCanvas.InvalidateVisual();
        }

        private void OpenOrUpdateVerifyPhotoPopup(FieldMediaItem item)
        {
            if (_verifyPreviewPopup == null || !_verifyPreviewPopup.IsVisible)
            {
                _verifyPreviewImage = new Image { Stretch = Stretch.Uniform };
                _verifyPreviewCaption = new TextBlock
                {
                    Foreground = Brushes.LightCyan,
                    FontSize = 11.5,
                    Padding = new Thickness(8, 5, 8, 5),
                    Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                    TextWrapping = TextWrapping.Wrap
                };

                var dock = new DockPanel();
                DockPanel.SetDock(_verifyPreviewCaption, Dock.Bottom);
                dock.Children.Add(_verifyPreviewCaption);
                dock.Children.Add(_verifyPreviewImage);

                _verifyPreviewPopup = new Window
                {
                    Title = "📷 Проверка привязки кадра к треку",
                    Width = 440, Height = 295,
                    Left = Left + 20, Top = Top + Height - 335,
                    Owner = this, ShowActivated = false,
                    Background = Brushes.Black, Content = dock
                };

                _verifyPreviewPopup.PreviewKeyDown += (_, ke) =>
                {
                    if (HandleInteractiveTrackKeyDown(ke.Key)) ke.Handled = true;
                };

                _verifyPreviewPopup.Show();
            }

            if (_verifyPreviewCaption != null)
                _verifyPreviewCaption.Text = $"Кадр {_verifyIndex + 1} из {_verifyBatch.Count}: {item.FileName}\n[→] — принять и дальше | [←] — назад | [Enter] — принять всё и сохранить";

            if (_verifyPreviewImage != null && File.Exists(item.FilePath))
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(item.FilePath, UriKind.Absolute);
                    bi.DecodePixelWidth = 800;
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    _verifyPreviewImage.Source = bi;
                }
                catch { }
            }
        }

        private void StopTrackVerificationMode(string statusMessage, bool saveToDisk = true)
        {
            _trackVerifyState = TrackVerifyState.Off;
            _blinkTimer?.Stop();
            _blinkTimer = null;
            _customUserTrack.Clear();
            _draftPts.Clear();

            try { _verifyPreviewPopup?.Close(); } catch { }
            _verifyPreviewPopup = null;

            if (saveToDisk && _verifyBatch.Count > 0)
            {
                int savedCount = SaveBatchCoordinatesToDisk(_verifyBatch);
                statusMessage += $" Координаты сохранены ({savedCount} файлов + кэш трека).";
            }

            if (BdStepHint != null)
            {
                BdStepHint.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
                BdStepHint.BorderThickness = new Thickness(1);
            }
            if (TxtStepHint != null) TxtStepHint.Foreground = Brushes.WhiteSmoke;

            SetProminentTrackHint(statusMessage, false);
            _sceneCacheDirty = true;
            CameralCanvas.InvalidateVisual();
        }

        private static int SaveBatchCoordinatesToDisk(List<FieldMediaItem> batch)
        {
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            var cacheRecords = new List<object>();
            int updatedFiles = 0;

            foreach (var item in batch)
            {
                if (!File.Exists(item.FilePath)) continue;

                double mskE = item.MskX + se, mskN = item.MskY + sn;
                var wgs = GeoAndRasterEngine.Msk25ToWgs84(mskE, mskN);
                item.Lat = wgs.Lat; item.Lon = wgs.Lon;

                cacheRecords.Add(new
                {
                    item.FileName, item.FilePath,
                    MskE = Math.Round(mskE, 3), MskN = Math.Round(mskN, 3),
                    Lat = Math.Round(wgs.Lat, 8), Lon = Math.Round(wgs.Lon, 8),
                    HeadingDeg = Math.Round(item.HeadingDeg, 1)
                });

                if (Path.GetExtension(item.FilePath).ToLowerInvariant() is ".jpg" or ".jpeg")
                {
                    try
                    {
                        byte[] raw = File.ReadAllBytes(item.FilePath);
                        byte[] clean = StripExistingExifApp1(raw);
                        byte[] withGps = Insta360ToGoProPanoConverter.WriteExifGpsPublic(clean, wgs.Lat, wgs.Lon, item.AltitudeM);
                        File.WriteAllBytes(item.FilePath, withGps);
                        updatedFiles++;
                    }
                    catch { }
                }
            }

            try
            {
                string? folder = Path.GetDirectoryName(batch[0].FilePath);
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    File.WriteAllText(Path.Combine(folder, "track_snapped_coords.json"),
                        JsonSerializer.Serialize(cacheRecords, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }

            return updatedFiles;
        }

        private static byte[] StripExistingExifApp1(byte[] jpeg)
        {
            if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return jpeg;

            using var outMs = new MemoryStream(jpeg.Length);
            outMs.Write(jpeg, 0, 2);

            int pos = 2;
            while (pos + 4 <= jpeg.Length && jpeg[pos] == 0xFF)
            {
                byte marker = jpeg[pos + 1];
                if (marker == 0xDA || marker == 0xD9) { outMs.Write(jpeg, pos, jpeg.Length - pos); return outMs.ToArray(); }

                int segLen = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
                if (segLen < 2 || pos + 2 + segLen > jpeg.Length) { outMs.Write(jpeg, pos, jpeg.Length - pos); return outMs.ToArray(); }

                bool isExif = marker == 0xE1 && segLen >= 8 &&
                              jpeg[pos + 4] == (byte)'E' && jpeg[pos + 5] == (byte)'x' &&
                              jpeg[pos + 6] == (byte)'i' && jpeg[pos + 7] == (byte)'f';

                if (!isExif) outMs.Write(jpeg, pos, 2 + segLen);
                pos += 2 + segLen;
            }

            if (pos < jpeg.Length) outMs.Write(jpeg, pos, jpeg.Length - pos);
            return outMs.ToArray();
        }

        private void DrawInteractiveTrackVerifyOverlay(SKCanvas canvas)
        {
            if (_trackVerifyState == TrackVerifyState.Off) return;

            if (_customUserTrack.Count >= 2)
            {
                using var trackPaint = new SKPaint
                {
                    Color = new SKColor(56, 189, 248, 225),
                    StrokeWidth = 2.8f, Style = SKPaintStyle.Stroke, IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash(new[] { 8f, 5f }, 0f)
                };

                using var p = new SKPath();
                for (int i = 0; i < _customUserTrack.Count; i++)
                {
                    var s = WorldToScreen(_customUserTrack[i].X, _customUserTrack[i].Y);
                    if (i == 0) p.MoveTo(s.SX, s.SY); else p.LineTo(s.SX, s.SY);
                }
                canvas.DrawPath(p, trackPaint);
            }

            if ((_trackVerifyState == TrackVerifyState.VerifyingPoints || _trackVerifyState == TrackVerifyState.RelocatingCurrentPoint) &&
                _verifyIndex >= 0 && _verifyIndex < _verifyBatch.Count)
            {
                var cur = _verifyBatch[_verifyIndex];
                var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
                var sp = WorldToScreen(cur.MskX + se, cur.MskY + sn);

                bool isReloc = _trackVerifyState == TrackVerifyState.RelocatingCurrentPoint;
                float pulseR = _blinkPhase ? 18f : 11f;
                byte alpha = _blinkPhase ? (byte)245 : (byte)110;

                using var halo = new SKPaint { Color = isReloc ? new SKColor(250, 204, 21, alpha) : new SKColor(239, 68, 68, alpha), Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, IsAntialias = true };
                using var core = new SKPaint { Color = isReloc ? SKColors.Gold : SKColors.Red, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var ringWhite = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, IsAntialias = true };

                canvas.DrawCircle(sp.SX, sp.SY, pulseR, halo);
                canvas.DrawCircle(sp.SX, sp.SY, 6.5f, core);
                canvas.DrawCircle(sp.SX, sp.SY, 6.5f, ringWhite);
            }
        }
    }
}
