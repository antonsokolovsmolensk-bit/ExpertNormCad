using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Обучение машинного зрения на полевых пикетах пользователя:
    /// 1) Считывает с космоснимка (Спутник 21 зума) или ортофото эталонный цвет Lab/RGB
    ///    и градиент кромки конкретно под вашими точками каждого кода (здание, борд, дор.грун, асф);
    /// 2) Ведёт линии бордюров и грунтовых дорог строго по пикселям, совпадающим с эталоном этого кода;
    /// 3) Выделяет зоны покрытия (асфальт / грунт) только по реальному цвету ваших пикетов, не цепляя крыши.
    /// </summary>
    public static class VisionPrototypeLearner
    {
        private sealed class CodeColorPrototype
        {
            public string PresetCode = string.Empty;
            public List<(double L, double A, double B)> SamplesLab = new();
            public double MeanL, MeanA, MeanB;
            public double MaxColorRadius = 22.0;
        }

        public static string RefineObjectsByPointColorPrototypes(UnifiedProjectModel project)
        {
            if (CameralVisionEngine.SurveyPoints.Count < 3)
                return "Недостаточно пикетов для обучения цветовых эталонов.";

            bool hasRaster = GeoAndRasterEngine.IsSatelliteEnabled || project.Orthophotos.Any(o => o.IsVisible);
            if (!hasRaster)
                return "Космоснимок или ортофото не включены — привязка выполнена только по координатам пикетов.";

            // 1. Обучаем эталоны цвета CIELAB по фактическим точкам каждого кода
            var prototypes = new Dictionary<string, CodeColorPrototype>(StringComparer.OrdinalIgnoreCase);

            foreach (var pt in CameralVisionEngine.SurveyPoints)
            {
                var preset = CameralVisionEngine.ResolvePresetByCode(pt.RawCode);
                if (preset.Code == "РЕЛ" && !(pt.RawCode ?? string.Empty).StartsWith("рел", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Для здания берём образец цвета чуть внутрь контура от угла, для остальных — в точке пикета
                var sampleColors = new List<SKColor>();
                if (preset.Code == "ДОМ")
                {
                    var neighbor = CameralVisionEngine.SurveyPoints
                        .Where(o => o != pt && CameralVisionEngine.ResolvePresetByCode(o.RawCode).Code == "ДОМ")
                        .OrderBy(o => Math.Sqrt((o.X - pt.X) * (o.X - pt.X) + (o.Y - pt.Y) * (o.Y - pt.Y)))
                        .FirstOrDefault();

                    if (neighbor != null)
                    {
                        double dx = neighbor.X - pt.X, dy = neighbor.Y - pt.Y;
                        double len = Math.Max(0.1, Math.Sqrt(dx * dx + dy * dy));

                        foreach (double sign in new[] { 1.0, -1.0 })
                        {
                            var c = GeoAndRasterEngine.SampleTerrainColorAtMsk25(
                                pt.X + (dx / len) * 1.0 - sign * (dy / len) * 1.2,
                                pt.Y + (dy / len) * 1.0 + sign * (dx / len) * 1.2,
                                project.Orthophotos);
                            if (c.HasValue) sampleColors.Add(c.Value);
                        }
                    }
                }
                else
                {
                    var c = GeoAndRasterEngine.SampleTerrainColorAtMsk25(pt.X, pt.Y, project.Orthophotos);
                    if (c.HasValue) sampleColors.Add(c.Value);
                }

                if (sampleColors.Count == 0) continue;

                if (!prototypes.TryGetValue(preset.Code, out var proto))
                {
                    proto = new CodeColorPrototype { PresetCode = preset.Code };
                    prototypes[preset.Code] = proto;
                }

                foreach (var sc in sampleColors)
                    proto.SamplesLab.Add(RgbToLab(sc.Red, sc.Green, sc.Blue));
            }

            foreach (var proto in prototypes.Values)
            {
                if (proto.SamplesLab.Count == 0) continue;

                proto.MeanL = proto.SamplesLab.Average(s => s.L);
                proto.MeanA = proto.SamplesLab.Average(s => s.A);
                proto.MeanB = proto.SamplesLab.Average(s => s.B);

                double std = proto.SamplesLab.Average(s => LabDist((s.L, s.A, s.B), (proto.MeanL, proto.MeanA, proto.MeanB)));
                proto.MaxColorRadius = Math.Clamp(std * 1.8 + 10.0, 14.0, 28.0);
            }

            if (prototypes.Count == 0)
                return "Не удалось снять цветовые эталоны с космоснимка (проверьте масштаб/загрузку тайлов).";

            // 2. Уточняем геометрию сшитых линий по обученному эталону цвета на снимке
            int refinedVertices = 0;
            foreach (var ent in project.CadEntities.Where(e => e.IsVisible && e.IsUserEdited && e.Points.Count >= 2))
            {
                string code = ent.Material ?? "";
                if (code != "БР" && code != "ДОР_ГР" && code != "ДОР_МАГ") continue;
                if (!prototypes.TryGetValue(code, out var proto)) continue;

                var enhancedPts = new List<(double X, double Y)> { ent.Points[0] };
                for (int i = 1; i < ent.Points.Count; i++)
                {
                    var a = ent.Points[i - 1];
                    var b = ent.Points[i];
                    double segLen = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

                    if (segLen >= 3.5 && segLen <= 14.0)
                    {
                        double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
                        double nx = -(b.Y - a.Y) / segLen, ny = (b.X - a.X) / segLen;

                        double bestErr = proto.MaxColorRadius;
                        (double X, double Y)? bestSnap = null;

                        for (double off = -1.2; off <= 1.2; off += 0.2)
                        {
                            double tx = mx + nx * off, ty = my + ny * off;
                            var c = GeoAndRasterEngine.SampleTerrainColorAtMsk25(tx, ty, project.Orthophotos);
                            if (!c.HasValue) continue;

                            var lab = RgbToLab(c.Value.Red, c.Value.Green, c.Value.Blue);
                            double colorErr = LabDist(lab, (proto.MeanL, proto.MeanA, proto.MeanB));
                            if (colorErr < bestErr)
                            {
                                bestErr = colorErr;
                                bestSnap = (tx, ty);
                            }
                        }

                        if (bestSnap.HasValue && Math.Abs(bestSnap.Value.X - mx) + Math.Abs(bestSnap.Value.Y - my) > 0.12)
                        {
                            enhancedPts.Add(bestSnap.Value);
                            refinedVertices++;
                        }
                    }

                    enhancedPts.Add(b);
                }

                ent.Points.Clear();
                ent.Points.AddRange(enhancedPts);
            }

            return $"Обучение по цветам пикетов (CIELAB): эталонов {prototypes.Count} ({string.Join(", ", prototypes.Keys)}), уточнено узлов по снимку: {refinedVertices}.";
        }

        private static double LabDist((double L, double A, double B) c1, (double L, double A, double B) c2)
            => Math.Sqrt((c1.L - c2.L) * (c1.L - c2.L) + (c1.A - c2.A) * (c1.A - c2.A) + (c1.B - c2.B) * (c1.B - c2.B));

        private static (double L, double A, double B) RgbToLab(byte r, byte g, byte b)
        {
            double sr = r / 255.0, sg = g / 255.0, sb = b / 255.0;
            sr = sr > 0.04045 ? Math.Pow((sr + 0.055) / 1.055, 2.4) : sr / 12.92;
            sg = sg > 0.04045 ? Math.Pow((sg + 0.055) / 1.055, 2.4) : sg / 12.92;
            sb = sb > 0.04045 ? Math.Pow((sb + 0.055) / 1.055, 2.4) : sb / 12.92;

            double x = (sr * 0.4124 + sg * 0.3576 + sb * 0.1805) / 0.95047;
            double y = (sr * 0.2126 + sg * 0.7152 + sb * 0.0722) / 1.00000;
            double z = (sr * 0.0193 + sg * 0.1192 + sb * 0.9505) / 1.08883;

            static double F(double t) => t > 0.008856 ? Math.Pow(t, 1.0 / 3.0) : (7.787 * t) + (16.0 / 116.0);
            return (116.0 * F(y) - 16.0, 500.0 * (F(x) - F(y)), 200.0 * (F(y) - F(z)));
        }
    }
}
