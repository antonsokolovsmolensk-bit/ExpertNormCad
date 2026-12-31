using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ClosedXML.Excel;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Выгрузка расчётных ведомостей в Excel по стандартной форме: варианты трассы,
    /// схемы моста, расчёт основания и характеристики ИГЭ. Один файл — несколько листов.
    /// </summary>
    public static class CalcReportExportEngine
    {
        private static void Header(IXLWorksheet sheet, string title, string subtitle)
        {
            sheet.Cell(1, 1).Value = title;
            sheet.Cell(1, 1).Style.Font.Bold = true;
            sheet.Cell(1, 1).Style.Font.FontSize = 13;
            sheet.Cell(2, 1).Value = subtitle;
            sheet.Cell(2, 1).Style.Font.FontSize = 9;
            sheet.Cell(2, 1).Style.Font.FontColor = XLColor.Gray;
        }

        private static void StyleHeaderRow(IXLWorksheet sheet, int row, int columns)
        {
            for (int c = 1; c <= columns; c++)
            {
                var cell = sheet.Cell(row, c);
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#DDE7F5");
                cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            }
        }

        /// <summary>Ведомость сравнения вариантов трассы.</summary>
        public static int ExportRouteVariants(string path, IReadOnlyList<RouteVariant> variants,
            double widthM, double minRadiusM, double maxGradePermille)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Варианты трассы");

            Header(ws, "Сравнение вариантов трассы",
                $"Ширина проезжей части {widthM:F2} м · минимальный радиус {minRadiusM:F0} м · " +
                $"предельный уклон {maxGradePermille:F0}‰ · СП 34.13330");

            string[] headers = { "Вариант", "Смещение, м", "Длина, м", "Мин. радиус, м", "Макс. уклон, ‰",
                                 "Выемка, м³", "Насыпь, м³", "Покрытие, м²", "Сетей под перекладку",
                                 "Земляные, ₽", "Одежда, ₽", "Перекладка, ₽", "Полоса отвода, ₽",
                                 "Итого, ₽", "Нормы" };
            int row = 4;
            for (int i = 0; i < headers.Length; i++) ws.Cell(row, i + 1).Value = headers[i];
            StyleHeaderRow(ws, row, headers.Length);

            foreach (var v in variants)
            {
                row++;
                ws.Cell(row, 1).Value = v.Index;
                ws.Cell(row, 2).Value = v.OffsetM;
                ws.Cell(row, 3).Value = v.LengthM;
                ws.Cell(row, 4).Value = v.MinRadiusM;
                ws.Cell(row, 5).Value = v.MaxGradePermille;
                ws.Cell(row, 6).Value = v.CutM3;
                ws.Cell(row, 7).Value = v.FillM3;
                ws.Cell(row, 8).Value = v.RoadwayAreaM2;
                ws.Cell(row, 9).Value = v.NetworksCrossed;
                ws.Cell(row, 10).Value = v.EarthworkCost;
                ws.Cell(row, 11).Value = v.PavementCost;
                ws.Cell(row, 12).Value = v.RelocationCost;
                ws.Cell(row, 13).Value = v.RightOfWayCost;
                ws.Cell(row, 14).Value = v.TotalCost;
                ws.Cell(row, 15).Value = v.PassesNorms ? "проходит" : "есть отклонения";
                if (!v.PassesNorms) ws.Cell(row, 15).Style.Font.FontColor = XLColor.Red;
            }

            ws.Range(4, 1, row, headers.Length).Style.Border.InsideBorder = XLBorderStyleValues.Hair;
            ws.Range(4, 1, row, headers.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            ws.Columns().AdjustToContents();

            row += 2;
            var best = variants.FirstOrDefault();
            if (best != null)
            {
                ws.Cell(row, 1).Value = "Рекомендуемый вариант";
                ws.Cell(row, 1).Style.Font.Bold = true;
                ws.Cell(row, 3).Value = best.Title;
                ws.Cell(row, 14).Value = best.TotalCost;
            }

            wb.SaveAs(path);
            return variants.Count;
        }

        /// <summary>Ведомость схем моста и опор.</summary>
        public static int ExportBridgeSchemes(string path, IReadOnlyList<BridgeScheme> schemes,
            double valleyWidthM, double lowStationM, double lowZ)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Схемы моста");

            Header(ws, "Мастер моста: варианты схем",
                $"Ширина русла {valleyWidthM:F0} м · тальвег ПК {lowStationM:F0} м, отметка {lowZ:F2} м");

            string[] headers = { "Схема", "Пролёт, м", "Пролётов", "Опор", "Наиб. высота опоры, м", "Стоимость, ₽" };
            int row = 4;
            for (int i = 0; i < headers.Length; i++) ws.Cell(row, i + 1).Value = headers[i];
            StyleHeaderRow(ws, row, headers.Length);

            foreach (var s in schemes)
            {
                row++;
                ws.Cell(row, 1).Value = s.Index;
                ws.Cell(row, 2).Value = s.SpanLengthM;
                ws.Cell(row, 3).Value = s.Spans.Count;
                ws.Cell(row, 4).Value = s.PiersCount;
                ws.Cell(row, 5).Value = s.MaxPierHeightM;
                ws.Cell(row, 6).Value = s.EstimatedCost;
            }
            ws.Columns().AdjustToContents();

            if (schemes.Count > 0)
            {
                var piersSheet = wb.AddWorksheet("Опоры рекомендованной схемы");
                string[] ph = { "Опора", "ПК, м", "E", "N", "Отметка земли, м", "Высота опоры, м", "В русле" };
                for (int i = 0; i < ph.Length; i++) piersSheet.Cell(1, i + 1).Value = ph[i];
                StyleHeaderRow(piersSheet, 1, ph.Length);

                int r = 1;
                foreach (var p in schemes[0].Piers)
                {
                    r++;
                    piersSheet.Cell(r, 1).Value = p.Index;
                    piersSheet.Cell(r, 2).Value = p.StationM;
                    piersSheet.Cell(r, 3).Value = Math.Round(p.E, 2);
                    piersSheet.Cell(r, 4).Value = Math.Round(p.N, 2);
                    piersSheet.Cell(r, 5).Value = p.GroundZ;
                    piersSheet.Cell(r, 6).Value = p.HeightM;
                    piersSheet.Cell(r, 7).Value = p.InWater ? "да" : "нет";
                }
                piersSheet.Columns().AdjustToContents();
            }

            wb.SaveAs(path);
            return schemes.Count;
        }

        /// <summary>Ведомость характеристик ИГЭ.</summary>
        public static int ExportGeology(string path, IReadOnlyList<ParsedIge> layers)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("ИГЭ");

            Header(ws, "Характеристики ИГЭ (из отчёта ИГИ)",
                "Расчётные значения при 0,85 · ρ, e, φ, c, E");

            string[] headers = { "ИГЭ", "ρ, г/см³", "ρs, г/см³", "ρd, г/см³", "W, %", "IL", "e", "φ, °", "c, кПа", "E, МПа", "γ, кН/м³" };
            int row = 4;
            for (int i = 0; i < headers.Length; i++) ws.Cell(row, i + 1).Value = headers[i];
            StyleHeaderRow(ws, row, headers.Length);

            foreach (var l in layers)
            {
                row++;
                ws.Cell(row, 1).Value = "ИГЭ-" + l.Code;
                ws.Cell(row, 2).Value = l.DensityGCm3;
                ws.Cell(row, 3).Value = l.ParticleDensityGCm3;
                ws.Cell(row, 4).Value = l.DryDensityGCm3;
                ws.Cell(row, 5).Value = l.WaterContentPct;
                ws.Cell(row, 6).Value = l.LiquidityIndex;
                ws.Cell(row, 7).Value = l.VoidRatio;
                ws.Cell(row, 8).Value = l.FrictionAngleDeg;
                ws.Cell(row, 9).Value = l.CohesionKpa;
                ws.Cell(row, 10).Value = l.DeformationModulusMpa;
                ws.Cell(row, 11).Value = Math.Round(l.DensityGCm3 * 10.0, 1);
            }
            ws.Columns().AdjustToContents();

            wb.SaveAs(path);
            return layers.Count;
        }

        /// <summary>Ведомость расчёта основания и сваи.</summary>
        public static void ExportFoundation(string path, IReadOnlyList<SoilLayer> layers,
            double loadKn, double widthM, double lengthM, double depthM,
            double pileDiameterM, double pileLengthM, FoundationResult result)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Основание и свая");

            Header(ws, "Расчёт основания и сваи",
                "СП 22.13330.2016 «Основания зданий и сооружений» · СП 24.13330.2021 «Свайные фундаменты»");

            int row = 4;
            void Pair(string name, string value)
            {
                ws.Cell(row, 1).Value = name;
                ws.Cell(row, 2).Value = value;
                row++;
            }

            Pair("Нагрузка N, кН", loadKn.ToString("N0", CultureInfo.InvariantCulture));
            Pair("Подошва, м", $"{widthM:F2} × {lengthM:F2}");
            Pair("Глубина заложения d, м", depthM.ToString("F2", CultureInfo.InvariantCulture));
            Pair("Давление σ, кПа", result.PressureKpa.ToString("N1", CultureInfo.InvariantCulture));
            Pair("Расчётное сопротивление R, кПа", result.DesignResistanceKpa.ToString("N1", CultureInfo.InvariantCulture));
            Pair("Проверка σ ≤ R", result.BearingOk ? "выполнено" : "НЕ ВЫПОЛНЕНО");
            Pair("Осадка s, см", result.SettlementCm.ToString("N2", CultureInfo.InvariantCulture));
            Pair("Предельная осадка, см", result.SettlementLimitCm.ToString("N1", CultureInfo.InvariantCulture));
            Pair("Проверка осадки", result.SettlementOk ? "выполнено" : "НЕ ВЫПОЛНЕНО");
            Pair("Свая Ø, м", pileDiameterM.ToString("F2", CultureInfo.InvariantCulture));
            Pair("Длина сваи, м", pileLengthM.ToString("F1", CultureInfo.InvariantCulture));
            Pair("Несущая способность Fd, кН", result.PileCapacityKn.ToString("N0", CultureInfo.InvariantCulture));
            Pair("Проверка сваи", result.PileOk ? "достаточно" : "НЕДОСТАТОЧНО");

            row += 1;
            ws.Cell(row, 1).Value = "Слои ИГЭ";
            ws.Cell(row, 1).Style.Font.Bold = true;
            row++;
            string[] headers = { "Слой", "h, м", "γ, кН/м³", "E, МПа", "φ, °", "c, кПа" };
            for (int i = 0; i < headers.Length; i++) ws.Cell(row, i + 1).Value = headers[i];
            StyleHeaderRow(ws, row, headers.Length);

            foreach (var l in layers)
            {
                row++;
                ws.Cell(row, 1).Value = l.Name;
                ws.Cell(row, 2).Value = l.ThicknessM;
                ws.Cell(row, 3).Value = l.UnitWeightKnM3;
                ws.Cell(row, 4).Value = l.DeformationModulusMpa;
                ws.Cell(row, 5).Value = l.FrictionAngleDeg;
                ws.Cell(row, 6).Value = l.CohesionKpa;
            }

            row += 2;
            ws.Cell(row, 1).Value = "Примечание: коэффициенты γc1, γc2, R и f приняты по упрощённым зависимостям, перед выпуском сверить с таблицами 5.2–5.5 и 7.2–7.3 СП.";
            ws.Cell(row, 1).Style.Font.FontSize = 9;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.DarkRed;

            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }
    }
}
