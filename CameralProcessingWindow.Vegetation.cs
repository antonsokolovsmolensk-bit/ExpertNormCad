using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private bool _geometryPickMode;

        private void BtnSelectGeometry_Click(object sender, RoutedEventArgs e)
        {
            _geometryPickMode = !_geometryPickMode;
            TxtCameralStatus.Text = _geometryPickMode
                ? "Выделение геометрии: щёлкните ЛКМ ВНУТРИ залитого контура растительности. Esc — отмена."
                : "Выделение геометрии выключено.";
        }

        private void BtnBuildSelectedGeometry_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null || !IsVegetationSourceContour(_selectedEnt))
            {
                
                MessageBox.Show("Сначала включите «Выделить геометрию» и щёлкните внутри залитого контура растительности.",
                    "Очистить и замкнуть", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var result = VegetationBoundaryEngine.Build(new[] { _selectedEnt }, new VegetationBoundaryEngine.Settings
                {
                    MinimumDetachedAreaSquareMeters = 5.0,
                    PreserveSmallDetachedAsReview = true,
                    MainMassAreaSquareMeters = 50.0,
                    MinimumInternalFragmentAreaSquareMeters = 5.0,
                    MaximumBoundaryRepairMeters = 10.0,
                    SimplificationToleranceMeters = 0.03
                });
                if (result.Boundaries.Count == 0)
                {
                    
                    MessageBox.Show(result.Message, "Очистить и замкнуть", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                PushCameralUndoState("Очистка и замыкание выбранной геометрии");
                _project.CadEntities.AddRange(result.Boundaries);
                
                _project.RebuildLayerStatesFromEntities();
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                _onProjectUpdated?.Invoke();
                TxtCameralStatus.Text = result.Message;
            }
            catch (Exception ex)
            {
                
                MessageBox.Show("Не удалось обработать выбранную геометрию. Исходный контур сохранён.\n\n" + ex.Message,
                    "Ошибка обработки", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Explicit final operation after raster/vector passes. Only already identified vegetation
        /// contours are consumed; unrelated buildings, roads and other CAD geometry are untouched.
        /// </summary>
        private async void BtnBuildVegetationBoundaries_Click(object sender, RoutedEventArgs e)
        {
            // Snapshot only the source geometry and metadata used by the engine.
            // The expensive polygon union must never run on the WPF dispatcher.
            var candidates = _project.CadEntities
                .Where(IsVegetationSourceContour)
                .Where(entity => !VegetationBoundaryEngine.IsProtectedVegetation(entity))
                .ToList();

            if (candidates.Count == 0)
            {
                MessageBox.Show(
                    "Не найдены входные контуры растительности. Проверьте, что зелёный проход или этап IV создал кандидаты зелени.",
                    "Формирование зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var snapshot = candidates.Select(source =>
            {
                var copy = new CadPolylineEntity
                {
                    LayerName = source.LayerName,
                    Material = source.Material,
                    NetworkType = source.NetworkType,
                    BlockName = source.BlockName,
                    FieldSemantics = source.FieldSemantics
                };
                copy.Points.AddRange(source.Points.Select(point => (point.X, point.Y)));
                return copy;
            }).ToList();

            if (BtnBuildVegetationBoundaries != null)
                BtnBuildVegetationBoundaries.IsEnabled = false;
            TxtCamSatelliteGuide.Text =
                $"Формирование зелени: подготовлено контуров {snapshot.Count}. Геометрическое объединение выполняется в фоне; окно должно оставаться отзывчивым.";

            try
            {
                var settings = new VegetationBoundaryEngine.Settings
                {
                    MinimumDetachedAreaSquareMeters = 5.0,
                    PreserveSmallDetachedAsReview = true,
                    MainMassAreaSquareMeters = 50.0,
                    MinimumInternalFragmentAreaSquareMeters = 5.0,
                    MaximumBoundaryRepairMeters = 10.0,
                    SimplificationToleranceMeters = 0.03
                };

                var result = await Task.Run(() => VegetationBoundaryEngine.Build(snapshot, settings));

                if (result.Boundaries.Count == 0)
                {
                    TxtCamSatelliteGuide.Text = result.Message;
                    MessageBox.Show(result.Message, "Формирование зелени",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Commit only after the background calculation completed successfully.
                // Undo is captured before replacing this operation's derived layers.
                PushCameralUndoState("Формирование внешних границ зелени");
                _project.CadEntities.RemoveAll(entity =>
                    entity.LayerName.StartsWith("Спутник_Зелень_", StringComparison.OrdinalIgnoreCase));
                _project.CadEntities.AddRange(result.Boundaries);

                _project.RebuildLayerStatesFromEntities();
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                _onProjectUpdated?.Invoke();

                TxtCamSatelliteGuide.Text = result.Message;
                MessageBox.Show(result.Message, "Формирование зелени — готово",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                TxtCamSatelliteGuide.Text = "Ошибка формирования зелени: " + ex.Message;
                MessageBox.Show("Не удалось сформировать границы зелени. Исходные контуры не изменены.\n\n" + ex.Message,
                    "Ошибка формирования зелени", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (BtnBuildVegetationBoundaries != null)
                    BtnBuildVegetationBoundaries.IsEnabled = true;
            }
        }

        private static bool IsVegetationSourceContour(CadPolylineEntity entity)
        {
            if (entity == null) return false;

            // The first-pass vectorizer writes both green and non-green contours into
            // the same material. Never infer vegetation from the substring "green":
            // RASTER_NON_GREEN_PASS contains it too.
            if (string.Equals(entity.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal))
            {
                if (string.Equals(entity.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal))
                    return true;

                // Legacy guide/accepted contours are eligible only when their own
                // semantic hint explicitly identifies them as green-like.
                bool legacyGreenBlock =
                    string.Equals(entity.BlockName, "VISION_GUIDE_TEMP", StringComparison.Ordinal) ||
                    string.Equals(entity.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal);
                return legacyGreenBlock &&
                    (entity.FieldSemantics ?? string.Empty).Contains("HINT=GREEN_LIKE", StringComparison.Ordinal);
            }

            if (string.Equals(entity.Material, "RASTER_STAGE4_VEGETATION_CANDIDATE", StringComparison.Ordinal) ||
                string.Equals(entity.Material, "RASTER_STAGE4_VEGETATION_ACCEPTED", StringComparison.Ordinal))
                return true;

            string tag = (entity.LayerName ?? string.Empty) + " " +
                         (entity.Material ?? string.Empty) + " " +
                         (entity.NetworkType ?? string.Empty) + " " +
                         (entity.BlockName ?? string.Empty);
            if (tag.Contains("non-green", StringComparison.OrdinalIgnoreCase) ||
                tag.Contains("незел", StringComparison.OrdinalIgnoreCase))
                return false;

            return tag.Contains("раститель", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("зелень", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("vegetation", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("tree", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("shrub", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("газон", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("дерев", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("кустар", StringComparison.OrdinalIgnoreCase);
        }
    }
}
