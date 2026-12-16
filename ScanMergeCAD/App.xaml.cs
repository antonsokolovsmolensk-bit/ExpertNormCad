using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using SkiaSharp;

namespace FrankenPlan
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (LicenseManager.IsLicenseSystemProvisioned && !LicenseManager.IsActivated)
            {
                MessageBox.Show("Для запуска ScanMergeCAD активируйте ExpertNormCAD общей лицензией. Второй ключ для ScanMergeCAD не требуется.",
                    "Общая лицензия ExpertNormCAD", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            EnsureIconGenerated();

           

            string? jobManifestPath = null;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (string.Equals(e.Args[i], "--job", StringComparison.OrdinalIgnoreCase))
                {
                    jobManifestPath = e.Args[i + 1];
                    break;
                }
            }

            var mainWin = new MainWindow(jobManifestPath);
            MainWindow = mainWin;
            mainWin.Show();
        }


        private static void EnsureIconGenerated()
        {
            try
            {
                // Сохраняем иконку прямо в папку исходников проекта (на 3 уровня выше bin\Debug\net8.0-windows)
                string projectDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\.."));
                string icoPath = Directory.Exists(projectDir)
                    ? Path.Combine(projectDir, "scanmerge.ico")
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scanmerge.ico");

                if (File.Exists(icoPath)) return;

                int[] sizes = { 16, 32, 48, 256 };
                var pngBlobs = new List<byte[]>();

                foreach (int sz in sizes)
                {
                    using var surface = SKSurface.Create(new SKImageInfo(sz, sz));
                    var c = surface.Canvas;
                    c.Clear(SKColors.Transparent);

                    float pad = sz * 0.06f;
                    float rad = sz * 0.18f;

                    // Тёмно-синий инженерный фон
                    using var bgPaint = new SKPaint { Color = new SKColor(14, 74, 124), IsAntialias = true };
                    c.DrawRoundRect(new SKRect(pad, pad, sz - pad, sz - pad), rad, rad, bgPaint);

                    // Левый лист чертежа
                    using var sheet1 = new SKPaint { Color = new SKColor(240, 245, 250), IsAntialias = true };
                    c.DrawRect(sz * 0.18f, sz * 0.20f, sz * 0.34f, sz * 0.44f, sheet1);

                    // Правый пристыкованный лист с лёгким сдвигом
                    using var sheet2 = new SKPaint { Color = new SKColor(215, 232, 248), IsAntialias = true };
                    c.DrawRect(sz * 0.48f, sz * 0.25f, sz * 0.34f, sz * 0.44f, sheet2);

                    // Красная линия стыка/трассы через оба листа
                    using var tracePaint = new SKPaint { Color = new SKColor(230, 45, 45), StrokeWidth = Math.Max(1.5f, sz * 0.045f), IsAntialias = true };
                    c.DrawLine(sz * 0.22f, sz * 0.48f, sz * 0.78f, sz * 0.38f, tracePaint);

                    // Зелёная плашка и белая надпись CAD внизу
                    if (sz >= 32)
                    {
                        using var badgePaint = new SKPaint { Color = new SKColor(38, 135, 55), IsAntialias = true };
                        c.DrawRoundRect(new SKRect(sz * 0.16f, sz * 0.66f, sz * 0.84f, sz * 0.90f), sz * 0.06f, sz * 0.06f, badgePaint);

                        using var txtPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
                        using var font = new SKFont(SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold), sz * 0.19f);
                        c.DrawText("CAD", sz * 0.50f, sz * 0.85f, SKTextAlign.Center, font, txtPaint);
                    }

                    using var img = surface.Snapshot();
                    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                    pngBlobs.Add(data.ToArray());
                }

                // Собираем стандартный многослойный файл .ico
                using var fs = File.OpenWrite(icoPath);
                using var bw = new BinaryWriter(fs);
                bw.Write((short)0);
                bw.Write((short)1);
                bw.Write((short)sizes.Length);

                int offset = 6 + sizes.Length * 16;
                for (int i = 0; i < sizes.Length; i++)
                {
                    byte bSize = sizes[i] >= 256 ? (byte)0 : (byte)sizes[i];
                    bw.Write(bSize);
                    bw.Write(bSize);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((short)1);
                    bw.Write((short)32);
                    bw.Write(pngBlobs[i].Length);
                    bw.Write(offset);
                    offset += pngBlobs[i].Length;
                }

                foreach (var blob in pngBlobs)
                    bw.Write(blob);
            }
            catch { }
        }
    }
}
