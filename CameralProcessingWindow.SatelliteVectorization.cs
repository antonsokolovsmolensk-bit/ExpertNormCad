using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private SatelliteVectorizationWizardWindow? _camSatelliteWizard;
        private bool _isSatelliteStageRunning;
        private bool _isSatelliteNoisePreviewSelection;

        // Длительная обработка пикселей выполняется вне UI-потока. Во время изменения
        // проектной коллекции карта скрыта, чтобы отрисовка не перечисляла List параллельно.
        private async Task<T> RunSatelliteStageInBackgroundAsync<T>(string status, Func<T> operation)
        {
            if (_isSatelliteStageRunning)
                throw new InvalidOperationException("Предыдущий этап спутниковой обработки ещё выполняется.");

            _isSatelliteStageRunning = true;
            var previousVisibility = CameralCanvas.Visibility;
            var previousOverlayVisibility = SatelliteBusyOverlay.Visibility;
            CameralCanvas.Visibility = Visibility.Collapsed;
            TxtCamSatelliteGuide.Text = status;
            TxtSatelliteBusyStatus.Text = status;
            SatelliteBusyOverlay.Visibility = Visibility.Visible;
            try
            {
                // Yield once so WPF can paint the animated progress screen before CPU-heavy work starts.
                await Task.Yield();
                return await Task.Run(operation);
            }
            finally
            {
                SatelliteBusyOverlay.Visibility = previousOverlayVisibility;
                CameralCanvas.Visibility = previousVisibility;
                _isSatelliteStageRunning = false;
            }
        }

        private void FocusSatelliteEntity(CadPolylineEntity entity)
        {
            if (entity?.Points == null || entity.Points.Count == 0) return;
            double minX = entity.Points.Min(p => p.X), maxX = entity.Points.Max(p => p.X);
            double minY = entity.Points.Min(p => p.Y), maxY = entity.Points.Max(p => p.Y);
            double spanX = Math.Max(2.0, maxX - minX), spanY = Math.Max(2.0, maxY - minY);
            double width = Math.Max(100.0, CameralCanvas.ActualWidth);
            double height = Math.Max(100.0, CameralCanvas.ActualHeight);
            _zoom = (float)Math.Clamp(Math.Min(width * 0.62 / spanX, height * 0.62 / spanY), 0.08, 80.0);
            double centerX = (minX + maxX) * 0.5, centerY = (minY + maxY) * 0.5;
            _panX = (float)(width * 0.5 - centerX * _zoom);
            _panY = (float)(height * 0.5 + centerY * _zoom);
            _sceneCacheDirty = true;
        }

        private bool TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN)
        {
            minE = minN = maxE = maxN = 0;
            var boundary = _project.ProjectBoundaryPolygon;
            if (boundary == null || boundary.Count < 3)
            {
                TxtCamSatelliteGuide.Text = "Сначала нажмите «Обвести область», затем укажите два противоположных угла прямоугольника прямо на этой карте.";
                return false;
            }
            minE = boundary.Min(p => p.X);
            maxE = boundary.Max(p => p.X);
            minN = boundary.Min(p => p.Y);
            maxN = boundary.Max(p => p.Y);
            return maxE > minE && maxN > minN;
        }

        private void BtnCamSetSatelliteBoundary_Click(object sender, RoutedEventArgs e)
        {
            _satelliteBoundaryDrawMode = !_satelliteBoundaryDrawMode;
            _satelliteBoundaryFirstCorner = null;
            _satelliteBoundaryCurrentCorner = null;
            CameralCanvas?.InvalidateVisual();
            BtnCamSetSatelliteBoundary.Content = _satelliteBoundaryDrawMode
                ? "1) Укажите угол…"
                : (_project.ProjectBoundaryPolygon.Count >= 3 ? "▭ Область задана ✓" : "▭ Обвести область");
            TxtCamSatelliteGuide.Text = _satelliteBoundaryDrawMode
                ? "Выделение области: щёлкните ЛКМ по первому углу прямоугольника, затем по противоположному. ПКМ — отмена. Средняя кнопка/пробел — панорамирование."
                : "Выделение области выключено.";
        }

        private void CmbCamSatelliteProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbCamSatelliteProvider?.SelectedItem is not ComboBoxItem item ||
                item.Tag is not string tag)
                return;

            if (string.Equals(tag, "NONE", StringComparison.OrdinalIgnoreCase))
            {
                GeoAndRasterEngine.IsSatelliteEnabled = false;
            }
            else if (Enum.TryParse<SatelliteProvider>(tag, out var provider))
            {
                GeoAndRasterEngine.CurrentProvider = provider;
                GeoAndRasterEngine.IsSatelliteEnabled = true;
            }
            else
            {
                return;
            }

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
        }

        private async void BtnCamDownloadSatellite_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetSatelliteBounds(out _, out _, out _, out _)) return;
            // Скачиваем покрытие всего прямоугольника, который затем использует сборщик
            // мозаики. Преобразования МСК-25 → WGS-84 нелинейны, поэтому четырёх углов
            // или только вершин пользовательского полигона недостаточно.
            TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN);
            var mskSamples = new List<(double E, double N)>();
            const int edgeSamples = 8;
            for (int i = 0; i <= edgeSamples; i++)
            {
                double t = i / (double)edgeSamples;
                double eastCoord = minE + (maxE - minE) * t;
                double n = minN + (maxN - minN) * t;
                mskSamples.Add((eastCoord, minN));
                mskSamples.Add((eastCoord, maxN));
                mskSamples.Add((minE, n));
                mskSamples.Add((maxE, n));
            }
            var boundary = mskSamples
                .Select(p => GeoAndRasterEngine.Msk25ToWgs84(p.E, p.N))
                .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon) &&
                            p.Lat >= -85.05112878 && p.Lat <= 85.05112878 &&
                            p.Lon >= -180 && p.Lon <= 180)
                .ToList();
            if (boundary.Count < 4)
            {
                TxtCamSatelliteGuide.Text = "Не удалось преобразовать границы области в WGS-84. Загрузка остановлена.";
                return;
            }

            int zoom = 21;
            if (CmbCamSatelliteZoom.SelectedItem is ComboBoxItem z &&
                int.TryParse(z.Tag?.ToString(), out int parsed))
                zoom = parsed;

            double minLat = boundary.Min(p => p.Lat), maxLat = boundary.Max(p => p.Lat);
            double minLon = boundary.Min(p => p.Lon), maxLon = boundary.Max(p => p.Lon);
            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            TxtCamSatelliteGuide.Text = $"Загрузка {GeoAndRasterEngine.CurrentProvider}, Z{zoom}. Тайлы сохраняются в локальный кэш; исходные файлы не изменяются.";

            try
            {
                var progress = new Progress<SatelliteRegionDownloadProgress>(p =>
                {
                    TxtCamSatelliteGuide.Text = $"Загрузка Z{p.Zoom}: {p.CompletedTiles:N0}/{p.TotalTiles:N0}; получено {p.AvailableTiles:N0}; ошибок {p.FailedTiles:N0}.";
                });
                var result = await GeoAndRasterEngine.DownloadSatelliteRegionAsync(
                    minLat, minLon, maxLat, maxLon, zoom, progress);
                TxtCamSatelliteGuide.Text =
                    $"Загрузка завершена: {result.AvailableTiles:N0} из {result.TotalTiles:N0} тайлов; ошибок {result.FailedTiles:N0}. Провайдер: {GeoAndRasterEngine.CurrentProvider}, уровень Z{result.Zoom}.";
                if (result.FailedTiles > 0)
                    MessageBox.Show(this, TxtCamSatelliteGuide.Text + "\nМанифест: " + result.ManifestPath,
                        "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show(this, TxtCamSatelliteGuide.Text, "Загрузка спутниковой области",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                _onProjectUpdated?.Invoke();
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Ошибка загрузки спутника: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
            }
        }

        private async void BtnCamProbeSatelliteZoom_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN)) return;
            var samples = new[]
            {
                ((minE + maxE) * 0.5, (minN + maxN) * 0.5),
                (minE + (maxE - minE) * 0.15, minN + (maxN - minN) * 0.15),
                (minE + (maxE - minE) * 0.85, minN + (maxN - minN) * 0.15),
                (minE + (maxE - minE) * 0.15, minN + (maxN - minN) * 0.85),
                (minE + (maxE - minE) * 0.85, minN + (maxN - minN) * 0.85)
            };
            var locations = samples
                .Select(p => GeoAndRasterEngine.Msk25ToWgs84(p.Item1, p.Item2))
                .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon) &&
                            p.Lat >= -85.05112878 && p.Lat <= 85.05112878 &&
                            p.Lon >= -180 && p.Lon <= 180)
                .ToList();
            if (locations.Count < 3)
            {
                TxtCamSatelliteGuide.Text = "Не удалось получить минимум три контрольные координаты WGS-84. Проверка Z21–Z23 не запущена.";
                return;
            }

            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            TxtCamSatelliteGuide.Text = $"Проверяю детализацию {GeoAndRasterEngine.CurrentProvider}: Z20 → Z21 → Z22 → Z23. Загружаются только контрольные тайлы; проект и постоянный кэш не меняются.";
            try
            {
                var result = await GeoAndRasterEngine.ProbeSatelliteZoomLevelsAsync(locations);
                // Результат проверки остаётся в строке состояния вкладки.
                // Модальное окно здесь блокировало рабочую область и не требовало отдельного подтверждения.
                TxtCamSatelliteGuide.Text = result.Summary;
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Проверка детализации не выполнена: " + ex.Message;
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
            }
        }

        private bool _isSyncingCamSatelliteStageVisibility;

        private void CamSatelliteStageVisibility_Changed(object sender, RoutedEventArgs e)
        {
            // XAML raises Checked while InitializeComponent runs, before _project is assigned.
            if (_isSyncingCamSatelliteStageVisibility || _project == null) return;
            ApplyCamSatelliteStageVisibility();
            RefreshSatelliteCamScene();
        }

        private void SyncCamSatelliteStageVisibilityControls()
        {
            if (_project == null || ChkCamShowStage1 == null || ChkCamShowStage2 == null ||
                ChkCamShowStage3 == null || ChkCamShowStage4 == null) return;

            bool VisibleFor(params string[] materials)
            {
                var group = _project.CadEntities.Where(e => materials.Contains(e.Material ?? string.Empty)).ToList();
                // A stage checkbox means at least one item in this stage is visible.
                // Using All() made a mixed layer look unchecked while visible entities remained on the map.
                return group.Any(e => e.IsVisible);
            }

            _isSyncingCamSatelliteStageVisibility = true;
            ChkCamShowStage1.IsChecked = VisibleFor("RASTER_RAW_CONTOUR", "RASTER_FIRST_PASS_EXCLUSION");
            ChkCamShowStage2.IsChecked = VisibleFor("RASTER_STAGE2_RAW_CONTOUR");
            ChkCamShowStage3.IsChecked = VisibleFor("RASTER_STAGE3_MANUAL_CONTOUR");
            ChkCamShowStage4.IsChecked = VisibleFor("RASTER_STAGE4_VEGETATION_CANDIDATE", "RASTER_STAGE4_VEGETATION_ACCEPTED");
            _isSyncingCamSatelliteStageVisibility = false;
        }

        private void ApplyCamSatelliteStageVisibility()
        {
            if (_project == null || ChkCamShowStage1 == null || ChkCamShowStage2 == null ||
                ChkCamShowStage3 == null || ChkCamShowStage4 == null) return;

            bool show1 = ChkCamShowStage1.IsChecked == true;
            bool show2 = ChkCamShowStage2.IsChecked == true;
            bool show3 = ChkCamShowStage3.IsChecked == true;
            bool show4 = ChkCamShowStage4.IsChecked == true;

            foreach (var entity in _project.CadEntities)
            {
                string material = entity.Material ?? string.Empty;
                if (material is "RASTER_RAW_CONTOUR" or "RASTER_FIRST_PASS_EXCLUSION")
                    entity.IsVisible = show1;
                else if (material == "RASTER_STAGE2_RAW_CONTOUR")
                    entity.IsVisible = show2;
                else if (material == "RASTER_STAGE3_MANUAL_CONTOUR")
                    entity.IsVisible = show3;
                else if (material is "RASTER_STAGE4_VEGETATION_CANDIDATE" or "RASTER_STAGE4_VEGETATION_ACCEPTED")
                    entity.IsVisible = show4;
            }
        }

        private async void BtnCamFirstPass_Click(object sender, RoutedEventArgs e)
        {
            if (_isSatelliteStageRunning) return;
            if (!TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN)) return;
            try
            {
                PushCameralUndoState("Первый проход спутниковой 2D-векторизации");
                if (CameralVisionEngine.SurveyPoints.Count == 0)
                    CameralVisionEngine.ExtractPointsFromProject(_project);
                var surveyPoints = CameralVisionEngine.SurveyPoints.ToList();
                var result = await RunSatelliteStageInBackgroundAsync(
                    "Этап 1: анализ спутниковой мозаики выполняется в фоновом потоке. Карта временно скрыта, программа остаётся отзывчивой…",
                    () => UnderlayVisionGuideEngine.ExtractGuidesFromSatelliteZoom(
                        minE, minN, maxE, maxN, _project, surveyPoints, GeoAndRasterEngine.Msk25ToWgs84));
                // Первый проход сохраняется в проекте, но по умолчанию не загромождает карту.
                // Его можно показать флажком «I проход», когда нужно выбрать образец оттенка.
                if (ChkCamShowStage1 != null) ChkCamShowStage1.IsChecked = false;
                ApplyCamSatelliteStageVisibility();
                TxtCamSatelliteGuide.Text = $"Этап 1 завершён. {result.Summary} Контуры первого прохода сохранены, но скрыты с карты. Чтобы выбрать образец оттенка, включите «I проход», щёлкните по одному контуру и нажмите «Выбрать похожие».";
                RefreshSatelliteCamScene();
                if (result.ContoursDetected > 0) UiSpotlightHighlighter.Highlight(BtnCamSelectSimilarNoise, "Включите I проход, выберите образец оттенка и выделите похожие контуры.", TxtCamSatelliteGuide);
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Первый проход не выполнен: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Этап 1", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static bool TryGetSatelliteClusterId(CadPolylineEntity entity, out int clusterId)
        {
            clusterId = -1;
            string semantics = entity?.FieldSemantics ?? string.Empty;
            foreach (string part in semantics.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!part.StartsWith("CLUSTER=", StringComparison.OrdinalIgnoreCase)) continue;
                return int.TryParse(part.Substring("CLUSTER=".Length), out clusterId);
            }
            return false;
        }

        private void BtnCamSelectSimilarNoise_Click(object sender, RoutedEventArgs e)
        {
            var sample = _selectedEnt ?? _selectedEntitiesSet.LastOrDefault();
            bool isFirstPassSample = sample != null &&
                string.Equals(sample.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                (sample.BlockName is "RASTER_GREEN_PASS" or "RASTER_NON_GREEN_PASS");
            bool isSecondPassSample = sample != null &&
                string.Equals(sample.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                (sample.BlockName is "VISION_GUIDE_STAGE2_TEMP" or "RASTER_STAGE2_ACCEPTED");
            if (sample == null || !_project.CadEntities.Contains(sample) ||
                (!isFirstPassSample && !isSecondPassSample) ||
                !TryGetSatelliteClusterId(sample, out int clusterId))
            {
                TxtCamSatelliteGuide.Text = "Включите нужный слой прохода, щёлкните по одному контуру-образцу и нажмите «Выбрать похожие». Работает для I и II прохода.";
                return;
            }

            var similar = _project.CadEntities
                .Where(entity =>
                    string.Equals(entity.Material, sample.Material, StringComparison.Ordinal) &&
                    string.Equals(entity.BlockName, sample.BlockName, StringComparison.Ordinal) &&
                    string.Equals(entity.LayerName, sample.LayerName, StringComparison.Ordinal) &&
                    entity.Points.Count >= 3 &&
                    TryGetSatelliteClusterId(entity, out int candidateCluster) &&
                    candidateCluster == clusterId)
                .ToList();

            if (similar.Count == 0)
            {
                TxtCamSatelliteGuide.Text = "Похожие контуры этого цветового кластера не найдены.";
                return;
            }

            SetSelectionBatch(similar, false);
            _isSatelliteNoisePreviewSelection = true;
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            TxtCamSatelliteGuide.Text = $"Красным выделено контуров того же оттенка: {similar.Count}. Можно отдалить карту и проверить выборку. Нажмите «Пометить шум» только после проверки.";
        }

        private void BtnCamExcludeNoise_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedEntitiesSet.ToList();
            if (_selectedEnt != null && !selected.Contains(_selectedEnt)) selected.Add(_selectedEnt);
            var eligible = selected.Where(e => _project.CadEntities.Contains(e) && e.Points.Count >= 3 &&
                ((string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                  (e.BlockName is "RASTER_GREEN_PASS" or "RASTER_NON_GREEN_PASS" or "VISION_GUIDE_TEMP" or "RASTER_ACCEPTED")) ||
                 (string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                  (e.BlockName is "VISION_GUIDE_STAGE2_TEMP" or "RASTER_STAGE2_ACCEPTED"))))
                .ToList();
            if (eligible.Count == 0)
            {
                TxtCamSatelliteGuide.Text = "Выберите контур I или II прохода либо сначала нажмите «Выбрать похожие». Затем пометьте проверенную выборку как шум.";
                return;
            }

            PushCameralUndoState("Пометка шумовых контуров спутниковой векторизации");
            var firstPass = eligible.Where(e => string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal)).ToList();
            var secondPass = eligible.Where(e => string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal)).ToList();
            int count = UnderlayVisionGuideEngine.RegisterFirstPassNoiseExclusions(_project, firstPass) +
                        UnderlayVisionGuideEngine.RegisterSecondPassNoiseExclusions(_project, secondPass);
            TxtCamSatelliteGuide.Text = count > 0
                ? $"Помечено как шум: {count}. Исходная геометрия сохранена; выборка исключена из дальнейшей работы."
                : "Пометки шума не изменены.";
            RefreshSatelliteCamScene();
            if (count > 0 && firstPass.Count > 0)
                UiSpotlightHighlighter.Highlight(BtnCamSecondPass, "Исключения I прохода сохранены. Теперь можно пересчитать II проход.", TxtCamSatelliteGuide);
        }

        private void BtnCamRestoreNoise_Click(object sender, RoutedEventArgs e)
        {
            int count = _project.CadEntities.Count(e =>
                string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal) ||
                string.Equals(e.Material, "RASTER_STAGE2_NOISE_EXCLUSION", StringComparison.Ordinal));
            if (count == 0)
            {
                TxtCamSatelliteGuide.Text = "Пометок шума нет.";
                return;
            }
            PushCameralUndoState("Возврат пометок шума первого прохода");
            int restored = UnderlayVisionGuideEngine.RestoreFirstPassNoiseExclusions(_project);
            TxtCamSatelliteGuide.Text = $"Снято пометок шума: {restored}. Исходные контуры снова доступны.";
            RefreshSatelliteCamScene();
        }

        private async void BtnCamSecondPass_Click(object sender, RoutedEventArgs e)
        {
            if (_isSatelliteStageRunning) return;
            if (!TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN)) return;
            try
            {
                PushCameralUndoState("Второй проход спутниковой 2D-векторизации");
                var result = await RunSatelliteStageInBackgroundAsync(
                    "Этап 2: сегментация пикселей и исключение подтверждённых помех выполняются в фоне…",
                    () => UnderlayVisionGuideEngine.ExtractSecondPassFromSatelliteCache(
                        minE, minN, maxE, maxN, _project, GeoAndRasterEngine.Msk25ToWgs84));
                // Второй проход сохраняет результаты сегментации для диагностики,
                // но не превращает каждый фрагмент в отдельный CAD-объект дороги/площадки.
                // Дорожная сеть должна формироваться семантически и топологически,
                // а не переносом тысяч мелких контуров в проект.
                // Скрываем сырые цветовые фрагменты по умолчанию: на карте остаются
                // крупные семантические гипотезы дорог/крыш/площадок. Сырые фрагменты
                // доступны отдельно для диагностики и ручного исключения шума.
                if (ChkCamShowStage2 != null) ChkCamShowStage2.IsChecked = false;
                if (ChkCamShowStage1 != null) ChkCamShowStage1.IsChecked = false;
                ApplyCamSatelliteStageVisibility();
                TxtCamSatelliteGuide.Text = "Этап 2 завершён. " + result.Summary +
                    " На карте показаны крупные семантические гипотезы; исходные цветовые фрагменты скрыты и доступны переключателем этапа 2.";
                RefreshSatelliteCamScene();
                if (result.ContoursDetected > 0) UiSpotlightHighlighter.Highlight(BtnCamReviewQueue, "Второй проход создал цветовые фрагменты. Откройте очередь и выберите контур для ручной проверки.", TxtCamSatelliteGuide);
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Второй проход не выполнен: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Этап 2", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnCamReviewQueue_Click(object sender, RoutedEventArgs e)
        {
            // Снимок ссылок строится один раз. В окно попадает только одна страница,
            // но оператор может листать всю очередь, не создавая миллион UI-элементов.
            var pending = _project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) &&
                e.Points.Count >= 3).ToList();
            if (pending.Count == 0)
            {
                TxtCamSatelliteGuide.Text = "Очередь пуста: сначала выполните второй проход и проверьте, что он создал кандидатов.";
                return;
            }

            const int pageSize = 200;
            int page = 0;
            int pageCount = (pending.Count + pageSize - 1) / pageSize;
            var dlg = new Window
            {
                Title = $"Очередь проверки этапа 3 — {pending.Count:N0} кандидатов",
                Width = 700, Height = 560, MinWidth = 540, MinHeight = 380,
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                Foreground = Brushes.White
            };
            var root = new DockPanel { Margin = new Thickness(12) };
            var list = new ListBox
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105))
            };
            var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) };
            var pageLabel = new TextBlock { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) };
            var previous = new Button { Content = "← Назад", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
            var next = new Button { Content = "Далее →", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 12, 0) };
            var choose = new Button
            {
                Content = "Выбрать контур и включить правку",
                Padding = new Thickness(12, 7, 12, 7),
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White
            };
            void RefreshPage()
            {
                list.Items.Clear();
                int start = page * pageSize;
                int end = Math.Min(pending.Count, start + pageSize);
                for (int i = start; i < end; i++)
                {
                    var entity = pending[i];
                    double twiceArea = 0.0;
                    for (int p = 0; p < entity.Points.Count; p++)
                    {
                        var a = entity.Points[p];
                        var b = entity.Points[(p + 1) % entity.Points.Count];
                        twiceArea += a.X * b.Y - b.X * a.Y;
                    }
                    double area = Math.Abs(twiceArea) * 0.5;
                    double centerE = entity.Points.Average(p => p.X);
                    double centerN = entity.Points.Average(p => p.Y);
                    list.Items.Add(new ListBoxItem
                    {
                        Tag = entity,
                        Content = $"#{i + 1:N0}  {area:F1} м²  ·  {entity.Points.Count} вершин  ·  E {centerE:F1}  N {centerN:F1}",
                        Padding = new Thickness(6, 4, 6, 4)
                    });
                }
                pageLabel.Text = $"Страница {page + 1:N0} из {pageCount:N0} · показаны {start + 1:N0}–{end:N0} из {pending.Count:N0}";
                previous.IsEnabled = page > 0;
                next.IsEnabled = page + 1 < pageCount;
            }
            previous.Click += (_, _) => { if (page > 0) { page--; RefreshPage(); } };
            next.Click += (_, _) => { if (page + 1 < pageCount) { page++; RefreshPage(); } };
            choose.Click += (_, _) =>
            {
                if (list.SelectedItem is not ListBoxItem selectedItem ||
                    selectedItem.Tag is not CadPolylineEntity entity)
                {
                    MessageBox.Show(dlg, "Выберите контур из текущей страницы очереди.", "Этап 3",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                PushCameralUndoState("Выбор контура для ручной проверки этапа 3");
                UnderlayVisionGuideEngine.MarkSecondPassGuidesForReview(_project, new[] { entity });
                // Выбранный элемент всегда показываем: включаем слой этапа 2 и
                // автоматически центрируем/масштабируем вид на конкретном контуре.
                if (ChkCamShowStage2 != null) ChkCamShowStage2.IsChecked = true;
                ApplyCamSatelliteStageVisibility();
                SetSelectionBatch(new[] { entity }, false);
                _selectedEnt = entity;
                _cameralSelectedEntity = entity;
                FocusSatelliteEntity(entity);
                dlg.DialogResult = true;
                dlg.Close();
            };
            DockPanel.SetDock(footer, Dock.Bottom);
            DockPanel.SetDock(choose, Dock.Right);
            footer.Children.Add(previous);
            footer.Children.Add(next);
            footer.Children.Add(pageLabel);
            footer.Children.Add(choose);
            root.Children.Add(footer);
            root.Children.Add(list);
            dlg.Content = root;
            VirtualizingPanel.SetIsVirtualizing(list, true);
            ScrollViewer.SetCanContentScroll(list, true);
            RefreshPage();
            if (dlg.ShowDialog() == true)
            {
                if (!_isQuickEditMode) BtnCamQuickEdit_Click(this, new RoutedEventArgs());
                TxtCamSatelliteGuide.Text = "Этап 3: контур выбран. Правка узлов: ЛКМ по вершине; Shift+ЛКМ по сегменту — разрыв; ПКМ — меню закрытия/удаления узла. Подтвердите проверенную геометрию кнопкой «Подтвердить 2D».";
                RefreshSatelliteCamScene();
                UiSpotlightHighlighter.Highlight(BtnCamConfirmStage2, "Контур проверен и отредактирован. Подтвердите его только после визуальной проверки.", TxtCamSatelliteGuide);
            }
        }

        private void BtnCamManualContour_Click(object sender, RoutedEventArgs e)
        {
            _draftPts.Clear();
            _activeToolId = "SatelliteManual";
            _isQuickEditMode = false;
            TxtCamSatelliteGuide.Text = "Ручная дорисовка этапа 3: ЛКМ — поставить вершины, ПКМ — замкнуть отдельный контур, Esc — отменить. Он не соединяется автоматически с соседними объектами.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnCamConfirmStage2_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedEntitiesSet.ToList();
            if (_selectedEnt != null && !selected.Contains(_selectedEnt)) selected.Add(_selectedEnt);
            if (selected.Count == 0)
            {
                TxtCamSatelliteGuide.Text = "Выберите проверенный контур этапа 2/3 на карте или через очередь.";
                return;
            }
            PushCameralUndoState("Подтверждение проверенных контуров 2D");
            int count = UnderlayVisionGuideEngine.ConfirmSecondPassGuides(_project, selected);
            TxtCamSatelliteGuide.Text = count > 0
                ? $"Подтверждено проверенных 2D-контуров: {count}. Геометрия сохранена отдельно от исходного первого прохода."
                : "В выделении нет ожидающих подтверждения контуров второго прохода или ручной доводки.";
            RefreshSatelliteCamScene();
        }

        private async void BtnCamStage4_Click(object sender, RoutedEventArgs e)
        {
            if (_isSatelliteStageRunning) return;
            if (!TryGetSatelliteBounds(out double minE, out double minN, out double maxE, out double maxN)) return;
            try
            {
                PushCameralUndoState("Кандидаты растительности — этап 4");
                var result = await RunSatelliteStageInBackgroundAsync(
                    "Этап 4: проверка пикселей на признаки растительности выполняется в фоне…",
                    () => UnderlayVisionGuideEngine.ExtractVegetationCandidatesFromFirstPassCache(
                        minE, minN, maxE, maxN, _project, GeoAndRasterEngine.Msk25ToWgs84));
                if (ChkCamShowStage4 != null) ChkCamShowStage4.IsChecked = true;
                TxtCamSatelliteGuide.Text = "Этап 4 завершён. " + result.Summary +
                    " Это кандидаты по цветовой эвристике, а не готовая классификация деревьев и газонов.";
                RefreshSatelliteCamScene();
                if (result.ContoursDetected > 0) UiSpotlightHighlighter.Highlight(BtnCamConfirmVegetation, "Просмотрите найденные зоны и выделите только настоящую растительность для подтверждения.", TxtCamSatelliteGuide);
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Этап 4 не выполнен: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Этап 4", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnCamConfirmVegetation_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectedEntitiesSet.ToList();
            if (_selectedEnt != null && !selected.Contains(_selectedEnt)) selected.Add(_selectedEnt);
            if (selected.Count == 0)
            {
                TxtCamSatelliteGuide.Text = "Выделите только те кандидаты, которые действительно являются зелёными зонами.";
                return;
            }
            PushCameralUndoState("Подтверждение растительности — этап 4");
            int count = UnderlayVisionGuideEngine.ConfirmStage4VegetationCandidates(_project, selected);
            TxtCamSatelliteGuide.Text = count > 0
                ? $"Подтверждено зелёных зон: {count}. Исходные контуры первого прохода сохранены."
                : "В выделении нет временных кандидатов растительности этапа 4.";
            RefreshSatelliteCamScene();
        }

        private void BtnCamUndoSatellite_Click(object sender, RoutedEventArgs e)
        {
            PerformCameralUndo();
            TxtCamSatelliteGuide.Text = TxtCameralStatus.Text;
            RefreshSatelliteCamScene();
        }

        private void BtnCamOpenSatelliteWizard_Click(object sender, RoutedEventArgs e)
        {
            if (_camSatelliteWizard != null && _camSatelliteWizard.IsLoaded)
            {
                _camSatelliteWizard.Activate();
                return;
            }
            var wizard = new SatelliteVectorizationWizardWindow { Owner = this };
            _camSatelliteWizard = wizard;
            wizard.ActionRequested += HandleCamSatelliteWizardAction;
            wizard.Closed += (_, _) =>
            {
                if (ReferenceEquals(_camSatelliteWizard, wizard))
                    _camSatelliteWizard = null;
            };
            wizard.Show();
        }

        private void HandleCamSatelliteWizardAction(int action)
        {
            switch (action)
            {
                case 0: BtnCamDownloadSatellite_Click(this, new RoutedEventArgs()); break;
                case 1: BtnCamFirstPass_Click(this, new RoutedEventArgs()); break;
                case 2: BtnCamExcludeNoise_Click(this, new RoutedEventArgs()); break;
                case 3: BtnCamRestoreNoise_Click(this, new RoutedEventArgs()); break;
                case 4: BtnCamSecondPass_Click(this, new RoutedEventArgs()); break;
                case 5: BtnCamReviewQueue_Click(this, new RoutedEventArgs()); break;
                case 6: BtnCamManualContour_Click(this, new RoutedEventArgs()); break;
                case 7: BtnCamConfirmStage2_Click(this, new RoutedEventArgs()); break;
                case 8: BtnCamStage4_Click(this, new RoutedEventArgs()); break;
                case 9: BtnCamConfirmVegetation_Click(this, new RoutedEventArgs()); break;
                case 10: PerformCameralUndo(); RefreshSatelliteCamScene(); break;
                case 11: HandleSmartEscapeInCameral(); break;
                case 12: BtnCamProbeSatelliteZoom_Click(this, new RoutedEventArgs()); break;
            }
            _camSatelliteWizard?.SetStatus(TxtCamSatelliteGuide.Text);
        }

        private void RefreshSatelliteCamScene()
        {
            _project.RebuildLayerStatesFromEntities();
            _sceneCacheDirty = true;
            _sceneCacheImage?.Dispose();
            _sceneCacheImage = null;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
        }
    }
}
