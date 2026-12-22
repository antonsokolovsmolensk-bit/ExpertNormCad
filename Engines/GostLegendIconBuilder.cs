using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Компактные смысловые пиктограммы верхнего уровня легенды.
    /// Это навигационные изображения разделов, а не замена нормативным знакам листового каталога.
    /// </summary>
    public static class GostLegendIconBuilder
    {
        public static Canvas BuildIcon(string section, string? subGroup = null)
        {
            var c = new Canvas { Width = 20, Height = 20 };
            string root = (section ?? string.Empty).ToLowerInvariant();
            string key = (subGroup ?? string.Empty).ToLowerInvariant();
            var color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                root.Contains("опор") ? "#F97316" :
                root.Contains("рельеф") ? "#FBBF24" :
                root.Contains("гидр") ? "#38BDF8" :
                root.Contains("насел") ? "#FB923C" :
                root.Contains("пром") ? "#C084FC" :
                root.Contains("дорож") ? "#E2E8F0" :
                root.Contains("раст") ? "#4ADE80" :
                root.Contains("границ") ? "#E879F9" : "#60A5FA"));

            void Add(UIElement shape, double x, double y)
            {
                Canvas.SetLeft(shape, x); Canvas.SetTop(shape, y); c.Children.Add(shape);
            }
            void Line(double x1, double y1, double x2, double y2, double w = 1.4, bool dash = false)
            {
                var l = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = color, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                if (dash) l.StrokeDashArray = new DoubleCollection { 2, 1.5 };
                c.Children.Add(l);
            }
            void Circle(double x, double y, double r, bool fill = false)
            {
                Add(new Ellipse { Width = r * 2, Height = r * 2, Stroke = color, StrokeThickness = 1.3, Fill = fill ? color : Brushes.Transparent }, x-r, y-r);
            }
            void Rect(double x, double y, double w, double h, bool fill = false)
            {
                Add(new Rectangle { Width = w, Height = h, Stroke = color, StrokeThickness = 1.2, Fill = fill ? new SolidColorBrush(Color.FromArgb(55, ((SolidColorBrush)color).Color.R, ((SolidColorBrush)color).Color.G, ((SolidColorBrush)color).Color.B)) : Brushes.Transparent }, x, y);
            }
            void Poly(Point[] points, bool fill = false)
            {
                c.Children.Add(new Polygon { Points = new PointCollection(points), Stroke = color, StrokeThickness = 1.3, Fill = fill ? new SolidColorBrush(Color.FromArgb(65, ((SolidColorBrush)color).Color.R, ((SolidColorBrush)color).Color.G, ((SolidColorBrush)color).Color.B)) : Brushes.Transparent });
            }
            void Wave(double y)
            {
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,y), new(5,y-1.5), new(9,y+1), new(13,y-1.5), new(19,y) }, Stroke = color, StrokeThickness = 1.2 });
            }
            void Factory()
            {
                Rect(2, 10, 16, 8, true);
                Poly(new[] { new Point(2,10), new Point(6,7), new Point(9,10), new Point(13,7), new Point(18,10) });
                Rect(3, 3, 2.5, 7, true); Rect(15, 1, 2.5, 9, true);
                for (int x = 5; x <= 14; x += 5) Rect(x, 13, 2.5, 3);
            }
            void City()
            {
                Rect(1, 10, 5, 9, true); Rect(7, 5, 6, 14, true); Rect(14, 8, 5, 11, true);
                for (int x = 3; x <= 16; x += 5)
                {
                    Rect(x, 8, 1.4, 1.4, true);
                    Rect(x, 12, 1.4, 1.4, true);
                }
                Line(0, 19, 20, 19, 1.2);
            }
            void House()
            {
                // План здания сверху: прямоугольный контур и внутренние оси.
                // Без декоративной наклонной крыши — она похожа на посторонний знак.
                Rect(3, 3, 14, 14);
                Line(10, 3, 10, 17, 1.0);
                Line(3, 10, 17, 10, 1.0);
                Rect(8, 8, 4, 4, true);
            }
            void Road()
            {
                Line(4, 1, 4, 19, 1.8); Line(16, 1, 16, 19, 1.8);
                Line(10, 2, 10, 6, 1.1, true); Line(10, 9, 10, 13, 1.1, true); Line(10, 16, 10, 19, 1.1, true);
            }
            void PipeSection()
            {
                Line(2, 7, 18, 7, 2.1); Line(2, 13, 18, 13, 2.1);
                Circle(10, 10, 2.5); Line(2, 16, 18, 16, 0.8, true);
            }
            void OverheadLine()
            {
                Line(3, 5, 3, 18, 1.5); Line(17, 5, 17, 18, 1.5);
                Line(1, 6, 19, 6, 1.5); Line(3, 6, 10, 9, 1.1); Line(10, 9, 17, 6, 1.1);
                Line(0, 3, 6, 3, 1.1); Line(14, 3, 20, 3, 1.1);
            }

            // Подразделы получают собственную предметную графику.
            if (key.Contains("площад") || key.Contains("озер") || key.Contains("водоём") || key.Contains("водоем"))
            {
                Poly(new[] { new Point(1,8), new Point(5,3), new Point(16,4), new Point(19,10), new Point(15,17), new Point(4,16) }, true);
                Wave(8); Wave(13);
            }
            else if (key.Contains("линей") || key.Contains("река") || key.Contains("руч")) { Wave(7); Wave(12); }
            else if (key.Contains("гидротех") || key.Contains("плотин") || key.Contains("дамб"))
            {
                Rect(2, 7, 16, 5, true); Line(3, 5, 17, 5, 1.5); Wave(16);
            }
            else if (key.Contains("источник") || key.Contains("родник") || key.Contains("скваж"))
            {
                Circle(10, 9, 4); Wave(15); Line(10, 2, 10, 4);
            }
            else if (key.Contains("дна") || key.Contains("глубин"))
            {
                Circle(5, 14, 2, true); Line(5, 12, 5, 5); Line(5, 5, 12, 5); Line(12, 5, 12, 9); Line(12, 9, 16, 9);
            }
            else if (key.Contains("город") || key.Contains("посёл") || key.Contains("посел") || key.Contains("пгт") || key.Contains("насел"))
                City();
            else if (key.Contains("квартал") || key.Contains("части кварт"))
            {
                Rect(2, 2, 16, 16); Rect(5, 5, 4, 4, true); Rect(11, 5, 4, 4, true); Rect(5, 11, 4, 4, true); Rect(11, 11, 4, 4, true);
            }
            else if (key.Contains("строен") || key.Contains("дом") || key.Contains("здан")) House();
            else if (key.Contains("улиц") || key.Contains("проезд") || key.Contains("дорог")) Road();
            else if (key.Contains("переход")) { Road(); for (int x = 6; x <= 14; x += 3) Line(x, 8, x, 12, 1.5); }
            else if (key.Contains("пешеход") || key.Contains("лестниц") || key.Contains("тротуар"))
            {
                for (int y = 4; y <= 16; y += 4) Line(4, y, 16, y, 1.5);
                Line(4, 4, 4, 17); Line(16, 4, 16, 17);
            }
            else if (key.Contains("пром") || key.Contains("предприят") || key.Contains("завод")) Factory();
            else if (key.Contains("соц") || key.Contains("культур") || key.Contains("спец"))
            {
                Rect(2, 7, 16, 11, true); Poly(new[] { new Point(1,7), new Point(10,2), new Point(19,7) });
                Rect(8, 12, 4, 6); Line(4, 9, 16, 9);
            }
            else if (key.Contains("труб")) PipeSection();
            else if (key.Contains("кабел") || key.Contains("воздуш")) OverheadLine();
            else if (key.Contains("элект") || key.Contains("связ"))
            {
                OverheadLine(); Poly(new[] { new Point(12,1), new Point(9,8), new Point(12,8), new Point(9,15), new Point(16,6), new Point(13,6) });
            }
            else if (key.Contains("опор") || key.Contains("репер") || key.Contains("геодез") || key.Contains("пункт"))
            {
                Line(10, 1, 10, 19, 1.2); Line(2, 7, 18, 7, 1.2); Line(10, 7, 3, 18, 1.2); Line(10, 7, 17, 18, 1.2); Circle(10, 7, 2.3, true);
            }
            else if (key.Contains("рельеф") || key.Contains("горизонт") || key.Contains("отмет"))
            {
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,5), new(5,3), new(10,5), new(15,3), new(19,5) }, Stroke = color, StrokeThickness = 1.2 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,10), new(5,8), new(10,10), new(15,8), new(19,10) }, Stroke = color, StrokeThickness = 1.2 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,15), new(5,13), new(10,15), new(15,13), new(19,15) }, Stroke = color, StrokeThickness = 1.2 });
                Circle(10, 10, 2, true);
            }
            else if (key.Contains("гидр") || key.Contains("вод") || key.Contains("озер"))
            {
                Poly(new[] { new Point(1,7), new Point(5,3), new Point(16,4), new Point(19,10), new Point(15,17), new Point(4,16) }, true); Wave(9); Wave(14);
            }
            else if (key.Contains("насел")) City();
            else if (key.Contains("пром")) Factory();
            else if (key.Contains("дорож")) Road();
            else if (key.Contains("раст") || key.Contains("грунт"))
            {
                Circle(10, 7, 5, true); Line(10, 11, 10, 19, 1.6); Line(6, 14, 10, 11); Line(14, 14, 10, 11);
            }
            else if (key.Contains("границ") || key.Contains("огражд"))
            {
                Line(1, 11, 19, 11, 1.5); for (int x = 3; x <= 17; x += 4) Line(x, 5, x, 17, 1.3);
            }
            else if (key.Contains("подпис")) { var t = new TextBlock { Text = "А", Foreground = color, FontWeight = FontWeights.Bold, FontSize = 16 }; Add(t, 3, 1); Line(2, 18, 18, 18, 1); }
            // Корневые разделы получают разные узнаваемые пиктограммы.
            // Не используем декоративную схему «квадрат с кружком» для всех категорий.
            else if (root.Contains("опор")) 
            {
                Line(10, 1, 10, 19, 1.4); Line(2, 7, 18, 7, 1.4);
                Line(10, 7, 3, 18, 1.2); Line(10, 7, 17, 18, 1.2);
                Poly(new[] { new Point(10, 2), new Point(13, 7), new Point(10, 12), new Point(7, 7) });
            }
            else if (root.Contains("рельеф"))
            {
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,6), new(5,3), new(9,6), new(13,3), new(19,6) }, Stroke = color, StrokeThickness = 1.5 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,12), new(5,9), new(9,12), new(13,9), new(19,12) }, Stroke = color, StrokeThickness = 1.5 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(1,18), new(5,15), new(9,18), new(13,15), new(19,18) }, Stroke = color, StrokeThickness = 1.5 });
            }
            else if (root.Contains("гидр")) { Poly(new[] { new Point(1,7), new Point(5,3), new Point(16,4), new Point(19,10), new Point(15,17), new Point(4,16) }, true); Wave(8); Wave(13); }
            else if (root.Contains("насел")) City();
            else if (root.Contains("пром")) Factory();
            else if (root.Contains("дорож")) Road();
            else if (root.Contains("раст")) { Line(10, 18, 10, 8, 1.8); Line(10, 12, 5, 8, 1.5); Line(10, 14, 15, 9, 1.5); Poly(new[] { new Point(10,1), new Point(4,9), new Point(16,9) }, true); }
            else if (root.Contains("границ")) { Line(1, 12, 19, 12, 1.6); for (int x = 3; x <= 17; x += 4) { Line(x, 5, x, 18, 1.4); } }
            else if (root.Contains("подпис")) { var t = new TextBlock { Text = "А", Foreground = color, FontWeight = FontWeights.Bold, FontSize = 16 }; Add(t, 3, 1); Line(2, 18, 18, 18, 1); }
            else
            {
                // «Прочие объекты»: ромб с перекрестием, а не круг внутри рамки.
                Poly(new[] { new Point(10,1), new Point(19,10), new Point(10,19), new Point(1,10) });
                Line(5, 10, 15, 10, 1.4); Line(10, 5, 10, 15, 1.4);
            }

            return c;
        }
    }
}
