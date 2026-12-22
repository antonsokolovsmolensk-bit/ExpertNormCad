using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OpenCvSharp;

namespace FrankenPlan
{
    public partial class ManualStitchWindow : System.Windows.Window
    {
        private readonly Mat _baseMat;
        private readonly Mat _fragMat;
        private readonly List<Point2f> _ptsBase = new();
        private readonly List<Point2f> _ptsFrag = new();

        public Point2f[] BasePoints => _ptsBase.ToArray();
        public Point2f[] FragmentPoints => _ptsFrag.ToArray();

        public ManualStitchWindow(Mat baseImage, Mat fragmentImage)
        {
            InitializeComponent();
            _baseMat = baseImage;
            _fragMat = fragmentImage;

            var bmpBase = ToBitmapSource(_baseMat);
            ImgBase.Source = bmpBase;
            CanvasBase.Width = bmpBase.PixelWidth;
            CanvasBase.Height = bmpBase.PixelHeight;

            var bmpFrag = ToBitmapSource(_fragMat);
            ImgFrag.Source = bmpFrag;
            CanvasFrag.Width = bmpFrag.PixelWidth;
            CanvasFrag.Height = bmpFrag.PixelHeight;
        }

        private void CanvasBase_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(ImgBase);
            _ptsBase.Add(new Point2f((float)pos.X, (float)pos.Y));
            DrawMarker(CanvasBase, pos, _ptsBase.Count, Brushes.Lime);
            UpdateCounter();
        }

        private void CanvasFrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(ImgFrag);
            _ptsFrag.Add(new Point2f((float)pos.X, (float)pos.Y));
            DrawMarker(CanvasFrag, pos, _ptsFrag.Count, Brushes.OrangeRed);
            UpdateCounter();
        }

        private void DrawMarker(Canvas canvas, System.Windows.Point pt, int number, Brush color)
        {
            var circle = new Ellipse { Width = 28, Height = 28, Stroke = color, StrokeThickness = 4, Fill = new SolidColorBrush(Color.FromArgb(80, 255, 255, 0)) };
            Canvas.SetLeft(circle, pt.X - 14);
            Canvas.SetTop(circle, pt.Y - 14);
            canvas.Children.Add(circle);

            var label = new TextBlock { Text = number.ToString(), Foreground = Brushes.White, Background = Brushes.Black, FontWeight = FontWeights.Bold, FontSize = 18, Padding = new Thickness(3, 0, 3, 0) };
            Canvas.SetLeft(label, pt.X + 14);
            Canvas.SetTop(label, pt.Y - 14);
            canvas.Children.Add(label);
        }

        private void UpdateCounter()
        {
            TxtPointsCount.Text = $"Поставлено точек: База (слева) = {_ptsBase.Count} | Фрагмент (справа) = {_ptsFrag.Count}";
        }

        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            _ptsBase.Clear();
            _ptsFrag.Clear();
            while (CanvasBase.Children.Count > 1) CanvasBase.Children.RemoveAt(1);
            while (CanvasFrag.Children.Count > 1) CanvasFrag.Children.RemoveAt(1);
            UpdateCounter();
        }

        private void BtnApply_Click(object sender, RoutedEventArgs e)
        {
            if (_ptsBase.Count < 2 || _ptsBase.Count != _ptsFrag.Count)
            {
                MessageBox.Show("Поставьте одинаковое количество парных точек (минимум по 2) на левом и правом изображении.", "ФранкенПлан", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DialogResult = true;
            Close();
        }

        private void Scroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var scale = sender == ScrollBase ? ScaleBase : ScaleFrag;
            double zoom = e.Delta > 0 ? 1.15 : 0.87;
            double next = Math.Clamp(scale.ScaleX * zoom, 0.05, 4.0);
            scale.ScaleX = next;
            scale.ScaleY = next;
            e.Handled = true;
        }

        private static BitmapSource ToBitmapSource(Mat mat)
        {
            using var ms = new MemoryStream(mat.ToBytes(".png"));
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
    }
}
