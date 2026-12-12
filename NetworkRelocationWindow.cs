using ExpertNormCAD.Core;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class NetworkRelocationWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly SKElement _canvas = new();
        private readonly ComboBox _cmbType = new();
        private readonly TextBlock _summary = new();
        private string _filter = "Все";

        public NetworkRelocationWindow(UnifiedProjectModel project)
        {
            _project = project;
            Title = "🔀 Схема перекладки инженерных сетей (отдельный лист)";
            Width = 1120;
            Height = 720;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));

            var root = new DockPanel { Margin = new Thickness(10) };

            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            top.Children.Add(new TextBlock { Text = "Сеть: ", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });

            _cmbType.Width = 220;
            foreach (var item in new[] { "Все", "Тепловые сети", "Водопровод", "Канализация", "Ливневая", "Электросети", "связи" })
                _cmbType.Items.Add(item);
            _cmbType.SelectedIndex = 0;
            _cmbType.SelectionChanged += (_, _) =>
            {
                _filter = _cmbType.SelectedItem?.ToString() ?? "Все";
                _canvas.InvalidateVisual();
            };
            top.Children.Add(_cmbType);

            _summary.Foreground = Brushes.LightSkyBlue;
            _summary.VerticalAlignment = VerticalAlignment.Center;
            _summary.Margin = new Thickness(16, 0, 0, 0);
            top.Children.Add(_summary);

            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var help = new TextBlock
            {
                Text = "Отдельный лист переустройства коммуникаций в зоне строительства автодороги. Выберите вид сети в списке выше, чтобы просмотреть конкретные участки выноса, их протяжённость и расчётную стоимость.",
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(help, Dock.Top);
            root.Children.Add(help);

            _canvas.PaintSurface += Canvas_PaintSurface;
            root.Children.Add(_canvas);
            Content = root;
        }

        private void Canvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(11, 18, 32));

            var road = _project.CadEntities.Where(x => x.LayerName is "ПР_Трасса_оптимум" or "ПР_Кромка" or "ПР_ПолосаОтвода").ToList();
            var relocs = _project.CadEntities
                .Where(x => x.LayerName == "ПР_Перекладка" && x.Points.Count >= 2)
                .Where(x => _filter == "Все" || (x.NetworkType ?? "").Contains(_filter, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var all = road.Concat(relocs).SelectMany(x => x.Points).ToList();
            using var font = new SKFont(SKTypeface.Default, 11f);
            using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };

            if (all.Count < 2 || relocs.Count == 0)
            {
                _summary.Text = "Участков перекладки по выбранному фильтру нет.";
                canvas.DrawText("Нет переустраиваемых участков сетей по выбранному фильтру.", 20, 36, SKTextAlign.Left, font, txt);
                return;
            }

            double minE = all.Min(p => p.X), maxE = all.Max(p => p.X);
            double minN = all.Min(p => p.Y), maxN = all.Max(p => p.Y);
            double midE = (minE + maxE) * 0.5, midN = (minN + maxN) * 0.5;
            double scale = Math.Clamp(Math.Min((w - 100) / Math.Max(15, maxE - minE), (h - 100) / Math.Max(15, maxN - minN)), 0.05, 35);

            SKPoint P(double x, double y) => new((float)((x - midE) * scale + w * 0.5), (float)(h * 0.5 - (y - midN) * scale));

            // Контур коридора дороги бледно-серым фоном
            using var roadPaint = new SKPaint { Color = new SKColor(148, 163, 184, 70), StrokeWidth = 1.4f, Style = SKPaintStyle.Stroke };
            foreach (var r in road)
            {
                using var pth = new SKPath();
                for (int i = 0; i < r.Points.Count; i++)
                {
                    var sp = P(r.Points[i].X, r.Points[i].Y);
                    if (i == 0) pth.MoveTo(sp); else pth.LineTo(sp);
                }
                canvas.DrawPath(pth, roadPaint);
            }

            double totalLen = 0;
            int idx = 1;
            foreach (var rel in relocs)
            {
                double len = 0;
                using var pth = new SKPath();
                for (int i = 0; i < rel.Points.Count; i++)
                {
                    var sp = P(rel.Points[i].X, rel.Points[i].Y);
                    if (i == 0) pth.MoveTo(sp);
                    else
                    {
                        pth.LineTo(sp);
                        len += Math.Sqrt(Math.Pow(rel.Points[i].X - rel.Points[i - 1].X, 2) + Math.Pow(rel.Points[i].Y - rel.Points[i - 1].Y, 2));
                    }
                }
                totalLen += len;

                using var relPaint = new SKPaint { Color = new SKColor(250, 204, 21), StrokeWidth = 2.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                canvas.DrawPath(pth, relPaint);

                var mid = rel.Points[rel.Points.Count / 2];
                var mp = P(mid.X, mid.Y);
                canvas.DrawText($"#{idx++} {rel.NetworkType}: L={len:F1} м", mp.X + 6, mp.Y - 4, SKTextAlign.Left, font, txt);
            }

            _summary.Text = $"Участков: {relocs.Count}  |  Суммарная длина перекладки: {totalLen:N1} м  |  Ориент. стоимость: {totalLen * 18500:N0} ₽";
        }
    }
}
