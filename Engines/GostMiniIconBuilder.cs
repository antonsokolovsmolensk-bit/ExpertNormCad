using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ExpertNormCAD.Engines
{
    public static class GostMiniIconBuilder
    {
        public static Canvas BuildIcon(ObjClassifierItem item, Brush stroke, Brush fill)
        {
            var c = new Canvas { Width = 28, Height = 28 };
            string code = item.Code ?? "";

            void Line(double x1, double y1, double x2, double y2, double w = 1.4, bool dash = false)
            {
                var l = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = w };
                if (dash) l.StrokeDashArray = new DoubleCollection { 2.5, 1.5 };
                c.Children.Add(l);
            }
            void Circle(double cx, double cy, double r, bool filled = false, double w = 1.4)
            {
                var e = new Ellipse { Width = r * 2, Height = r * 2, Stroke = stroke, StrokeThickness = w, Fill = filled ? stroke : fill };
                Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
                c.Children.Add(e);
            }
            void Label(string txt, double x, double y, double sz = 8.5)
            {
                var tb = new TextBlock { Text = txt, Foreground = stroke, FontSize = sz, FontWeight = FontWeights.Bold };
                Canvas.SetLeft(tb, x); Canvas.SetTop(tb, y);
                c.Children.Add(tb);
            }

            if (code.StartsWith("ВОД_") || code == "ВОД_СЕТЬ" || code == "ГИДРАНТ" || code == "АРМАТУРА_ВОД" || code == "ВОДОМЕР")
            {
                Line(3, 10, 25, 10, 1.8); Line(3, 18, 25, 18, 1.8);
                if (code == "ГИДРАНТ") { Line(14, 4, 14, 10, 1.5); Circle(14, 4, 3, false, 1.2); }
                else if (code == "АРМАТУРА_ВОД") { Circle(14, 14, 5, false, 1.5); Line(10, 14, 18, 14, 1.2); }
                else if (code == "ВОДОМЕР") { Circle(14, 14, 5, false, 1.5); Label("В", 11, 9, 7); }
                else { Circle(14, 14, 2, true, 1.0); }
            }
            else if (code.StartsWith("КАН_") || code == "ДРЕНАЖ_СЕТЬ" || code == "КОЛОДЕЦ_КАН" || code == "КНС")
            {
                Line(3, 10, 25, 10, 1.8); Line(3, 18, 25, 18, 1.8);
                if (code == "КНС") { var b = new Rectangle { Width = 12, Height = 12, Stroke = stroke, Fill = fill, StrokeThickness = 1.4 }; Canvas.SetLeft(b, 8); Canvas.SetTop(b, 8); c.Children.Add(b); Label("КНС", 7, 1, 6.5); }
                else if (code == "КОЛОДЕЦ_КАН") { Circle(14, 14, 6, false, 1.5); Circle(14, 14, 2, false, 1.0); }
                else { Circle(14, 14, 2.2, true, 1.0); }
            }
            else if (code == "ТЕПЛОСЕТЬ" || code == "ТЕПЛОКАМЕРА")
            {
                Line(3, 9, 25, 9, 2.0); Line(3, 19, 25, 19, 2.0);
                if (code == "ТЕПЛОКАМЕРА") { Circle(14, 14, 5, false, 1.4); Label("Т", 11, 9, 7); }
            }
            else if (code == "ГАЗОПРОВОД" || code == "ГРП")
            {
                Line(3, 14, 25, 14, 1.8, true);
                if (code == "ГРП") { var b = new Rectangle { Width = 13, Height = 12, Stroke = stroke, Fill = fill, StrokeThickness = 1.4 }; Canvas.SetLeft(b, 7.5); Canvas.SetTop(b, 8); c.Children.Add(b); Label("ГРП", 8, 1, 7); }
                else { Circle(14, 14, 2.2, true, 1.0); }
            }
            else if (code == "ВЛ_СЕТЬ" || code == "ВЛ_СВЯЗЬ")
            {
                Line(4, 5, 4, 25, 1.6); Line(24, 5, 24, 25, 1.6);
                Line(1, 7, 8, 7, 1.4); Line(20, 7, 27, 7, 1.4);
                c.Children.Add(new Polyline { Points = new PointCollection { new(4,7), new(9,13), new(14,15), new(19,13), new(24,7) }, Stroke = stroke, StrokeThickness = 1.6 });
                Circle(9, 13, 1.3, true); Circle(19, 13, 1.3, true);
            }
            else if (code.StartsWith("КАБЕЛЬ_") || code == "71100030")
            {
                Line(2, 5, 26, 5, 1.1, true); Circle(14, 16, 4.2, false, 1.6); Circle(14, 16, 1.7, true, 1.0);
                if (code == "КАБЕЛЬ_СИЛ") Label("⚡", 18, 8, 8);
                else { Circle(9, 16, 1.1, true, 0.8); Circle(19, 16, 1.1, true, 0.8); }
            }
            else if (code == "УЛ_МАГ_ОСЬ" || code == "УЛ_МЕСТ_ОСЬ" || code == "ПРОЕЗД_ДВОР")
            {
                Line(4, 4, 4, 24, 1.8); Line(24, 4, 24, 24, 1.8);
                Line(14, 4, 14, 9, 1.2, true); Line(14, 12, 14, 17, 1.2, true); Line(14, 20, 14, 24, 1.2, true);
                if (code == "УЛ_МАГ_ОСЬ") { Line(1, 4, 1, 24, 0.8); Line(27, 4, 27, 24, 0.8); }
                else if (code == "ПРОЕЗД_ДВОР") { Line(8, 4, 8, 24, 0.8, true); Line(20, 4, 20, 24, 0.8, true); }
            }
            else if (code == "ДВОР_ТЕР" || code == "ПЛОЩАДЬ_УЛ")
            {
                var a = new Rectangle { Width = 20, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.4 };
                Canvas.SetLeft(a, 4); Canvas.SetTop(a, 7); c.Children.Add(a);
                if (code == "ДВОР_ТЕР") { Circle(9, 14, 2, false); Circle(19, 14, 2, false); }
                else { Line(14, 8, 14, 20, 1.0, true); }
            }
            else if (code == "УГОЛ_GCP")
            {
                Line(14, 2, 14, 26, 1.2); Line(2, 14, 26, 14, 1.2); Circle(14, 14, 6, false, 1.5); Circle(14, 14, 2, true, 1.2);
            }
            else if (code == "ОТМ" || code == "ДНО_ВОДОЕМА")
            {
                Circle(14, 16, 3, true, 1.3); Label("H", 17, 3, 8);
            }
            else if (code == "КР_КОЛ" || code == "ЛЮК" || code == "ДНО_КОЛОДЦА")
            {
                Circle(14, 14, 10, false, 1.8); Circle(14, 14, 5, false, 1.4);
                if (code != "КР_КОЛ") Line(10, 14, 18, 14, 1.1);
            }
            else if (code == "НОГА" || code == "КАМ_УПОР")
            {
                Line(4, 24, 24, 24, 1.8); Line(14, 4, 14, 24, 1.8); Line(14, 12, 24, 24, 1.8);
            }
            else if (code == "31200010" || code == "ПОДОШ" || code == "ПРОМОИН" || code == "ПОД_СТ" || code == "ПОД_СТ_НИЗ" || code == "КИРП_КЛАД")
            {
                Line(3, 8, 25, 8, 1.7); Line(3, 20, 25, 20, 1.7);
                if (code == "ПРОМОИН") { Line(5, 8, 9, 14, 1.2); Line(9, 14, 14, 8, 1.2); Line(14, 8, 19, 14, 1.2); }
                else if (code == "КИРП_КЛАД") { for (double x = 5; x < 24; x += 6) Line(x, 9, x, 19, 0.8); }
                else Line(6, 8, 6, 20, 1.0, true);
            }
            else if (code == "61200020" || code == "91200010")
            {
                c.Children.Add(new Polygon { Points = new PointCollection { new(4, 22), new(10, 8), new(14, 15), new(19, 5), new(25, 22) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 });
            }
            else if (code == "ДОР_МАГ" || code == "ДОР_ГР" || code == "ПЛИТА")
            {
                var surface = new Rectangle { Width = 20, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(surface, 4); Canvas.SetTop(surface, 7); c.Children.Add(surface);
                if (code == "ДОР_МАГ") { Line(6, 14, 22, 14, 1.1, true); }
                else if (code == "ДОР_ГР") { for (double x = 7; x < 23; x += 4) Circle(x, 11 + (x % 2), 0.8, true, 0.7); }
                else { for (double x = 8; x < 22; x += 6) Line(x, 8, x, 20, 0.9); Line(5, 14, 23, 14, 0.9); }
            }
            else if (code == "ДОМ" || code == "ГАРАЖ" || code == "ПАВИЛЬОН" || code == "ТП")
            {
                var building = new Rectangle { Width = 19, Height = 13, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(building, 4); Canvas.SetTop(building, 12); c.Children.Add(building);
                Line(4, 12, 13, 4, 1.5); Line(13, 4, 23, 12, 1.5);
                if (code == "ГАРАЖ") { var door = new Rectangle { Width = 7, Height = 7, Stroke = stroke, Fill = Brushes.Transparent }; Canvas.SetLeft(door, 10); Canvas.SetTop(door, 18); c.Children.Add(door); }
                else if (code == "ТП") Label("ТП", 8, 15, 7);
                else if (code == "ПАВИЛЬОН") Line(4, 10, 23, 10, 1.0);
            }
            else if (code == "ВОРОТА" || code == "ЗАБ")
            {
                Line(3, 13, 25, 13, 1.8);
                for (double x = 5; x < 25; x += 5) Line(x, 7, x, 21, 1.5);
                if (code == "ВОРОТА") { Line(10, 7, 10, 21, 1.8); Line(20, 7, 20, 21, 1.8); }
            }
            else if (code == "ШАГ" || code == "СТЕНД" || code == "ЛЕСТН")
            {
                if (code == "ЛЕСТН") { for (double y = 7; y <= 22; y += 4) Line(5, y, 23, y, 1.4); }
                else { Line(7, 4, 7, 24, 1.6); Line(7, 5, 24, 5, 1.6); var board = new Rectangle { Width = 14, Height = 10, Stroke = stroke, Fill = fill }; Canvas.SetLeft(board, 9); Canvas.SetTop(board, 7); c.Children.Add(board); }
            }
            else if (code == "МОЛНИЕОТВОД" || code == "НАСОС" || code == "КОЛОНКА")
            {
                Circle(14, 7, 4, false, 1.5); Line(14, 11, 14, 25, 1.6); Line(8, 25, 20, 25, 1.2);
                if (code == "МОЛНИЕОТВОД")
                {
                    c.Children.Add(new Polygon { Points = new PointCollection { new(18, 2), new(10, 14), new(15, 14), new(11, 25), new(22, 10), new(17, 10) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.2 });
                }
                else if (code == "КОЛОНКА") Line(14, 15, 22, 15, 1.3);
                else Circle(14, 16, 2.4, true, 1.0);
            }
            else if (code == "ЛИВН" || code == "ТРУБА" || code == "ЛИВН_ДНО" || code == "ЛИВН_СЕТЬ_СУЩ")
            {
                Line(3, 11, 25, 11, 2.0); Line(3, 18, 25, 18, 2.0);
                if (code == "ЛИВН_ДНО") Circle(14, 14, 2.3, true, 1.0);
            }
            else if (code == "БЕТ_БЛОК")
            {
                var block = new Rectangle { Width = 18, Height = 11, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(block, 5); Canvas.SetTop(block, 9); c.Children.Add(block);
            }
            else if (code == "ДОР_ПЧ" || code == "ТР" || code == "ОТМОСТКА" || code == "СТОЯНКА" || code == "ПЕШ_ПЕРЕХ" || code == "РАЗД_ПОЛОСА")
            {
                var area = new Rectangle { Width = 20, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(area, 4); Canvas.SetTop(area, 7); c.Children.Add(area);
                if (code == "ПЕШ_ПЕРЕХ")
                    for (double x = 7; x <= 20; x += 5) Line(x, 8, x, 20, 1.2);
                else if (code == "СТОЯНКА")
                    for (double x = 7; x <= 21; x += 6) Line(x, 9, x, 19, 1.0, true);
                else if (code == "РАЗД_ПОЛОСА")
                    Line(6, 14, 22, 14, 1.2, true);
            }
            else if (code == "ОБОЧ" || code == "КЮВЕТ" || code == "ЛОТОК" || code == "СМЕНА_ПОКР" || code == "ДОР_ОСЬ" || code == "ПЕШ_ДОР")
            {
                Line(3, 10, 25, 10, 1.6, code == "СМЕНА_ПОКР");
                Line(3, 18, 25, 18, 1.2, true);
                if (code == "КЮВЕТ" || code == "ЛОТОК")
                {
                    Line(5, 10, 10, 18, 1.2); Line(10, 18, 15, 10, 1.2); Line(15, 10, 20, 18, 1.2);
                }
            }
            else if (code == "ДОР_ЗНАК")
            {
                c.Children.Add(new Polygon { Points = new PointCollection { new(14, 3), new(24, 23), new(4, 23) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 });
                Line(14, 9, 14, 17, 1.2);
            }
            else if (code == "СВЕТОФОР")
            {
                var housing = new Rectangle { Width = 9, Height = 22, RadiusX = 2, RadiusY = 2, Stroke = stroke, Fill = fill, StrokeThickness = 1.4 };
                Canvas.SetLeft(housing, 10); Canvas.SetTop(housing, 3); c.Children.Add(housing);
                foreach (var light in new[] { (Y: 8.0, Brush: Brushes.Red), (Y: 14.0, Brush: Brushes.Gold), (Y: 20.0, Brush: Brushes.LimeGreen) })
                {
                    var lamp = new Ellipse { Width = 3.4, Height = 3.4, Fill = light.Brush, Stroke = stroke, StrokeThickness = 0.4 };
                    Canvas.SetLeft(lamp, 12.8); Canvas.SetTop(lamp, light.Y - 1.7); c.Children.Add(lamp);
                }
            }
            else if (code == "ОСТАН")
            {
                Line(7, 5, 7, 25, 1.6); Line(7, 6, 23, 6, 1.6);
                var sign = new Rectangle { Width = 15, Height = 10, Stroke = stroke, Fill = fill, StrokeThickness = 1.3 };
                Canvas.SetLeft(sign, 8); Canvas.SetTop(sign, 7); c.Children.Add(sign);
                Label("А", 12, 7, 8);
            }
            else if (code == "БР" || code == "МЕТ_ОТБ" || code == "ПЛАСТ_ОТБ" || code == "БЕТОН_БЛОК")
            {
                Line(3, 14, 25, 14, code == "БР" ? 2.2 : 2.8);
                if (code != "БР")
                    for (double x = 6; x <= 22; x += 6) Circle(x, 14, 1.6, true, 1.0);
                else Line(3, 18, 25, 18, 1.0);
            }
            else if (code == "ВАЛ_АСФ")
            {
                Line(3, 16, 8, 12, 1.8); Line(8, 12, 14, 16, 1.8); Line(14, 16, 20, 12, 1.8); Line(20, 12, 25, 16, 1.8);
            }
            else if (code == "ПОЛУСФЕР")
            {
                Circle(14, 15, 7, false, 2.0); Line(7, 15, 21, 15, 1.4);
            }
            else if (code == "ФОНАРЬ")
            {
                Line(14, 6, 14, 26, 1.8); Line(14, 7, 23, 7, 1.8); Circle(23, 7, 3.2, false, 1.6);
            }
            else if (code.StartsWith("111"))
            {
                c.Children.Add(new Polygon { Points = new PointCollection { new(14, 4), new(24, 22), new(4, 22) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 });
                Circle(14, 16, 1.6, true);
            }
            else if (code.StartsWith("112"))
            {
                var r = new Rectangle { Width = 14, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(r, 7); Canvas.SetTop(r, 7); c.Children.Add(r);
                Circle(14, 14, 1.6, true);
            }
            else if (code.StartsWith("211"))
            {
                Circle(8, 18, 2.0, true);
                Label("12.4", 10, 6, 8.0);
            }
            else if (code.StartsWith("311"))
            {
                c.Children.Add(new Polyline { Points = new PointCollection { new(2,7), new(7,5), new(12,7), new(18,5), new(26,7) }, Stroke = stroke, StrokeThickness = code == "31100010" ? 2.4 : 1.2 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(2,14), new(7,12), new(12,14), new(18,12), new(26,14) }, Stroke = stroke, StrokeThickness = code == "31100010" ? 2.4 : 1.2 });
                c.Children.Add(new Polyline { Points = new PointCollection { new(2,21), new(7,19), new(12,21), new(18,19), new(26,21) }, Stroke = stroke, StrokeThickness = code == "31100010" ? 2.4 : 1.2 });
                if (item.IsDashed)
                    foreach (var contour in c.Children.OfType<Polyline>()) contour.StrokeDashArray = new DoubleCollection { 3, 2 };
            }
            else if (code.StartsWith("312"))
            {
                Line(3, 10, 25, 10, 1.8);
                for (double x = 6; x <= 22; x += 4)
                    Line(x, 10, x, (x % 8 == 0) ? 18 : 14, 1.2);
            }
            else if (code.StartsWith("401"))
            {
                c.Children.Add(new Polygon { Points = new PointCollection { new(3,8), new(8,3), new(20,5), new(25,11), new(20,22), new(6,23), new(2,15) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 3, 1.5 } });
                Circle(14, 13, 2.2, true);
            }
            else if (code.StartsWith("402"))
            {
                var block = new Rectangle { Width = 24, Height = 18, Stroke = stroke, Fill = fill, StrokeThickness = 1.2 };
                Canvas.SetLeft(block, 2); Canvas.SetTop(block, 5); c.Children.Add(block);
                foreach (var p in new[] { (X:5.0,Y:8.0), (X:15.0,Y:8.0), (X:5.0,Y:15.0), (X:15.0,Y:15.0) })
                {
                    var house = new Rectangle { Width = 6, Height = 4, Stroke = stroke, Fill = Brushes.Transparent, StrokeThickness = 1.1 };
                    Canvas.SetLeft(house, p.X); Canvas.SetTop(house, p.Y); c.Children.Add(house);
                }
                Line(13, 5, 13, 23, 1.0, true);
            }
            else if (code.StartsWith("403"))
            {
                var block = new Rectangle { Width = 24, Height = 18, Stroke = stroke, Fill = fill, StrokeThickness = 1.2 };
                Canvas.SetLeft(block, 2); Canvas.SetTop(block, 5); c.Children.Add(block);
                Line(2, 14, 26, 14, 1.1); Line(14, 5, 14, 23, 1.1);
            }
            else if (code.StartsWith("411") || code.StartsWith("412"))
            {
                var building = new Rectangle { Width = 18, Height = 13, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(building, 5); Canvas.SetTop(building, 11); c.Children.Add(building);
                Line(4, 11, 14, 3, 1.5); Line(14, 3, 24, 11, 1.5);
                if (code.StartsWith("412")) { Line(8, 11, 8, 24, 1.0); Line(18, 11, 18, 24, 1.0); }
                else { var door = new Rectangle { Width = 4, Height = 6, Stroke = stroke, Fill = Brushes.Transparent }; Canvas.SetLeft(door, 12); Canvas.SetTop(door, 18); c.Children.Add(door); }
            }
            else if (code.StartsWith("413"))
            {
                for (int i = 0; i < 5; i++) Line(4 + i * 4, 22 - i * 3, 8 + i * 4, 22 - i * 3, 1.5);
                Line(4, 22, 4, 7, 1.2); Line(24, 10, 24, 22, 1.2);
            }
            else if (code == "71400040")
            {
                var station = new Rectangle { Width = 18, Height = 13, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(station, 5); Canvas.SetTop(station, 10); c.Children.Add(station);
                Line(8, 10, 8, 6, 1.2); Line(20, 10, 20, 6, 1.2);
                c.Children.Add(new Polygon { Points = new PointCollection { new(16,2), new(11,11), new(15,11), new(12,18), new(20,8), new(16,8) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.0 });
            }
            else if (code.StartsWith("421") || code.StartsWith("812"))
            {
                Line(5, 2, 5, 26, 2.0);
                Line(23, 2, 23, 26, 2.0);
                for (double y = 4; y <= 24; y += 7) Line(14, y, 14, y + 3, 1.6);
            }
            else if (code.StartsWith("422") || code.StartsWith("613"))
            {
                var r = new Rectangle { Width = 20, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(r, 4); Canvas.SetTop(r, 7); c.Children.Add(r);
                for (double x = 7; x <= 21; x += 5) Line(x, 9, x, 19, 0.8);
            }
            else if (code.StartsWith("511"))
            {
                // Площадной водный объект: замкнутая акватория с неровной береговой линией.
                c.Children.Add(new Polygon { Points = new PointCollection { new(3,9), new(7,4), new(18,3), new(25,9), new(22,18), new(15,23), new(5,20), new(2,14) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 });
                Line(6, 10, 11, 8, 1.0); Line(11, 8, 16, 10, 1.0); Line(16, 10, 21, 8, 1.0);
                Line(5, 16, 10, 14, 1.0); Line(10, 14, 15, 16, 1.0); Line(15, 16, 20, 14, 1.0);
            }
            else if (code.StartsWith("512"))
            {
                // Линейный водоток — извилистая линия, не площадная заливка.
                c.Children.Add(new Polyline { Points = new PointCollection { new(2,8), new(7,5), new(12,9), new(17,6), new(24,10) }, Stroke = stroke, StrokeThickness = 2.0, StrokeLineJoin = PenLineJoin.Round });
                c.Children.Add(new Polyline { Points = new PointCollection { new(2,16), new(7,13), new(12,17), new(17,14), new(24,18) }, Stroke = stroke, StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round });
            }
            else if (code.StartsWith("513"))
            {
                // Гидротехническое сооружение: тело плотины и вода ниже по течению.
                Line(3, 4, 25, 4, 1.2); Line(4, 5, 8, 18, 2.2); Line(8, 18, 22, 18, 2.2); Line(22, 18, 25, 5, 2.2);
                Line(2, 21, 8, 19, 1.2); Line(8, 19, 14, 21, 1.2); Line(14, 21, 20, 19, 1.2); Line(20, 19, 26, 21, 1.2);
            }
            else if (code == "93100010")
            {
                var r = new Rectangle { Width = 20, Height = 13, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(r, 4); Canvas.SetTop(r, 12); c.Children.Add(r);
                Line(4, 12, 9, 7, 1.5); Line(9, 7, 14, 12, 1.5); Line(14, 12, 19, 7, 1.5); Line(19, 7, 24, 12, 1.5);
                Line(8, 12, 8, 4, 1.5); Line(22, 12, 22, 4, 1.5);
            }
            else if (code == "93100020")
            {
                var tank = new Rectangle { Width = 13, Height = 15, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                Canvas.SetLeft(tank, 7.5); Canvas.SetTop(tank, 8); c.Children.Add(tank);
                var tankCap = new Ellipse { Width = 13, Height = 4, Stroke = stroke, Fill = fill, StrokeThickness = 1.2 };
                Canvas.SetLeft(tankCap, 7.5); Canvas.SetTop(tankCap, 6); c.Children.Add(tankCap);
                Line(9, 23, 9, 25); Line(19, 23, 19, 25);
            }
            else if (code == "93100030")
            {
                Line(4, 24, 4, 4, 1.6); Line(4, 5, 25, 5, 1.6); Line(22, 5, 22, 22, 1.6);
                Line(4, 5, 12, 12, 1.1); Line(12, 12, 22, 5, 1.1);
                Line(19, 22, 25, 22, 1.2); Line(22, 22, 22, 25, 1.2);
            }
            else if (code.StartsWith("514"))
            {
                Line(3, 17, 25, 17, 1.2); Circle(14, 10, 3, false, 1.4);
                Line(14, 13, 14, 17, 1.4); Line(8, 20, 12, 18, 1.1); Line(12, 18, 16, 20, 1.1); Line(16, 20, 21, 18, 1.1);
            }
            else if (code == "93200010")
            {
                Line(14, 3, 7, 25, 1.5); Line(14, 3, 21, 25, 1.5); Line(7, 25, 21, 25, 1.2);
                Line(9, 18, 19, 18, 1.2); Line(11, 12, 17, 12, 1.2); Circle(14, 3, 2.2, false, 1.2);
            }
            else if (code == "93200020")
            {
                var b = new Rectangle { Width = 20, Height = 12, Stroke = stroke, Fill = fill, StrokeThickness = 1.4 };
                Canvas.SetLeft(b, 4); Canvas.SetTop(b, 10); c.Children.Add(b);
                c.Children.Add(new Polygon { Points = new PointCollection { new(3,10), new(14,3), new(25,10) }, Stroke = stroke, Fill = Brushes.Transparent, StrokeThickness = 1.4 });
                Line(11, 14, 17, 14, 1.2); Line(11, 14, 11, 22, 1.2); Line(17, 14, 17, 22, 1.2);
            }
            else if (code.StartsWith("813"))
            {
                Line(6, 11, 22, 11, 1.7);
                Line(6, 17, 22, 17, 1.7);
                Line(6, 11, 2, 7, 1.4); Line(6, 17, 2, 21, 1.4);
                Line(22, 11, 26, 7, 1.4); Line(22, 17, 26, 21, 1.4);
                if (code == "81300020") { Line(10, 11, 10, 17, 1.1); Line(14, 11, 14, 17, 1.1); Line(18, 11, 18, 17, 1.1); }
            }
            else if (code.StartsWith("811"))
            {
                Line(2, 14, 26, 14, 1.8);
                for (double x = 5; x <= 23; x += 4.5) Line(x, 10, x, 18, 1.2);
            }
            else if (code == "71400010")
            {
                Circle(14, 14, 7, false, 1.6);
                Circle(14, 14, 2.5, false, 1.2);
            }
            else if (code == "71400020")
            {
                Line(14, 5, 14, 26, 1.8); Line(5, 8, 23, 8, 1.6);
                Line(8, 8, 8, 11, 1.1); Line(20, 8, 20, 11, 1.1); Line(9, 26, 19, 26, 1.2);
                c.Children.Add(new Polygon { Points = new PointCollection { new(18,2), new(13,10), new(17,10), new(12,17), new(21,7), new(17,7) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.0 });
            }
            else if (code.StartsWith("713"))
            {
                Line(4, 5, 4, 25, 1.6); Line(24, 5, 24, 25, 1.6);
                Line(1, 7, 8, 7, 1.4); Line(20, 7, 27, 7, 1.4);
                c.Children.Add(new Polyline { Points = new PointCollection { new(4,7), new(9,13), new(14,15), new(19,13), new(24,7) }, Stroke = stroke, StrokeThickness = 1.6 });
                Circle(9, 13, 1.3, true); Circle(19, 13, 1.3, true);
            }
            else if (code.StartsWith("711") || code.StartsWith("712"))
            {
                bool cable = code.StartsWith("712");
                string letter = code switch { "71100010" => "В", "71100020" => "К", "71100030" => "КЛ", "71100040" => "Т", "71100050" => "Г", "71200010" => "Э", _ => "С" };
                Line(2, 5, 26, 5, 1.1, true); Line(2, 9, 26, 9, 0.8); Line(2, 23, 26, 23, 0.8);
                if (cable)
                {
                    Circle(14, 16, 4.2, false, 1.6); Circle(14, 16, 1.7, true, 1.0);
                    if (letter == "Э") c.Children.Add(new Polygon { Points = new PointCollection { new(19,10), new(16,16), new(19,16), new(15,22), new(22,14), new(19,14) }, Stroke = stroke, Fill = fill, StrokeThickness = 1.0 });
                    else { Circle(10, 16, 1.1, true, 0.8); Circle(18, 16, 1.1, true, 0.8); }
                }
                else { Circle(14, 16, 5.2, false, 1.7); Circle(14, 16, 2.3, false, 1.0); }
                Label(letter, 2, 10, 7.0);
            }
            else if (code.StartsWith("611"))
            {
                Line(4, 10, 16, 10, 1.3); Line(11, 15, 24, 15, 1.3); Line(5, 20, 18, 20, 1.3);
            }
            else if (code.StartsWith("911"))
            {
                Circle(14, 11, 6, false, 1.5);
                Line(14, 17, 14, 24, 1.5);
                Line(14, 24, 20, 24, 1.2);
            }
            else if (code.StartsWith("921"))
            {
                Line(2, 15, 26, 15, 1.5);
                for (double x = 5; x <= 23; x += 6) Line(x, 11, x, 15, 1.3);
            }
            else if (item.GeomKind == ObjGeometryKind.Polygon || item.GeomKind == ObjGeometryKind.Rect90)
            {
                var r = new Rectangle { Width = 20, Height = 14, Stroke = stroke, Fill = fill, StrokeThickness = 1.5 };
                if (item.IsDashed) r.StrokeDashArray = new DoubleCollection { 2.5, 1.5 };
                Canvas.SetLeft(r, 4); Canvas.SetTop(r, 7); c.Children.Add(r);
            }
            else
            {
                var pl = new Polyline { Points = new PointCollection { new(3, 20), new(11, 8), new(18, 18), new(25, 7) }, Stroke = stroke, StrokeThickness = Math.Max(1.5, item.LineWidth) };
                if (item.IsDashed) pl.StrokeDashArray = new DoubleCollection { 3, 1.5 };
                c.Children.Add(pl);
            }
            return c;
        }
    }
}
