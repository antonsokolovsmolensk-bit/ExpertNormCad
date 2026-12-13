using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ExpertNormCAD.Engines
{
    /// <summary>Читаемые пиктограммы для разделов и подразделов легенды. Листовые знаки остаются по каталогу ГОСТ.</summary>
    public static class GostLegendIconBuilder
    {
        public static Canvas BuildIcon(string section, string? subGroup = null)
        {
            var canvas = new Canvas { Width = 30, Height = 30 };
            string key = (subGroup ?? section).ToLowerInvariant();
            string root = section.ToLowerInvariant();
            Brush color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                root.Contains("опор") ? "#F97316" :
                root.Contains("рельеф") ? "#FBBF24" :
                root.Contains("гидр") ? "#38BDF8" :
                root.Contains("насел") ? "#FB923C" :
                root.Contains("пром") ? "#C084FC" :
                root.Contains("дорож") ? "#E2E8F0" :
                root.Contains("раст") ? "#4ADE80" :
                root.Contains("границ") ? "#E879F9" : "#60A5FA"));

            void Line(double x1, double y1, double x2, double y2, double width = 2, bool dash = false)
            {
                var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = color, StrokeThickness = width, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                if (dash) line.StrokeDashArray = new DoubleCollection { 2.5, 1.8 };
                canvas.Children.Add(line);
            }
            void Circle(double x, double y, double radius, bool filled = false)
            {
                var shape = new Ellipse { Width = radius * 2, Height = radius * 2, Stroke = color, StrokeThickness = 1.8, Fill = filled ? color : Brushes.Transparent };
                Canvas.SetLeft(shape, x - radius); Canvas.SetTop(shape, y - radius); canvas.Children.Add(shape);
            }
            void Rect(double x, double y, double w, double h, bool filled = false)
            {
                var shape = new Rectangle { Width = w, Height = h, Stroke = color, StrokeThickness = 1.7, Fill = filled ? new SolidColorBrush(Color.FromArgb(45, ((SolidColorBrush)color).Color.R, ((SolidColorBrush)color).Color.G, ((SolidColorBrush)color).Color.B)) : Brushes.Transparent };
                Canvas.SetLeft(shape, x); Canvas.SetTop(shape, y); canvas.Children.Add(shape);
            }
            void Wave(double y, double offset)
            {
                var p = new Polyline { Points = new PointCollection { new(2, y), new(7, y - 3 + offset), new(13, y + 2), new(19, y - 3 + offset), new(28, y) }, Stroke = color, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
                canvas.Children.Add(p);
            }

            if (key.Contains("жд") || key.Contains("железн"))
            {
                Line(3, 5, 27, 5, 2); Line(3, 24, 27, 24, 2);
                for (double x = 5; x <= 25; x += 5) Line(x, 3, x, 26, 1.4);
            }
            else if (key.Contains("мост") || key.Contains("путепровод"))
            {
                Line(2, 10, 28, 10, 2.2); Line(2, 18, 28, 18, 2.2);
                Line(7, 10, 7, 25, 1.5); Line(23, 10, 23, 25, 1.5);
            }
            else if (key.Contains("колод") || key.Contains("люк"))
            {
                Circle(15, 15, 10); Circle(15, 15, 5); Line(10, 15, 20, 15, 1.2);
            }
            else if (key.Contains("отмет") || key.Contains("съёмоч") || key.Contains("съемоч"))
            {
                Line(15, 2, 15, 28, 1.3); Line(2, 15, 28, 15, 1.3); Circle(15, 15, 6); Circle(15, 15, 2, true);
            }
            else if (key.Contains("кабел"))
            {
                Line(3, 15, 27, 15, 2, true); Circle(8, 15, 2, true); Circle(22, 15, 2, true);
            }
            else if (key.Contains("труб") || key.Contains("подзем"))
            {
                Line(3, 10, 27, 10, 2); Line(3, 20, 27, 20, 2); Circle(15, 15, 3);
            }
            if (key.Contains("пункт") || key.Contains("репер") || key.Contains("обосн") || root.Contains("опор"))
            {
                Line(15, 2, 15, 28, 1.5); Line(2, 15, 28, 15, 1.5); Circle(15, 15, 6); Circle(15, 15, 2.2, true);
            }
            else if (key.Contains("горизонт") || key.Contains("откос") || key.Contains("рельеф") || root.Contains("рельеф"))
            {
                Wave(8, 0); Wave(15, 1); Wave(22, 0);
            }
            else if (key.Contains("вод") || key.Contains("гидро") || key.Contains("река") || key.Contains("озер") || root.Contains("гидр"))
            {
                Wave(8, 0); Wave(16, 1); Wave(24, 0);
            }
            else if (key.Contains("улиц") || key.Contains("дорог") || key.Contains("тротуар") || key.Contains("покрыт") || key.Contains("мост") || root.Contains("дорож"))
            {
                Line(5, 2, 5, 28, 2); Line(25, 2, 25, 28, 2);
                for (double y = 5; y < 27; y += 8) Line(15, y, 15, y + 4, 2);
            }
            else if (key.Contains("лес") || key.Contains("кустар") || key.Contains("луг") || key.Contains("раст") || key.Contains("грунт") || root.Contains("раст"))
            {
                Circle(15, 9, 6); Circle(9, 15, 4); Circle(21, 15, 4); Line(15, 17, 15, 28, 2.5);
            }
            else if (key.Contains("здан") || key.Contains("строен") || key.Contains("квартал") || key.Contains("город") || key.Contains("посел") || key.Contains("населен") || root.Contains("населен"))
            {
                Rect(2, 13, 11, 14); Rect(16, 6, 12, 21);
                Line(2, 13, 7.5, 8, 1.7); Line(7.5, 8, 13, 13, 1.7);
                Circle(22, 13, 1.4, true);
            }
            else if (key.Contains("кабел") || key.Contains("труб") || key.Contains("сет") || key.Contains("пром") || key.Contains("коммун") || root.Contains("пром"))
            {
                Rect(3, 13, 24, 13); Line(3, 13, 9, 7); Line(9, 7, 15, 13); Line(15, 13, 21, 7); Line(21, 7, 27, 13);
                Line(7, 13, 7, 3); Line(23, 13, 23, 3);
            }
            else if (key.Contains("огражд") || key.Contains("забор") || key.Contains("границ") || root.Contains("границ"))
            {
                Line(2, 15, 28, 15, 2.2); for (double x = 4; x <= 26; x += 5.5) Line(x, 8, x, 22, 1.8);
            }
            else if (key.Contains("подпис"))
            {
                var label = new TextBlock { Text = "А", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = color };
                Canvas.SetLeft(label, 6); Canvas.SetTop(label, 1); canvas.Children.Add(label);
            }
            else
            {
                var p = new Polygon { Points = new PointCollection { new(15, 2), new(27, 9), new(27, 22), new(15, 29), new(3, 22), new(3, 9), new(15, 2) }, Stroke = color, StrokeThickness = 1.8, Fill = Brushes.Transparent };
                canvas.Children.Add(p); Line(15, 2, 15, 29, 1.2); Line(3, 9, 15, 16, 1.2); Line(27, 9, 15, 16, 1.2);
            }
            return canvas;
        }
    }
}
