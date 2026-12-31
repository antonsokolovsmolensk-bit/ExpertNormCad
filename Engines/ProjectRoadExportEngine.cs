using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public static class ProjectRoadExportEngine
    {
        public static (bool Ok, string Message) ExportDxfAndDwg(
            string dxfPath,
            UnifiedProjectModel project,
            RouteVariant? variant,
            double roadWidth,
            Func<double, double, double> terrainZ)
        {
            var sb = new StringBuilder();
            sb.AppendLine("0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1009\n0\nENDSEC");
            sb.AppendLine("0\nSECTION\n2\nTABLES\n0\nTABLE\n2\nLAYER\n70\n12");

            var layers = new (string Name, int Color)[]
            {
                ("ПР_Трасса_оптимум", 2),
                ("ПР_Кромка", 7),
                ("ПР_Обочина", 40),
                ("ПР_ПолосаОтвода", 6),
                ("ПР_Откос_Выемка", 1),
                ("ПР_Откос_Насыпь", 3),
                ("ПР_Ливневка", 4),
                ("ПР_Лоток", 4),
                ("ПР_Дождеприемник", 4),
                ("ПР_Подпорная_стена", 1),
                ("ПР_Освещение", 2),
                ("ПР_Пикеты", 7)
            };
            foreach (var l in layers)
                sb.AppendLine($"0\nLAYER\n2\n{l.Name}\n70\n0\n62\n{l.Color}\n6\nCONTINUOUS");
            sb.AppendLine("0\nENDTAB\n0\nENDSEC\n0\nSECTION\n2\nENTITIES");

            var entities = project.CadEntities
                .Where(e => e.LayerName != null && e.LayerName.StartsWith("ПР_") && e.Points.Count >= 2)
                .Where(e => !e.LayerName.StartsWith("ПР_Вариант") && e.LayerName != "ПР_Новая_линия")
                .ToList();

            foreach (var ent in entities)
            {
                sb.AppendLine($"0\nPOLYLINE\n8\n{ent.LayerName}\n66\n1\n70\n0");
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    double z = i < ent.PointZ.Count ? ent.PointZ[i] : terrainZ(ent.Points[i].X, ent.Points[i].Y);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "0\nVERTEX\n8\n{0}\n10\n{1:F3}\n20\n{2:F3}\n30\n{3:F3}",
                        ent.LayerName, ent.Points[i].X, ent.Points[i].Y, z));
                }
                sb.AppendLine("0\nSEQEND");
            }

            // Аккуратные подписи пикетов и отметок (высота текста 1.2 м для масштаба 1:500)
            var axis = entities.FirstOrDefault(e => e.LayerName == "ПР_Трасса_оптимум");
            if (axis != null)
            {
                double acc = 0, nextPk = 0;
                for (int i = 0; i < axis.Points.Count; i++)
                {
                    if (i > 0)
                        acc += Math.Sqrt(Math.Pow(axis.Points[i].X - axis.Points[i - 1].X, 2) +
                                         Math.Pow(axis.Points[i].Y - axis.Points[i - 1].Y, 2));
                    if (acc < nextPk) continue;
                    nextPk += 50;
                    double z = terrainZ(axis.Points[i].X, axis.Points[i].Y);
                    string label = $"ПК{Math.Floor(acc / 100):F0}+{acc % 100:F0} Z={z:F2}";
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "0\nTEXT\n8\nПР_Пикеты\n10\n{0:F3}\n20\n{1:F3}\n30\n{2:F3}\n40\n1.20\n1\n{3}",
                        axis.Points[i].X + 2.5, axis.Points[i].Y + 1.5, z, label));
                }
            }

            sb.AppendLine("0\nENDSEC\n0\nEOF");
            File.WriteAllText(dxfPath, sb.ToString(), Encoding.UTF8);

            // Если установлен ODAFileConverter — автоматически создаём также .dwg
            string dwgNote = "";
            string? oda = FindOdaConverter();
            if (!string.IsNullOrEmpty(oda))
            {
                try
                {
                    string dir = Path.GetDirectoryName(dxfPath)!;
                    string name = Path.GetFileName(dxfPath);
                    var psi = new ProcessStartInfo(oda, $"\"{dir}\" \"{dir}\" ACAD2018 DWG 0 1 \"{name}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(15000);
                    string dwgPath = Path.ChangeExtension(dxfPath, ".dwg");
                    if (File.Exists(dwgPath)) dwgNote = $"\nДополнительно создан DWG: {Path.GetFileName(dwgPath)}";
                }
                catch { }
            }

            return (true, $"Чертёж нового проекта сохранён: {dxfPath}{dwgNote}");
        }

        private static string? FindOdaConverter()
        {
            string[] roots = { @"C:\Program Files\ODA", @"C:\Program Files (x86)\ODA" };
            foreach (var r in roots)
            {
                if (!Directory.Exists(r)) continue;
                var exe = Directory.GetFiles(r, "ODAFileConverter.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe != null) return exe;
            }
            return null;
        }
        public static (bool Ok, string Message) ExportPdfAlbum(
            string pdfPath,
            UnifiedProjectModel project,
            RouteVariant? variant,
            double roadWidth,
            string category,
            double speedKmh,
            string summaryReport,
            Func<double, double, double> terrainZ)
        {
            const float pageW = 1190f;
            const float pageH = 842f;

            using var doc = SKDocument.CreatePdf(pdfPath);
            if (doc == null) return (false, "Не удалось создать PDF-документ.");

            // ЛИСТ 1: ПЛАН ПРОЕКТИРУЕМОЙ ДОРОГИ
            using (var c1 = doc.BeginPage(pageW, pageH))
            {
                DrawGostFrame(c1, pageW, pageH, project.ProjectName, "План проектируемой автодороги (МСК-25)", "Лист 1 из 3");
                var entities = project.CadEntities
                    .Where(e => e.LayerName != null && e.LayerName.StartsWith("ПР_") && e.Points.Count >= 2)
                    .Where(e => !e.LayerName.StartsWith("ПР_Вариант") && e.LayerName != "ПР_Перекладка" && e.LayerName != "ПР_Новая_линия")
                    .ToList();

                var allPts = entities.SelectMany(e => e.Points).ToList();
                if (allPts.Count >= 2)
                {
                    double minE = allPts.Min(p => p.X), maxE = allPts.Max(p => p.X);
                    double minN = allPts.Min(p => p.Y), maxN = allPts.Max(p => p.Y);
                    double midE = (minE + maxE) * 0.5, midN = (minN + maxN) * 0.5;
                    double scale = Math.Min((pageW - 140) / Math.Max(20, maxE - minE), (pageH - 180) / Math.Max(20, maxN - minN));
                    SKPoint P(double x, double y) => new((float)((x - midE) * scale + pageW * 0.5), (float)(pageH * 0.45 - (y - midN) * scale));

                    foreach (var ent in entities)
                    {
                        var col = ent.LayerName switch
                        {
                            "ПР_Трасса_оптимум" => new SKColor(220, 38, 38),
                            "ПР_Кромка" => new SKColor(15, 23, 42),
                            "ПР_Обочина" => new SKColor(146, 64, 14),
                            "ПР_Откос_Выемка" => new SKColor(220, 38, 38),
                            "ПР_Откос_Насыпь" => new SKColor(5, 150, 105),
                            "ПР_Ливневка" or "ПР_Лоток" => new SKColor(2, 132, 199),
                            "ПР_Подпорная_стена" => new SKColor(190, 18, 60),
                            _ => new SKColor(71, 85, 105)
                        };
                        using var pth = new SKPath();
                        for (int i = 0; i < ent.Points.Count; i++)
                        {
                            var sp = P(ent.Points[i].X, ent.Points[i].Y);
                            if (i == 0) pth.MoveTo(sp); else pth.LineTo(sp);
                        }
                        using var paint = new SKPaint { Color = col, StrokeWidth = ent.LayerName == "ПР_Трасса_оптимум" ? 2.2f : 1.3f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                        c1.DrawPath(pth, paint);
                    }

                    var axis = entities.FirstOrDefault(e => e.LayerName == "ПР_Трасса_оптимум");
                    if (axis != null)
                    {
                        using var fnt = new SKFont(SKTypeface.Default, 8.5f);
                        using var tPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                        double acc = 0, nextPk = 0;
                        for (int i = 0; i < axis.Points.Count; i++)
                        {
                            if (i > 0) acc += Math.Sqrt(Math.Pow(axis.Points[i].X - axis.Points[i - 1].X, 2) + Math.Pow(axis.Points[i].Y - axis.Points[i - 1].Y, 2));
                            if (acc < nextPk) continue;
                            nextPk += 100;
                            var sp = P(axis.Points[i].X, axis.Points[i].Y);
                            c1.DrawText($"ПК{Math.Floor(acc / 100):F0}+00 ({terrainZ(axis.Points[i].X, axis.Points[i].Y):F1}м)", sp.X + 5, sp.Y - 3, SKTextAlign.Left, fnt, tPaint);
                        }
                    }
                }
                doc.EndPage();
            }

            // ЛИСТ 2: ПРОДОЛЬНЫЙ ПРОФИЛЬ И ПОПЕРЕЧНИК
            using (var c2 = doc.BeginPage(pageW, pageH))
            {
                DrawGostFrame(c2, pageW, pageH, project.ProjectName, "Продольный профиль (Выемка / Отсыпка) и поперечник", "Лист 2 из 3");
                if (variant != null && variant.Points.Count >= 2)
                {
                    var pts = variant.Points;
                    var dz = variant.DesignZ.Count == pts.Count ? variant.DesignZ : pts.Select(p => p.Z).ToList();
                    var st = new double[pts.Count];
                    for (int i = 1; i < pts.Count; i++)
                        st[i] = st[i - 1] + Math.Sqrt(Math.Pow(pts[i].E - pts[i - 1].E, 2) + Math.Pow(pts[i].N - pts[i - 1].N, 2));

                    double total = Math.Max(1, st[^1]);
                    double zMin = Math.Min(pts.Min(p => p.Z), dz.Min()) - 1.0;
                    double zMax = Math.Max(pts.Max(p => p.Z), dz.Max()) + 1.0;
                    float left = 85f, right = pageW - 60f, top = 75f, bottom = pageH - 220f;
                    float PX(double s) => (float)(left + (right - left) * (s / total));
                    float PY(double z) => (float)(bottom - (bottom - top) * ((z - zMin) / Math.Max(0.5, zMax - zMin)));

                    using var cutFill = new SKPaint { Color = new SKColor(239, 68, 68, 70), Style = SKPaintStyle.Fill };
                    using var embFill = new SKPaint { Color = new SKColor(16, 185, 129, 70), Style = SKPaintStyle.Fill };
                    for (int i = 1; i < pts.Count; i++)
                    {
                        using var q = new SKPath();
                        q.MoveTo(PX(st[i - 1]), PY(pts[i - 1].Z)); q.LineTo(PX(st[i]), PY(pts[i].Z));
                        q.LineTo(PX(st[i]), PY(dz[i])); q.LineTo(PX(st[i - 1]), PY(dz[i - 1])); q.Close();
                        c2.DrawPath(q, (dz[i - 1] + dz[i]) >= (pts[i - 1].Z + pts[i].Z) ? embFill : cutFill);
                    }

                    using var gPath = new SKPath(); using var dPath = new SKPath();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        if (i == 0) { gPath.MoveTo(PX(st[i]), PY(pts[i].Z)); dPath.MoveTo(PX(st[i]), PY(dz[i])); }
                        else { gPath.LineTo(PX(st[i]), PY(pts[i].Z)); dPath.LineTo(PX(st[i]), PY(dz[i])); }
                    }
                    using var gPen = new SKPaint { Color = new SKColor(22, 163, 74), StrokeWidth = 1.8f, Style = SKPaintStyle.Stroke };
                    using var dPen = new SKPaint { Color = new SKColor(220, 38, 38), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke };
                    c2.DrawPath(gPath, gPen); c2.DrawPath(dPath, dPen);

                    using var fnt = new SKFont(SKTypeface.Default, 11f);
                    using var blk = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                    c2.DrawText($"Категория {category}, V={speedKmh:F0} км/ч, проезжая часть {roadWidth:F1} м | Выемка грунта: {variant.CutM3:N0} м³ | Отсыпка (насыпь): {variant.FillM3:N0} м³",
                        left, bottom + 36, SKTextAlign.Left, fnt, blk);
                }
                doc.EndPage();
            }

            // ЛИСТ 3: ПЕРЕКЛАДКА СЕТЕЙ И СВОДНАЯ ВЕДОМОСТЬ
            using (var c3 = doc.BeginPage(pageW, pageH))
            {
                DrawGostFrame(c3, pageW, pageH, project.ProjectName, "Переустройство сетей и сводная ведомость работ", "Лист 3 из 3");
                using var mono = new SKFont(SKTypeface.FromFamilyName("Consolas"), 9.5f);
                using var blk = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                float y = 65f;
                foreach (var line in (summaryReport ?? "").Split('\n'))
                {
                    if (y > pageH - 120f) break;
                    c3.DrawText(line.TrimEnd('\r'), 75f, y, SKTextAlign.Left, mono, blk);
                    y += 13f;
                }
                doc.EndPage();
            }

            doc.Close();
            return (true, $"Векторный PDF-альбом (3 листа по ГОСТ) сохранён: {pdfPath}");
        }

        private static void DrawGostFrame(SKCanvas c, float w, float h, string objName, string sheetTitle, string sheetNo)
        {
            c.Clear(SKColors.White);
            using var framePen = new SKPaint { Color = SKColors.Black, StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke };
            using var thinPen = new SKPaint { Color = SKColors.Black, StrokeWidth = 0.8f, Style = SKPaintStyle.Stroke };
            c.DrawRect(56, 20, w - 76, h - 40, framePen);

            float sx = w - 410, sy = h - 105;
            c.DrawRect(sx, sy, 390, 85, framePen);
            c.DrawLine(sx, sy + 28, sx + 390, sy + 28, thinPen);
            c.DrawLine(sx, sy + 56, sx + 390, sy + 56, thinPen);
            c.DrawLine(sx + 290, sy + 56, sx + 290, sy + 85, thinPen);

            using var fBold = new SKFont(SKTypeface.Default, 10.5f);
            using var fNorm = new SKFont(SKTypeface.Default, 9.5f);
            using var blk = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            c.DrawText(string.IsNullOrWhiteSpace(objName) ? "Объект проектирования (ExpertNormCAD)" : objName, sx + 8, sy + 18, SKTextAlign.Left, fBold, blk);
            c.DrawText(sheetTitle, sx + 8, sy + 46, SKTextAlign.Left, fNorm, blk);
            c.DrawText("ООО «Интеркарто»", sx + 8, sy + 74, SKTextAlign.Left, fNorm, blk);
            c.DrawText(sheetNo, sx + 300, sy + 74, SKTextAlign.Left, fBold, blk);
        }
    }
}
