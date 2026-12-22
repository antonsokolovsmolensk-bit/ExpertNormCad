using ExpertNormCAD.Core;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ExpertNormCAD;

public partial class Hce600DtmWorkflowWindow : Window
{
    private readonly string _plyPath;
    private readonly IReadOnlyList<Hce600GroundControlPoint> _groundPoints;
    private readonly IReadOnlyList<Hce600GroundControlPoint> _checkPoints;
    private bool _running;

    public Hce600DtmWorkflowWindow(string plyPath,
        IReadOnlyList<Hce600GroundControlPoint> groundPoints,
        IReadOnlyList<Hce600GroundControlPoint> checkPoints)
    {
        InitializeComponent();
        _plyPath = Path.GetFullPath(plyPath);
        _groundPoints = groundPoints ?? Array.Empty<Hce600GroundControlPoint>();
        _checkPoints = checkPoints ?? Array.Empty<Hce600GroundControlPoint>();
        TxtDtmSource.Text = $"PLY: {_plyPath}{Environment.NewLine}Ground anchors: {_groundPoints.Count}; independent Check points: {_checkPoints.Count}.";
    }

    private async void BuildDtm_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (ChkConfirmDtmCoordinates.IsChecked != true)
        {
            MessageBox.Show(this, "Подтвердите совпадение CRS, единиц координат и вертикального датума.",
                "Проверка координат", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_groundPoints.Count < 3)
        {
            MessageBox.Show(this, "Для построения DTM нужны минимум три проверенных Ground-пикета.",
                "Недостаточно Ground-пикетов", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryParsePositive(TxtCellSize.Text, out double cellSize) ||
            !TryParsePositive(TxtSorVoxel.Text, out double voxelSize) ||
            !int.TryParse(TxtSorK.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) || k < 3 ||
            !TryParseNonNegative(TxtSorSigma.Text, out double sigma))
        {
            MessageBox.Show(this, "Проверьте параметры: шаг/voxel > 0, K ≥ 3, порог σ ≥ 0.",
                "Некорректные параметры", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IReadOnlyList<Hce600DtmWorkflowEngine.ExclusionPolygon> polygons;
        try { polygons = ParsePolygons(TxtExclusionPolygons.Text); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Полигоны исключения", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить очищенный рельеф HCE600",
            Filter = "ESRI ASCII Grid (*.asc)|*.asc",
            FileName = "HCE600_DTM.asc",
            InitialDirectory = Path.GetDirectoryName(_plyPath),
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;

        _running = true;
        BtnBuildDtm.IsEnabled = false;
        TxtDtmStatus.Text = "Подготовка SOR/PMF...";
        try
        {
            var options = new Hce600DtmWorkflowEngine.Options(
                CellSize: cellSize, SorVoxelSize: voxelSize, SorNeighbors: k,
                SorStandardDeviationMultiplier: sigma, MinimumIndependentCheckPoints: 5,
                MaximumVrmsMetersExclusive: 0.10);
            IProgress<string> progress = new Progress<string>(message => TxtDtmStatus.Text = message);
            var result = await Task.Run(() => Hce600DtmWorkflowEngine.Build(
                _plyPath, dialog.FileName, _groundPoints, _checkPoints, polygons,
                coordinateSystemsConfirmed: true, options, progress.Report, CancellationToken.None));
            TxtDtmStatus.Text = result.Message;
            MessageBox.Show(this,
                result.Message + Environment.NewLine + Environment.NewLine +
                $"DTM: {result.DtmPath}{Environment.NewLine}QA: {result.MetadataPath}" +
                Environment.NewLine + "PASS означает только прохождение заданного независимого VRMS-порога при достаточном числе точек; проверьте покрытие, классификацию и зоны вручную.",
                "Результат DTM HCE600", MessageBoxButton.OK,
                result.AccuracyStatus == "PASS_VRMS_LT_THRESHOLD" ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            TxtDtmStatus.Text = "DTM не создан: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Ошибка построения DTM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _running = false;
            BtnBuildDtm.IsEnabled = true;
        }
    }

    private static IReadOnlyList<Hce600DtmWorkflowEngine.ExclusionPolygon> ParsePolygons(string? text)
    {
        var result = new List<Hce600DtmWorkflowEngine.ExclusionPolygon>();
        var vertices = new List<Hce600DtmWorkflowEngine.PolygonVertex>();
        string name = "Зона исключения";
        void Finish()
        {
            if (vertices.Count == 0) return;
            if (vertices.Count < 3)
                throw new FormatException($"Полигон «{name}» содержит меньше трёх вершин.");
            result.Add(new Hce600DtmWorkflowEngine.ExclusionPolygon(name, vertices.ToArray()));
            vertices.Clear();
            name = $"Зона исключения {result.Count + 1}";
        }
        foreach (string raw in (text ?? string.Empty).Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) { Finish(); continue; }
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                Finish();
                name = line.TrimStart('#', ' ').Trim();
                if (name.Length == 0) name = $"Зона исключения {result.Count + 1}";
                continue;
            }
            string[] values = line.Split(new[] { ';', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (values.Length != 2 ||
                !double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double e) ||
                !double.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ||
                !double.IsFinite(e) || !double.IsFinite(n))
                throw new FormatException($"Неверная координата полигона: «{line}». Формат строки: E;N (метры, точка как десятичный разделитель).");
            vertices.Add(new Hce600DtmWorkflowEngine.PolygonVertex(e, n));
        }
        Finish();
        return result;
    }

    private static bool TryParsePositive(string value, out double number) =>
        TryParse(value, out number) && number > 0;

    private static bool TryParseNonNegative(string value, out double number) =>
        TryParse(value, out number) && number >= 0;

    private static bool TryParse(string value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
        double.IsFinite(number);
}