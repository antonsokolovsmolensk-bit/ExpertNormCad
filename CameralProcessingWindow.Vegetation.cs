using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        /// <summary>
        /// Explicit final operation after raster/vector passes. Only already identified vegetation
        /// contours are consumed; unrelated buildings, roads and other CAD geometry are untouched.
        /// </summary>
        private void BtnBuildVegetationBoundaries_Click(object sender, RoutedEventArgs e)
        {
            // Protected results are never fed back as fresh input on a later pass.
            var candidates = _project.CadEntities
                .Where(IsVegetationSourceContour)
                .Where(e => !VegetationBoundaryEngine.IsProtectedVegetation(e))
                .ToList();

            if (candidates.Count == 0)
            {
                MessageBox.Show(
                    "Не найдены входные контуры растительности. Сначала выполните проходы обработки и убедитесь, что их результат записан в слой «Растительность» / «Зелень».",
                    "Формирование зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var result = VegetationBoundaryEngine.Build(candidates,
                    new VegetationBoundaryEngine.Settings
                    {
                        MinimumDetachedAreaSquareMeters = 5.0,
                        MainMassAreaSquareMeters = 50.0,
                        MinimumInternalFragmentAreaSquareMeters = 10.0,
                        SimplificationToleranceMeters = 0.03
                    });

                if (result.Boundaries.Count == 0)
                {
                    MessageBox.Show(result.Message, "Формирование зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                PushCameralUndoState("Формирование внешних границ зелени");

                // Re-running the operation replaces only its own derived layers.
                _project.CadEntities.RemoveAll(e =>
                    e.LayerName.StartsWith("Спутник_Зелень_", StringComparison.OrdinalIgnoreCase));

                _project.CadEntities.AddRange(result.Boundaries);
                _project.RebuildLayerStatesFromEntities();
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                _onProjectUpdated?.Invoke();

                MessageBox.Show(result.Message, "Формирование зелени — готово",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось сформировать границы зелени. Исходные контуры не изменены.\n\n" + ex.Message,
                    "Ошибка формирования зелени", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static bool IsVegetationSourceContour(CadPolylineEntity entity)
        {
            string tag = entity.LayerName + " " + entity.Material + " " + entity.NetworkType + " " + entity.BlockName;
            return tag.Contains("раститель", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("зелень", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("vegetation", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("green", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("tree", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("shrub", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("газон", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("дерев", StringComparison.OrdinalIgnoreCase) ||
                   tag.Contains("кустар", StringComparison.OrdinalIgnoreCase);
        }
    }
}
