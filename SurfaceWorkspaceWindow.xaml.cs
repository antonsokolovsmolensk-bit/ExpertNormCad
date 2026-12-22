using ExpertNormCAD.Engines;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD
{
    public sealed class SurfaceObservationRow
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
        private SurfacePointClass _class = SurfacePointClass.Unknown;
        public SurfacePointClass Class
        {
            get => _class;
            set
            {
                if (_class == value) return;
                _class = value;
                ClassChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler? ClassChanged;
        public string Source { get; init; } = string.Empty;

        public SurfaceObservation ToObservation() => new(X, Y, Z, Class, Source);
    }

    /// <summary>
    /// DSM/DTM workspace. CAD geometry and source files remain unchanged; operator classes
    /// are persisted as project metadata so they survive saving and reopening the .encproj.
    /// </summary>
    public partial class SurfaceWorkspaceWindow : Window
    {
        public ObservableCollection<SurfaceObservationRow> Rows { get; } = new();
        public IReadOnlyList<SurfacePointClass> ClassOptions { get; } =
            new[] { SurfacePointClass.Unknown, SurfacePointClass.Ground, SurfacePointClass.AboveGround };

        private DsmDtmBuildResult? _result;
        private SurfaceRaster? _externalReference;
        private readonly Func<IEnumerable<SurfaceObservation>>? _projectPointsProvider;
        private readonly Action<DsmDtmBuildResult>? _onSurfacesBuilt;
        private readonly Action<IReadOnlyList<SurfaceObservation>>? _onObservationsChanged;
        private bool _suppressClassChangeNotifications;

        public SurfaceWorkspaceWindow(Func<IEnumerable<SurfaceObservation>>? projectPointsProvider = null,
            Action<DsmDtmBuildResult>? onSurfacesBuilt = null,
            Action<IReadOnlyList<SurfaceObservation>>? onObservationsChanged = null)
        {
            InitializeComponent();
            DataContext = this;
            _projectPointsProvider = projectPointsProvider;
            _onSurfacesBuilt = onSurfacesBuilt;
            _onObservationsChanged = onObservationsChanged;
            UpdateCounts();

            // Opening the surface workspace now imports the complete eligible survey
            // observation set automatically. The operator no longer has to remember
            // a separate import click before building DSM/DTM.
            if (_projectPointsProvider != null)
                LoadProjectPointsFromProject();
        }

        private int AddObservations(IEnumerable<SurfaceObservation> observations)
        {
            // A repeated export or duplicate POINT on another layer must not increase
            // the weight of an identical measured XYZ. Different Z at the same XY remains
            // a separate observation and is handled by the surface conflict checks.
            // Use exact IEEE-754 identity: rounding to micrometres could merge two
            // distinct measured observations. Normalize signed zero only.
            static long Bits(double value) => BitConverter.DoubleToInt64Bits(value == 0d ? 0d : value);
            var seen = new HashSet<(long X, long Y, long Z)>(
                Rows.Select(p => (Bits(p.X), Bits(p.Y), Bits(p.Z))));
            int added = 0;
            foreach (var p in observations)
            {
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z)) continue;
                var key = (Bits(p.X), Bits(p.Y), Bits(p.Z));
                if (!seen.Add(key)) continue;
                var row = new SurfaceObservationRow
                {
                    X = p.X, Y = p.Y, Z = p.Z,
                    Class = p.Class, Source = p.Source
                };
                row.ClassChanged += ObservationRow_ClassChanged;
                Rows.Add(row);
                added++;
            }
            _result = null;
            UpdateCounts();
            if (added > 0) PersistObservations();
            return added;
        }

        private void ObservationRow_ClassChanged(object? sender, EventArgs e)
        {
            if (!_suppressClassChangeNotifications) PersistObservations();
        }

        private void PersistObservations()
        {
            _onObservationsChanged?.Invoke(Rows.Select(row => row.ToObservation()).ToList());
        }

        private void AddProjectPoints_Click(object sender, RoutedEventArgs e)
        {
            if (_projectPointsProvider == null)
            {
                MessageBox.Show("Источник текущего проекта недоступен. Используйте импорт XYZ/CSV.",
                    "Точки проекта", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!LoadProjectPointsFromProject())
                MessageBox.Show("В текущем проекте не найдены POINT XYZ с пригодной отметкой Z. Проверьте DXF/DWG и вкладку «Диагностика данных».",
                    "Точки проекта", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private bool LoadProjectPointsFromProject()
        {
            if (_projectPointsProvider == null) return false;
            var observations = _projectPointsProvider()
                .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z))
                .ToList();
            if (observations.Count == 0)
            {
                ProgressText.Text = "В текущем проекте пока нет POINT XYZ с пригодной Z. Исходная CAD-геометрия не изменена.";
                return false;
            }

            int added = AddObservations(observations);
            double minX = observations.Min(p => p.X), maxX = observations.Max(p => p.X);
            double minY = observations.Min(p => p.Y), maxY = observations.Max(p => p.Y);
            double minZ = observations.Min(p => p.Z), maxZ = observations.Max(p => p.Z);
            int sourceCount = observations.Select(p => p.Source)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            ProgressText.Text =
                $"Найдено XYZ: {observations.Count:N0}; добавлено новых: {added:N0}; уже в наборе: {Rows.Count - added:N0}; источников/слоёв: {sourceCount:N0}. " +
                $"X {minX:N3}…{maxX:N3}; Y {minY:N3}…{maxY:N3}; Z {minZ:N3}…{maxZ:N3} м. " +
                "Сохранённые классы восстановлены; новые точки остаются Unknown. Автоматические многовершинные полилинии не импортируются.";
            return true;
        }

        private void ImportPoints_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Добавить высотные точки",
                Filter = "XYZ / CSV / TXT|*.xyz;*.csv;*.txt|Все файлы|*.*",
                Multiselect = true
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                foreach (string file in dlg.FileNames)
                    AddObservations(DsmDtmEngine.ReadXyzCsv(file));
                ProgressText.Text = $"Добавлено файлов: {dlg.FileNames.Length}. Проверьте классы и систему координат.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка импорта точек", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void AutoCopernicusBounds_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var points = Rows
                    .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
                    .ToList();
                if (points.Count < 3)
                {
                    MessageBox.Show("Сначала добавьте точки проекта MSK-25. Для расчёта области нужны минимум три точки.",
                        "Copernicus — область загрузки", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Buffer in the project's metric coordinate system, before conversion to WGS84.
                double marginMeters = ReadNumber(CopernicusMarginBox.Text, "Запас вокруг участка");
                if (marginMeters < 0 || marginMeters > 5000)
                    throw new ArgumentOutOfRangeException(nameof(marginMeters), "Запас должен быть от 0 до 5000 м.");
                double minX = points.Min(p => p.X) - marginMeters;
                double minY = points.Min(p => p.Y) - marginMeters;
                double maxX = points.Max(p => p.X) + marginMeters;
                double maxY = points.Max(p => p.Y) + marginMeters;
                var corners = new[]
                {
                    GeoAndRasterEngine.Msk25ToWgs84ForGeodesy(minX, minY),
                    GeoAndRasterEngine.Msk25ToWgs84ForGeodesy(minX, maxY),
                    GeoAndRasterEngine.Msk25ToWgs84ForGeodesy(maxX, minY),
                    GeoAndRasterEngine.Msk25ToWgs84ForGeodesy(maxX, maxY)
                };
                double west = corners.Min(p => p.Lon);
                double east = corners.Max(p => p.Lon);
                double south = corners.Min(p => p.Lat);
                double north = corners.Max(p => p.Lat);
                CopernicusMinLonBox.Text = west.ToString("F8", CultureInfo.InvariantCulture);
                CopernicusMinLatBox.Text = south.ToString("F8", CultureInfo.InvariantCulture);
                CopernicusMaxLonBox.Text = east.ToString("F8", CultureInfo.InvariantCulture);
                CopernicusMaxLatBox.Text = north.ToString("F8", CultureInfo.InvariantCulture);
                ProgressText.Text = $"Copernicus: область рассчитана из {points.Count:N0} точек MSK-25; запас 50 м. " +
                    $"WGS84 {west:F6}…{east:F6}° / {south:F6}…{north:F6}°. " +
                    "Проверьте границы перед загрузкой.";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось преобразовать MSK-25 в WGS84: " + ex.Message,
                    "Copernicus — ошибка координат", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void DownloadCopernicus_Click(object sender, RoutedEventArgs e)
        {
            string clientId = CopernicusClientIdBox.Text.Trim();
            string clientSecret = CopernicusClientSecretBox.Password;
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                MessageBox.Show("Введите OAuth Client ID и Client Secret вашего Copernicus Data Space аккаунта. Секрет не отправляйте в чат.",
                    "Copernicus — авторизация", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                double minLon = ReadNumber(CopernicusMinLonBox.Text, "Западная долгота");
                double minLat = ReadNumber(CopernicusMinLatBox.Text, "Южная широта");
                double maxLon = ReadNumber(CopernicusMaxLonBox.Text, "Восточная долгота");
                double maxLat = ReadNumber(CopernicusMaxLatBox.Text, "Северная широта");
                if (!int.TryParse(CopernicusWidthBox.Text, out int width) ||
                    !int.TryParse(CopernicusHeightBox.Text, out int height))
                    throw new ArgumentException("Размер пиксельной сетки должен быть целым числом.");

                var instance = CopernicusResolutionBox.SelectedIndex == 1
                    ? CopernicusDemInstance.Glo30 : CopernicusDemInstance.Glo90;
                var request = new CopernicusDemRequest(minLon, minLat, maxLon, maxLat,
                    width, height, instance);
                request.Validate();

                var dlg = new SaveFileDialog
                {
                    Title = "Сохранить высотную сетку Copernicus",
                    Filter = "GeoTIFF (*.tif)|*.tif",
                    FileName = instance == CopernicusDemInstance.Glo30
                        ? "Copernicus_GLO30.tif" : "Copernicus_GLO90.tif",
                    AddExtension = true,
                    DefaultExt = ".tif"
                };
                if (dlg.ShowDialog(this) != true) return;

                DownloadCopernicusButtonState(false);
                ProgressText.Text = "Copernicus: подключение к Data Space…";
                var progress = new Progress<string>(message => ProgressText.Text = message);
                try
                {
                    var client = new CopernicusDemClient();
                    var result = await client.DownloadGeoTiffAsync(clientId, clientSecret,
                        request, dlg.FileName, progress);
                    ExternalDemInfo.Text =
                        $"Copernicus {result.DemInstance}: {Path.GetFileName(result.GeoTiffPath)}; " +
                        $"{result.Width}×{result.Height}; WGS84 bbox " +
                        $"{result.MinLongitude:F6},{result.MinLatitude:F6} — " +
                        $"{result.MaxLongitude:F6},{result.MaxLatitude:F6}; " +
                        $"{result.VerticalDatum}. Метаданные: {Path.GetFileName(result.MetadataPath)}. " +
                        "Это отдельный DSM-источник; он не смешивался с полевыми точками и DTM.";
                    ProgressText.Text = "Copernicus: загрузка завершена. GeoTIFF сохранён; для включения в 3D нужна геопривязка и преобразование CRS проекта.";
                }
                finally
                {
                    CopernicusClientSecretBox.Clear();
                    DownloadCopernicusButtonState(true);
                }
            }
            catch (Exception ex)
            {
                CopernicusClientSecretBox.Clear();
                DownloadCopernicusButtonState(true);
                ProgressText.Text = "Copernicus: загрузка не выполнена — " + ex.Message;
                MessageBox.Show(ex.Message, "Ошибка Copernicus DEM", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void DownloadCopernicusButtonState(bool enabled)
        {
            foreach (var button in FindVisualChildren<System.Windows.Controls.Button>(this))
                if (button.Content?.ToString()?.Contains("Загрузить GeoTIFF", StringComparison.Ordinal) == true)
                    button.IsEnabled = enabled;
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is T typed) yield return typed;
                foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
            }
        }

        private void ImportDem_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Загрузить внешнюю высотную поверхность",
                Filter = "ESRI ASCII Grid (*.asc)|*.asc|Все файлы|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                _externalReference = SurfaceRaster.ReadEsriAscii(dlg.FileName);
                int valid = 0;
                foreach (double z in _externalReference.Values)
                    if (double.IsFinite(z) && z != _externalReference.NoDataValue) valid++;
                ExternalDemInfo.Text =
                    $"Внешний DEM загружен отдельно: {Path.GetFileName(dlg.FileName)}; " +
                    $"{_externalReference.Columns}×{_externalReference.Rows} ячеек; " +
                    $"валидных: {valid:N0}; шаг {_externalReference.CellSize:G} м. " +
                    "Перед сравнением проверьте CRS и высотный датум. Поверхность не смешивалась с точками.";
                ProgressText.Text = "Внешний DEM загружен как контрольный слой, без автоматического слияния.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка чтения DEM", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ClassifySelected(SurfacePointClass pointClass)
        {
            _suppressClassChangeNotifications = true;
            foreach (var row in PointsGrid.SelectedItems.OfType<SurfaceObservationRow>())
                row.Class = pointClass;
            _suppressClassChangeNotifications = false;
            PointsGrid.Items.Refresh();
            _result = null;
            UpdateCounts();
            PersistObservations();
        }

        private void AutoClassifyBySource_Click(object sender, RoutedEventArgs e)
        {
            int ground = 0, above = 0, unknown = 0;
            _suppressClassChangeNotifications = true;
            foreach (var row in Rows)
            {
                // Never overwrite an operator's explicit classification.
                if (row.Class != SurfacePointClass.Unknown) continue;
                var suggested = DsmDtmEngine.SuggestClassFromSource(row.Source);
                row.Class = suggested;
                if (suggested == SurfacePointClass.Ground) ground++;
                else if (suggested == SurfacePointClass.AboveGround) above++;
                else unknown++;
            }
            _suppressClassChangeNotifications = false;
            PointsGrid.Items.Refresh();
            _result = null;
            UpdateCounts();
            PersistObservations();
            ProgressText.Text = $"Автоклассификация по названиям слоёв: Ground {ground:N0}, AboveGround {above:N0}, Unknown {unknown:N0}. Бордюры и подпорные стенки оставлены на ручную проверку; CAD-геометрия не менялась.";
        }

        private void ClassifyGround_Click(object sender, RoutedEventArgs e) => ClassifySelected(SurfacePointClass.Ground);
        private void ClassifyAbove_Click(object sender, RoutedEventArgs e) => ClassifySelected(SurfacePointClass.AboveGround);
        private void ClassifyUnknown_Click(object sender, RoutedEventArgs e) => ClassifySelected(SurfacePointClass.Unknown);

        private void RemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = PointsGrid.SelectedItems.OfType<SurfaceObservationRow>().ToList();
            foreach (var row in selected) Rows.Remove(row);
            _result = null;
            UpdateCounts();
            ProgressText.Text = $"Из временного набора удалено точек: {selected.Count}. Исходный проект не изменён.";
        }

        private async void Build_Click(object sender, RoutedEventArgs e)
        {
            if (Rows.Count < 3)
            {
                MessageBox.Show("Для построения требуется минимум три высотные точки.", "DSM / DTM",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var options = new SurfaceGridOptions(
                    CellSize: ReadPositive(CellSizeBox.Text, "Размер ячейки"),
                    SearchRadius: ReadPositive(SearchRadiusBox.Text, "Радиус поиска"),
                    SpikeRadius: ReadNonNegative(SpikeRadiusBox.Text, "Радиус выброса"),
                    SpikeThreshold: ReadNonNegative(SpikeThresholdBox.Text, "Порог выброса"),
                    MinimumNeighbours: 3);
                var snapshot = Rows.Select(r => r.ToObservation()).ToList();
                ProgressText.Text = "Запуск построения. Исходные точки остаются в списке...";
                var progress = new Progress<string>(message => ProgressText.Text = message);
                var result = await Task.Run(() => DsmDtmEngine.Build(snapshot, options, progress));
                _result = result;
                _onSurfacesBuilt?.Invoke(result);
                ProgressText.Text = result.Dtm == null
                    ? result.GroundTinConflictingLocations > 0
                        ? $"DTM не построена: после исключения конфликтных XY осталось недостаточно согласованных точек Ground ({result.GroundTinConflictingLocations:N0} конфликтных мест)."
                        : "DSM построена. DTM не построена: недостаточно согласованных точек с явно заданным классом Ground."
                    : $"DSM и DTM построены; DTM TIN: {result.GroundTinTriangleCount:N0}, DSM TIN: {result.DsmTinTriangleCount:N0} треугольников. " +
                      (result.GroundTinConflictingLocations > 0
                          ? $"Конфликтных XY исключено: {result.GroundTinConflictingLocations:N0}. Проверьте эти места. "
                          : string.Empty) +
                      "Проверьте выбросы и NoData перед использованием.";
                string tinSummary = result.DtmTin == null
                    ? "TIN грунта: нет"
                    : $"TIN грунта: {result.GroundTinTriangleCount:N0} треугольников; площадь {result.DtmTin.AreaM2:N1} м²";
                SummaryText.Text =
                    $"Исходных точек: {result.Original.Count:N0} | " +
                    $"Ground: {result.GroundPointCount:N0} | AboveGround: {result.AboveGroundPointCount:N0} | " +
                    $"Unknown: {result.UnclassifiedPointCount:N0} | Выбросов: {result.SuspectedOutliers.Count:N0} | " +
                    $"Конфликтных XY Ground: {result.GroundTinConflictingLocations:N0} | " +
                    $"Площадь охвата TIN Ground: {result.GroundTinAreaM2:N0} м²; плотность: {(result.GroundPointsPerHectare > 0 ? result.GroundPointsPerHectare.ToString("N1", CultureInfo.CurrentCulture) + " точек/га" : "не рассчитана")}; " +
                    $"заполнение рамки: {result.GroundHullFillRatio:P1} | " +
                    $"{tinSummary} | DSM: {Describe(result.Dsm)} | DTM: {Describe(result.Dtm)}";
            }
            catch (Exception ex)
            {
                ProgressText.Text = "Построение остановлено: " + ex.Message;
                MessageBox.Show(ex.Message, "Не удалось построить поверхность", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static string Describe(SurfaceRaster? raster)
        {
            if (raster == null) return "нет";
            // Не материализуем миллионы ячеек в List<double>: это удваивало
            // пиковую память при выводе сводки крупных DSM/DTM.
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
            long validCount = 0;
            foreach (double z in raster.Values)
            {
                if (!double.IsFinite(z) || z == raster.NoDataValue) continue;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
                validCount++;
            }
            double maxX = raster.XllCorner + raster.Columns * raster.CellSize;
            double maxY = raster.YllCorner + raster.Rows * raster.CellSize;
            string zRange = validCount == 0 ? "Z: нет данных" : $"Z {minZ:F3}…{maxZ:F3} м";
            return $"{raster.Columns}×{raster.Rows}; X {raster.XllCorner:F3}…{maxX:F3}; " +
                   $"Y {raster.YllCorner:F3}…{maxY:F3}; {zRange}; шаг {raster.CellSize:G} м";
        }

        private static double ReadPositive(string text, string label)
        {
            double value = ReadNumber(text, label);
            if (value <= 0) throw new ArgumentException($"{label}: значение должно быть больше нуля.");
            return value;
        }

        private static double ReadNonNegative(string text, string label)
        {
            double value = ReadNumber(text, label);
            if (value < 0) throw new ArgumentException($"{label}: значение не может быть отрицательным.");
            return value;
        }

        private static double ReadNumber(string text, string label)
        {
            if (!double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                throw new ArgumentException($"{label}: введите корректное число.");
            return value;
        }

        private void ExportRaster(SurfaceRaster? raster, string title, string fileName)
        {
            if (raster == null)
            {
                MessageBox.Show("Эта поверхность ещё не построена.", title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new SaveFileDialog { Title = title, Filter = "ESRI ASCII Grid (*.asc)|*.asc", FileName = fileName };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                raster.WriteEsriAscii(dlg.FileName);
                ProgressText.Text = $"Экспортировано: {dlg.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка экспорта", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ExportDsm_Click(object sender, RoutedEventArgs e) => ExportRaster(_result?.Dsm, "Экспорт DSM", "DSM.asc");
        private void ExportDtm_Click(object sender, RoutedEventArgs e) => ExportRaster(_result?.Dtm, "Экспорт DTM", "DTM.asc");

        private void ExportPoints_Click(object sender, RoutedEventArgs e)
        {
            if (Rows.Count == 0)
            {
                MessageBox.Show("Рабочий набор XYZ пуст. Сначала добавьте точки из проекта или файла XYZ/CSV.",
                    "Экспорт XYZ", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new SaveFileDialog
            {
                Title = "Экспорт полного набора полевых точек",
                Filter = "CSV (*.csv)|*.csv",
                FileName = "Survey_XYZ.csv",
                AddExtension = true
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                using var writer = new StreamWriter(dlg.FileName, false, new System.Text.UTF8Encoding(true));
                writer.WriteLine("X;Y;Z;Class;Source");
                static string Csv(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
                foreach (var row in Rows)
                {
                    writer.WriteLine(
                        $"{row.X.ToString("R", CultureInfo.InvariantCulture)};" +
                        $"{row.Y.ToString("R", CultureInfo.InvariantCulture)};" +
                        $"{row.Z.ToString("R", CultureInfo.InvariantCulture)};" +
                        $"{row.Class};{Csv(row.Source)}");
                }
                ProgressText.Text = $"Полный набор XYZ экспортирован: {Rows.Count:N0} точек. Исходные координаты и классы сохранены.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка экспорта XYZ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ExportOutliers_Click(object sender, RoutedEventArgs e)
        {
            if (_result == null)
            {
                MessageBox.Show("Сначала постройте поверхность и выполните проверку выбросов.", "Экспорт выбросов",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new SaveFileDialog { Title = "Сохранить подозрительные точки", Filter = "CSV (*.csv)|*.csv", FileName = "Surface_outliers.csv" };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                using var writer = new StreamWriter(dlg.FileName, false, new System.Text.UTF8Encoding(true));
                writer.WriteLine("X;Y;Z;Class;Source");
                foreach (var p in _result.SuspectedOutliers)
                    writer.WriteLine($"{p.X.ToString("R", CultureInfo.InvariantCulture)};{p.Y.ToString("R", CultureInfo.InvariantCulture)};{p.Z.ToString("R", CultureInfo.InvariantCulture)};{p.Class};\"{(p.Source ?? string.Empty).Replace("\"", "\"\"")}\"");
                ProgressText.Text = $"Выбросы сохранены отдельно: {_result.SuspectedOutliers.Count:N0} шт.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка экспорта выбросов", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void UpdateCounts()
        {
            int ground = Rows.Count(p => p.Class == SurfacePointClass.Ground);
            int above = Rows.Count(p => p.Class == SurfacePointClass.AboveGround);
            int unknown = Rows.Count - ground - above;
            SummaryText.Text = $"Точек: {Rows.Count:N0} | Ground: {ground:N0} | AboveGround: {above:N0} | Unknown: {unknown:N0} | DSM: не построена | DTM: не построена";
        }
    }
}