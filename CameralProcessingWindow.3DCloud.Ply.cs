using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using SkiaSharp;
using ExpertNormCAD.Core;

namespace ExpertNormCAD;

public partial class CameralProcessingWindow
{
    private PlyPointCloudReader.PointCloud? _cameralDenseCloud;
    private readonly Dictionary<(int X, int Y), List<PlyPointCloudReader.Vertex>> _cameralDenseCloudGrid = new();
    private const double DenseCloudSnapCellMeters = 1.0;
    private const int DenseCloudDisplayLimit = 180_000;

    private async void BtnLoadDenseCloud2D_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите плотное облако точек",
            Filter = "Облака PLY (*.ply)|*.ply",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        BtnLoadDenseCloud2D.IsEnabled = false;
        try
        {
            TxtCameralStatus.Text = "Загружаю и прореживаю облако для основного холста…";
            var cloud = await Task.Run(() => PlyPointCloudReader.Load(dialog.FileName,
                maximumDisplayPoints: DenseCloudDisplayLimit));
            _cameralDenseCloud = cloud;
            RebuildDenseCloudSnapIndex(cloud);
            InvalidateSceneCache();
            TxtCameralStatus.Text = $"Облако показано на основном холсте: {cloud.VertexCount:N0} точек в файле, {cloud.DisplayVertices.Count:N0} точек в облегчённом отображении. Координаты E/N/H сохранены без преобразования.";
        }
        catch (Exception ex)
        {
            TxtCameralStatus.Text = "Не удалось загрузить облако: " + ex.Message;
        }
        finally
        {
            BtnLoadDenseCloud2D.IsEnabled = true;
        }
    }

    private void RebuildDenseCloudSnapIndex(PlyPointCloudReader.PointCloud cloud)
    {
        _cameralDenseCloudGrid.Clear();
        foreach (var vertex in cloud.DisplayVertices)
        {
            if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z)) continue;
            var key = ((int)Math.Floor(vertex.X / DenseCloudSnapCellMeters),
                       (int)Math.Floor(vertex.Y / DenseCloudSnapCellMeters));
            if (!_cameralDenseCloudGrid.TryGetValue(key, out var bucket))
                _cameralDenseCloudGrid[key] = bucket = new List<PlyPointCloudReader.Vertex>(8);
            bucket.Add(vertex);
        }
    }

    private void DrawCameralDenseCloud(SKCanvas canvas, double minE, double minN, double maxE, double maxN)
    {
        var cloud = _cameralDenseCloud;
        if (cloud == null || cloud.DisplayVertices.Count == 0) return;
        using var paint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
        float radius = Math.Clamp(0.75f * _zoom, 0.65f, 2.2f);
        foreach (var vertex in cloud.DisplayVertices)
        {
            if (vertex.X < minE || vertex.X > maxE || vertex.Y < minN || vertex.Y > maxN) continue;
            var screen = WorldToScreen(vertex.X, vertex.Y);
            paint.Color = vertex.HasColor
                ? new SKColor(vertex.R, vertex.G, vertex.B, 205)
                : new SKColor(125, 190, 210, 190);
            canvas.DrawCircle(screen.SX, screen.SY, radius, paint);
        }
    }

    private (double E, double N, double Distance)? FindDenseCloudSnap(double e, double n, double maximumDistance)
    {
        if (_cameralDenseCloudGrid.Count == 0 || maximumDistance <= 0) return null;
        maximumDistance = Math.Min(maximumDistance, 2.0); // Keep pointer snapping bounded on overview zooms.
        int minX = (int)Math.Floor((e - maximumDistance) / DenseCloudSnapCellMeters);
        int maxX = (int)Math.Floor((e + maximumDistance) / DenseCloudSnapCellMeters);
        int minY = (int)Math.Floor((n - maximumDistance) / DenseCloudSnapCellMeters);
        int maxY = (int)Math.Floor((n + maximumDistance) / DenseCloudSnapCellMeters);
        double best = maximumDistance;
        (double E, double N, double Distance)? result = null;
        for (int x = minX; x <= maxX; x++)
        for (int y = minY; y <= maxY; y++)
        {
            if (!_cameralDenseCloudGrid.TryGetValue((x, y), out var bucket)) continue;
            foreach (var vertex in bucket)
            {
                double dx = vertex.X - e, dy = vertex.Y - n;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < best)
                {
                    best = distance;
                    result = (vertex.X, vertex.Y, distance);
                }
            }
        }
        return result;
    }

    private bool TryGetDenseCloudHeight(double e, double n, double toleranceMeters, out double height)
    {
        height = 0;
        var snap = FindDenseCloudSnap(e, n, toleranceMeters);
        if (!snap.HasValue) return false;
        int cellX = (int)Math.Floor(snap.Value.E / DenseCloudSnapCellMeters);
        int cellY = (int)Math.Floor(snap.Value.N / DenseCloudSnapCellMeters);
        if (!_cameralDenseCloudGrid.TryGetValue((cellX, cellY), out var bucket)) return false;
        double best = toleranceMeters;
        bool found = false;
        foreach (var vertex in bucket)
        {
            double dx = vertex.X - e, dy = vertex.Y - n;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance <= best)
            {
                best = distance;
                height = vertex.Z;
                found = true;
            }
        }
        return found;
    }
}
