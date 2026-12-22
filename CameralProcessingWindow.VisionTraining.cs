using ExpertNormCAD.Engines;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private async void BtnCamTrainPixelModelA_Click(object sender, RoutedEventArgs e) =>
            await RunFieldPixelTrainingAsync(FieldPixelModelVariant.A_LabCentroid);

        private async void BtnCamTrainPixelModelB_Click(object sender, RoutedEventArgs e) =>
            await RunFieldPixelTrainingAsync(FieldPixelModelVariant.B_LabVariance);

        private async void BtnCamTrainPixelModelC_Click(object sender, RoutedEventArgs e) =>
            await RunFieldPixelTrainingAsync(FieldPixelModelVariant.C_LabNearestNeighbors);

        private async Task RunFieldPixelTrainingAsync(FieldPixelModelVariant variant)
        {
            if (_project == null) return;

            IsEnabled = false;
            if (TxtCamSatelliteGuide != null)
                TxtCamSatelliteGuide.Text = $"Обучение {variant}: считываю полевые коды и пиксели спутникового кэша. Исходная геометрия не изменяется…";

            try
            {
                var result = await Task.Run(() =>
                    FieldPointPixelTrainingEngine.TrainAndEvaluate(_project, variant));

                string classDetails = result.SamplesByCode.Count == 0
                    ? "Нет накопленных классов."
                    : string.Join(Environment.NewLine, result.SamplesByCode
                        .OrderByDescending(x => x.Value)
                        .Select(x => $"{x.Key}: {x.Value} образцов" +
                            (result.AccuracyByCode.TryGetValue(x.Key, out double rate)
                                ? $", проверка {rate:P1}" : ", проверка пока невозможна")));

                string message = result.Summary + Environment.NewLine + Environment.NewLine +
                    classDetails + Environment.NewLine + Environment.NewLine +
                    (string.IsNullOrWhiteSpace(result.DatasetPath) ? "" :
                        $"Набор образцов: {result.DatasetPath}{Environment.NewLine}Модель: {result.ModelPath}");

                if (TxtCamSatelliteGuide != null)
                    TxtCamSatelliteGuide.Text = result.Summary;

                MessageBox.Show(this, message, $"Обучение пикселей — {variant}",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                if (TxtCamSatelliteGuide != null)
                    TxtCamSatelliteGuide.Text = "Обучение не завершено: " + ex.Message;
                MessageBox.Show(this, ex.ToString(), "Ошибка обучения пикселей",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsEnabled = true;
            }
        }
    }
}
