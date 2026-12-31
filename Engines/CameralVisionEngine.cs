using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public enum CameralBlockCategory
    {
        Buildings,          // Здания (отдельные дома и квартальные блоки)
        Roads,              // Дороги (магистральные, межквартальные, грунтовые, бордюры)
        Boundaries,         // Границы (кварталы, участки, заборы)
        OverheadUtilities,  // Надземные коммуникации (ЛЭП, опоры, ВОЛС, эстакады)
        UndergroundUtilities,// Подземные коммуникации (В, К, Л, ТС, Г, Э, колодцы)
        ReliefAndSituation  // Рельеф, откосы, растительность
    }

    public sealed class CameralCodePreset
    {
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public CameralBlockCategory Category { get; set; }
        public string LayerName { get; set; } = string.Empty;
        public string NetworkType { get; set; } = string.Empty;
        public bool IsClosedPolygon { get; set; }
        public bool IsEngineeringNetwork { get; set; }
        public SKColor PreviewColor { get; set; }
    }

    public sealed class FieldSurveyPoint
    {
        public int Number { get; set; }
        public string RawCode { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public bool IsOutlier { get; set; }
        public string OutlierReason { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
    }

    public static class CameralVisionEngine
    {
        public static List<FieldSurveyPoint> SurveyPoints { get; } = new();

        public static IReadOnlyList<CameralCodePreset> StandardPresets { get; } = new List<CameralCodePreset>
        {
            // 1. Здания и квартальные блоки
            new() { Code = "ДОМ", Title = "Отдельное здание / дом", Category = CameralBlockCategory.Buildings, LayerName = "Здания_Отдельные", NetworkType = "Здания и сооружения", IsClosedPolygon = true, PreviewColor = new SKColor(226, 232, 240) },
            new() { Code = "БЛОК_ДОМ", Title = "Блок домов / застройка квартала", Category = CameralBlockCategory.Buildings, LayerName = "Здания_Блок_застройки", NetworkType = "Здания и сооружения", IsClosedPolygon = true, PreviewColor = new SKColor(148, 163, 184) },
            new() { Code = "ОТМ", Title = "Отмостка / крыльцо", Category = CameralBlockCategory.Buildings, LayerName = "Здания_Отмостки", NetworkType = "Здания и сооружения", IsClosedPolygon = false, PreviewColor = new SKColor(100, 116, 139) },

            // 2. Дороги и улицы
            new() { Code = "ДОР_МАГ", Title = "Магистральная улица (проезжая часть)", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Магистральные", NetworkType = "Автомобильная дорога", PreviewColor = new SKColor(248, 250, 252) },
            new() { Code = "ДОР_КВ", Title = "Межквартальный проезд", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Межквартальные", NetworkType = "Автомобильная дорога", PreviewColor = new SKColor(203, 213, 225) },
            new() { Code = "ДОР_ГР", Title = "Грунтовая / щебёночная дорога", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Грунтовые", NetworkType = "Грунтовая дорога", PreviewColor = new SKColor(180, 130, 70) },
            new() { Code = "БР", Title = "Бордюр / бортовой камень", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Бордюры", NetworkType = "Автомобильная дорога", PreviewColor = new SKColor(56, 189, 248) },
            new() { Code = "БРВ", Title = "Бровка / край покрытия", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Бровки", NetworkType = "Автомобильная дорога", PreviewColor = new SKColor(125, 211, 252) },

            // 3. Границы
            new() { Code = "ГР_КВ", Title = "Граница квартала / красная линия", Category = CameralBlockCategory.Boundaries, LayerName = "Границы_Кварталов", NetworkType = "Граница квартала", IsClosedPolygon = true, PreviewColor = new SKColor(236, 72, 153) },
            new() { Code = "ГР_УЧ", Title = "Граница земельного участка", Category = CameralBlockCategory.Boundaries, LayerName = "Границы_Участков", NetworkType = "Граница участка", IsClosedPolygon = true, PreviewColor = new SKColor(244, 114, 182) },
            new() { Code = "ЗАБ", Title = "Забор / ограждение", Category = CameralBlockCategory.Boundaries, LayerName = "Границы_Ограждения", NetworkType = "Ограждение", PreviewColor = new SKColor(192, 132, 252) },

            // 4. Надземные коммуникации
            new() { Code = "ВЛ", Title = "Надземная ЛЭП (ВЛ)", Category = CameralBlockCategory.OverheadUtilities, LayerName = "Надземные_ЛЭП", NetworkType = "Электросети (ВЛ)", IsEngineeringNetwork = true, PreviewColor = new SKColor(239, 68, 68) },
            new() { Code = "ВОЛС", Title = "Надземная связь / ВОЛС", Category = CameralBlockCategory.OverheadUtilities, LayerName = "Надземные_Связь", NetworkType = "Сети связи (ВОЛС)", IsEngineeringNetwork = true, PreviewColor = new SKColor(34, 197, 94) },
            new() { Code = "ТС_НАД", Title = "Надземная теплотрасса / эстакада", Category = CameralBlockCategory.OverheadUtilities, LayerName = "Надземные_Теплосети", NetworkType = "Тепловые сети (надземные)", IsEngineeringNetwork = true, PreviewColor = new SKColor(255, 122, 0) },

            // 5. Подземные коммуникации
            new() { Code = "В", Title = "Подземный водопровод (В)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Водопровод", NetworkType = "Водопровод (В1)", IsEngineeringNetwork = true, PreviewColor = new SKColor(59, 130, 246) },
            new() { Code = "К", Title = "Подземная канализация (К1)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Канализация", NetworkType = "Канализация (К1)", IsEngineeringNetwork = true, PreviewColor = new SKColor(217, 119, 6) },
            new() { Code = "Л", Title = "Подземная ливнёвка (Л / дренаж)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Ливневка", NetworkType = "Ливневая канализация", IsEngineeringNetwork = true, PreviewColor = new SKColor(6, 182, 212) },
            new() { Code = "ТС", Title = "Подземная теплосеть (ТС)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Теплосети", NetworkType = "Тепловые сети", IsEngineeringNetwork = true, PreviewColor = new SKColor(249, 115, 22) },
            new() { Code = "Г", Title = "Подземный газопровод (Г)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Газопровод", NetworkType = "Газопровод", IsEngineeringNetwork = true, PreviewColor = new SKColor(250, 204, 21) },
            new() { Code = "КЛ", Title = "Подземный силовой кабель (КЛ)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Электрокабель", NetworkType = "Электросети (КЛ)", IsEngineeringNetwork = true, PreviewColor = new SKColor(220, 38, 38) },

            // 6. Рельеф и ситуация
            new() { Code = "РЕЛ", Title = "Линия рельефа / откос", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Рельеф_Откосы", NetworkType = "Рельеф и горизонтали", PreviewColor = new SKColor(163, 230, 53) },
            new() { Code = "ПОД_СТ", Title = "Подпорная стенка", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Сооружения_Подпорные_стенки", NetworkType = "Подпорная стенка", PreviewColor = new SKColor(245, 158, 11) },
            new() { Code = "ПЛИТА", Title = "Бетонная плита / площадка ЖБ", Category = CameralBlockCategory.Roads, LayerName = "Дороги_Бетонные_плиты", NetworkType = "Бетонное покрытие", IsClosedPolygon = true, PreviewColor = new SKColor(148, 163, 184) },
            new() { Code = "ВОРОТА", Title = "Ворота / калитка", Category = CameralBlockCategory.Boundaries, LayerName = "Границы_Ворота", NetworkType = "Ограждение", PreviewColor = new SKColor(232, 121, 249) },
            new() { Code = "ЛЮК", Title = "Люк смотрового колодца", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Колодцы", NetworkType = "Канализация / Колодец", IsEngineeringNetwork = true, PreviewColor = new SKColor(251, 191, 36) },
            new() { Code = "КР_КОЛ", Title = "Край колодца / камеры (контур)", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Колодцы_Контур", NetworkType = "Канализация / Колодец", IsClosedPolygon = true, IsEngineeringNetwork = true, PreviewColor = new SKColor(245, 158, 11) },
            new() { Code = "ЛИВН", Title = "Ливневая канализация / дождеприёмник", Category = CameralBlockCategory.UndergroundUtilities, LayerName = "Подземные_Ливневка", NetworkType = "Ливневая канализация", IsEngineeringNetwork = true, PreviewColor = new SKColor(6, 182, 212) },
            new() { Code = "ЛЕСТН", Title = "Лестница наружная", Category = CameralBlockCategory.Buildings, LayerName = "Сооружения_Лестницы", NetworkType = "Здания и сооружения", IsClosedPolygon = true, PreviewColor = new SKColor(226, 232, 240) },
            // Итоговые группы зелени — самостоятельные CAD-слои с раздельной палитрой.
            new() { Code = "ЗЕЛ_ТРАВА", Title = "Зелень: трава и газоны", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Спутник_Зелень_Трава", NetworkType = "Растительность / трава", IsClosedPolygon = true, PreviewColor = new SKColor(74, 222, 128) },
            new() { Code = "ЗЕЛ_ДЕРЕВЬЯ", Title = "Зелень: деревья", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Спутник_Зелень_Деревья", NetworkType = "Растительность / деревья", IsClosedPolygon = true, PreviewColor = new SKColor(22, 101, 52) },
            new() { Code = "ЗЕЛ_КУСТАРНИК", Title = "Зелень: кустарник", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Спутник_Зелень_Кустарник", NetworkType = "Растительность / кустарник", IsClosedPolygon = true, PreviewColor = new SKColor(132, 204, 22) },
            new() { Code = "ЗЕЛ_НЕОПР", Title = "Зелень: неопределённая", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Спутник_Зелень_Неопределённая", NetworkType = "Растительность / неопределённая", IsClosedPolygon = true, PreviewColor = new SKColor(163, 230, 53) },
            new() { Code = "ЗЕЛ_ПРОВЕРКА", Title = "Зелень: малые объекты для проверки", Category = CameralBlockCategory.ReliefAndSituation, LayerName = "Спутник_Зелень_ПроверкаМелких", NetworkType = "Растительность / малые объекты — проверить", IsClosedPolygon = true, PreviewColor = new SKColor(245, 158, 11) },
        };
        public static CameralCodePreset ResolvePresetByCode(string rawCode)
        {
            string c = rawCode.Trim().ToUpperInvariant();

            // «ОТМ» / «ОТМ.» — это отметка высоты (одиночный пикет), а НЕ отмостка.
            // Отмостка распознаётся только по полному слову «ОТМОСТ» / «ОТМО».
            if (c == "ОТМ" || c == "ОТМ." || c.StartsWith("ОТМ ") || c == "ПИК" || c == "ПИКЕТ")
                return StandardPresets.First(p => p.Code == "РЕЛ");
            var exact = StandardPresets.FirstOrDefault(p => p.Code.Equals(c, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            // Ваши полевые коды и сокращения
            if ((c.Contains("КРАЙ") || c.StartsWith("КР")) && c.Contains("КОЛ"))
                return StandardPresets.First(p => p.Code == "КР_КОЛ");
            if (c.Contains("ЛЮК"))
                return StandardPresets.First(p => p.Code == "ЛЮК");
            if (c.StartsWith("ЛИВ") || c == "Л" || c == "Л.")
                return StandardPresets.First(p => p.Code == "ЛИВН");
            if (c.StartsWith("ЛЕС") || c.Contains("ЛЕСТ"))
                return StandardPresets.First(p => p.Code == "ЛЕСТН");
            if ((c.Contains("ПОД") && c.Contains("СТ")) || c.StartsWith("ПСТ") || c.Contains("ПОДПОР"))
                return StandardPresets.First(p => p.Code == "ПОД_СТ");
            if (c.Contains("ПЛИТ") || c.Contains("БЕТОН") || c.StartsWith("ЖБ"))
                return StandardPresets.First(p => p.Code == "ПЛИТА");
            if (c.Contains("ВОРОТ") || c.Contains("КАЛИТ"))
                return StandardPresets.First(p => p.Code == "ВОРОТА");
            if (c.Contains("ЗДАН") || c.StartsWith("ДОМ") || c.StartsWith("ЗД") || c.StartsWith("СТР"))
                return StandardPresets.First(p => p.Code == "ДОМ");
            if (c.Contains("ЗАБОР") || c.StartsWith("ЗАБ") || c.StartsWith("ОГР"))
                return StandardPresets.First(p => p.Code == "ЗАБ");
            if (c.Contains("ОТМОСТ") || c.StartsWith("ОТМО"))
                return StandardPresets.First(p => p.Code == "ОТМ");

            if (c.StartsWith("БРВ") || c.Contains("БРОВ")) return StandardPresets.First(p => p.Code == "БРВ");
            if (c.StartsWith("БР") || c.Contains("БОРД")) return StandardPresets.First(p => p.Code == "БР");
            if (c.StartsWith("ДОМ") || c.StartsWith("ЗД") || c.StartsWith("СТР")) return StandardPresets.First(p => p.Code == "ДОМ");
            if (c.Contains("ГРУН") || c.Contains("ЩЕБ"))
                return StandardPresets.First(p => p.Code == "ДОР_ГР");

            if (c.StartsWith("ДОР") || c.StartsWith("АСФ")) return StandardPresets.First(p => p.Code == "ДОР_КВ");
            if (c.StartsWith("ГР")) return StandardPresets.First(p => p.Code == "ГР_УЧ");
            if (c.StartsWith("ЗАБ") || c.StartsWith("ОГР")) return StandardPresets.First(p => p.Code == "ЗАБ");
            if (c.StartsWith("ВЛ") || c.StartsWith("ЛЭП")) return StandardPresets.First(p => p.Code == "ВЛ");
            if (c.StartsWith("ВОЛС") || c.StartsWith("СВ")) return StandardPresets.First(p => p.Code == "ВОЛС");
            if (c.StartsWith("КЛ") || c.StartsWith("ЭЛ")) return StandardPresets.First(p => p.Code == "КЛ");
            if (c.StartsWith("ТС") || c.StartsWith("ТЕП")) return StandardPresets.First(p => p.Code == "ТС");
            if (c.StartsWith("КАН") || c.StartsWith("К1")) return StandardPresets.First(p => p.Code == "К");
            if (c.StartsWith("ВОД") || c == "В" || c == "В1") return StandardPresets.First(p => p.Code == "В");
            if (c.StartsWith("ГАЗ") || c == "Г") return StandardPresets.First(p => p.Code == "Г");

            return StandardPresets.First(p => p.Code == "РЕЛ");
        }

        /// <summary>
        /// Собирает полевые пикеты из проекта (точечные объекты/узлы с кодами) для камеральной сшивки.
        /// </summary>
        public static int ExtractPointsFromProject(UnifiedProjectModel project)
        {
            SurveyPoints.Clear();
            int num = 1;

            // Текстовые подписи кодов пикетов (дор.грун, борд, здание, забор, люк, ливн и др.)
            var textLabels = project.TextLabels
                .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text))
                .ToList();

            var usedLabels = new HashSet<CadTextLabel>();
            var seenCoords = new HashSet<string>();

            // Сначала собираем все точки, затем привязываем каждую подпись к строго ближайшему пикету (<= 1.4 м)
            var rawEntities = project.CadEntities
                .Where(ent => ent.IsVisible &&
                              !string.Equals(ent.BlockName, "AUTO_VISION", StringComparison.Ordinal) &&
                              !(ent.LayerName ?? "").StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) &&
                              !(ent.LayerName ?? "").StartsWith("ПР_", StringComparison.OrdinalIgnoreCase) &&
                              !(ent.LayerName ?? "").StartsWith("ЦММ_", StringComparison.OrdinalIgnoreCase) &&
                              (ent.Points.Count == 1 || (ent.Points.Count == 2 && Hypot(ent.Points[0].X - ent.Points[1].X, ent.Points[0].Y - ent.Points[1].Y) < 0.05)))
                .ToList();

            foreach (var ent in rawEntities)
            {
                string lyr = ent.LayerName ?? string.Empty;

                if (ent.Points.Count == 1 || (ent.Points.Count == 2 && Hypot(ent.Points[0].X - ent.Points[1].X, ent.Points[0].Y - ent.Points[1].Y) < 0.05))
                {
                    var p = ent.Points[0];
                    double z = ent.PointZ.Count > 0 ? ent.PointZ[0] : 0.0;
                    string code = !string.IsNullOrWhiteSpace(ent.Material) ? ent.Material : lyr;

                    // Строгая привязка «1 подпись = 1 ближайший пикет» в радиусе 1.4 м (без перехвата чужих подписей)
                    double bestDist = 1.4;
                    CadTextLabel? bestLbl = null;

                    foreach (var lbl in textLabels)
                    {
                        if (usedLabels.Contains(lbl)) continue;

                        string txt = lbl.Text.Trim();
                        if (txt.Length > 28) continue;

                        if (double.TryParse(txt.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _))
                            continue;

                        double d = Hypot(lbl.X - p.X, lbl.Y - p.Y);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestLbl = lbl;
                        }
                    }

                    if (bestLbl != null)
                    {
                        usedLabels.Add(bestLbl);
                        code = bestLbl.Text.Trim();
                    }

                    // Отсев дублей из нескольких загруженных файлов (одна и та же координата)
                    string coordKey = $"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}";
                    if (!seenCoords.Add(coordKey)) continue;

                    SurveyPoints.Add(new FieldSurveyPoint { Number = num++, RawCode = code, X = p.X, Y = p.Y, Z = z, SourceFile = ent.SourceFileName ?? string.Empty });
                }
            }
            return SurveyPoints.Count;
        }

        private static bool IsRecognizedLinearOrPolyCode(string rawCode, out CameralCodePreset preset)
        {
            preset = ResolvePresetByCode(rawCode);
            string c = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(c) || c == "0" || c == "DEFPOINTS") return false;

            // Одиночные высотные пикеты (отметка, пикет) никогда не соединяются в линии
            if (c == "ОТМ" || c == "ОТМ." || c.StartsWith("ОТМ ") || c == "ПИК" || c == "ПИКЕТ")
                return false;

            // Отбрасываем чисто числовые отметки высот (например "42.15") и неизвестные коды, упавшие в РЕЛ по умолчанию
            if (double.TryParse(c.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _))
                return false;

            if (preset.Code == "РЕЛ" && !c.StartsWith("РЕЛ") && !c.StartsWith("ОТК") && !c.StartsWith("БР") && !c.StartsWith("312"))
                return false;

            return true;
        }

        /// <summary>
        /// Автоматическая обработка поля одной кнопкой: извлечь пикеты из загруженных DXF/DWG,
        /// разложить их по кодам съёмки, сшить линии машинным зрением и отсеять выбросы.
        /// Возвращает готовый текстовый отчёт для окна камералки.
        /// </summary>
        public static (int Points, int Lines, int Outliers, string Report) RunFieldAutoProcessing(
            UnifiedProjectModel project, double maxStepMeters = 24.0)
        {
            // Удаляем предыдущий результат автосшивки перед новым прогоном (исходные данные не трогаем)
            project.CadEntities.RemoveAll(e => string.Equals(e.BlockName, "AUTO_VISION", StringComparison.Ordinal));

            int points = ExtractPointsFromProject(project);
            if (points < 2)
            {
                return (points, 0, 0,
                    "Пикетов не найдено.\n\n" +
                    "Нужны точечные объекты (POINT) или короткие пары точек в загруженных DXF/DWG. " +
                    "Проверьте, что чертёж загружен как источник и в нём есть точки съёмки.");
            }

            var byCode = SurveyPoints
                .GroupBy(p => ResolvePresetByCode(p.RawCode).Code)
                .OrderByDescending(g => g.Count())
                .Select(g => $"  • {g.Key}: {g.Count()}")
                .ToList();

            var (lines, outliers) = StitchSurveyPointsWithVision(project, maxStepMeters, true);

            var report = new List<string>
            {
                $"Пикетов извлечено: {points}",
                $"Линий построено: {lines}",
                $"Выбросов отсеяно: {outliers}",
                string.Empty,
                "Распределение по кодам:"
            };
            report.AddRange(byCode);
            if (lines == 0)
                report.Add("\nЛинии не построены: для каждого кода нужно минимум 2 пикета и связь в пределах " +
                           $"{maxStepMeters:F0} м.");

            // Сборка квартала по правилам ГОСТ + анализ космоснимка/ортофото: дороги, зелень, 90° у зданий,
            // привязка концов сетей к люкам, обрезка рельефа по домам и дорогам
            var quarterReport = DigitalMapTopologyRulesEngine.BuildAndNormalizeQuarter(project);
            report.Add(string.Empty);
            report.Add(quarterReport.ToSummaryText());

            // Обучение по цветам пикетов (CIELAB) ОТКЛЮЧЕНО: космоснимок больше не двигает узлы линий.
            // При необходимости вызывать вручную: VisionPrototypeLearner.RefineObjectsByPointColorPrototypes(project);

            return (points, lines, outliers, string.Join("\n", report));
        }

        /// <summary>Притягивает концы линии к ближайшим точкам целевых линий (в пределах maxSnapDistM).</summary>
        /// <summary>
        /// Строит площадные контуры покрытия по пикетам асфальта, прижимая их к построенным бордюрам.
        /// </summary>
        private static CadPolylineEntity CreateAutoEntity(
            string layer, string netType, string code, string semantics, bool isEngNet, List<FieldSurveyPoint> pts)
        {
            var ent = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = netType,
                Material = code,
                BlockName = "AUTO_VISION",
                FieldSemantics = semantics,
                WorkStatus = EngineeringWorkStatus.Existing,
                IsEngineeringNetwork = isEngNet,
                IsUserEdited = true
            };
            foreach (var p in pts)
            {
                ent.Points.Add((p.X, p.Y));
                ent.PointZ.Add(p.Z);
            }
            return ent;
        }

        private static void SnapEndpointsToTargetLines(CadPolylineEntity line, List<CadPolylineEntity> targets, double maxSnapDistM)
        {
            if (line.Points.Count < 2 || targets.Count == 0) return;

            int[] ends = { 0, line.Points.Count - 1 };
            foreach (int idx in ends)
            {
                var ep = line.Points[idx];
                var hit = FindNearestPointOnEntities(ep.X, ep.Y, targets, maxSnapDistM);
                if (hit.HasValue && hit.Value.Dist > 0.05)
                {
                    line.Points[idx] = (hit.Value.X, hit.Value.Y);
                    if (idx < line.PointZ.Count && Math.Abs(hit.Value.Z) > 0.05)
                        line.PointZ[idx] = hit.Value.Z;
                }
            }
        }

        private static (double X, double Y, double Z, double Dist)? FindNearestPointOnEntities(
            double wx, double wy, List<CadPolylineEntity> entities, double maxDistM)
        {
            double bestD = maxDistM;
            (double X, double Y, double Z, double Dist)? best = null;

            foreach (var ent in entities)
            {
                for (int i = 1; i < ent.Points.Count; i++)
                {
                    var a = ent.Points[i - 1];
                    var b = ent.Points[i];
                    double dx = b.X - a.X, dy = b.Y - a.Y;
                    double len2 = dx * dx + dy * dy;
                    if (len2 < 1e-6) continue;

                    double t = Math.Clamp(((wx - a.X) * dx + (wy - a.Y) * dy) / len2, 0.0, 1.0);
                    double qx = a.X + t * dx, qy = a.Y + t * dy;
                    double d = Hypot(wx - qx, wy - qy);
                    if (d < bestD)
                    {
                        double za = (i - 1 < ent.PointZ.Count) ? ent.PointZ[i - 1] : 0.0;
                        double zb = (i < ent.PointZ.Count) ? ent.PointZ[i] : za;
                        bestD = d;
                        best = (qx, qy, za + (zb - za) * t, d);
                    }
                }
            }
            return best;
        }

        private static bool ViolatesBuiltInfrastructure(
            (double X, double Y) a,
            (double X, double Y) b,
            List<((double X, double Y) A, (double X, double Y) B)> builtLines,
            List<List<(double X, double Y)>> builtPolys,
            List<FieldSurveyPoint> roadPts)
        {
            // 1. Запрет пересечения с любыми построенными линиями (бордюры, откосы, подпорные стенки, отбойники)
            if (CrossesAnyWall(a, b, builtLines))
                return true;

            // 2. Запрет пересечения границ и прохода внутри построенных полигонов покрытий (асфальт / щебень / плитка)
            double midX = (a.X + b.X) * 0.5;
            double midY = (a.Y + b.Y) * 0.5;

            foreach (var poly in builtPolys)
            {
                if (poly.Count < 4) continue;

                for (int i = 1; i < poly.Count; i++)
                {
                    if (SegmentsIntersectStrict(a, b, poly[i - 1], poly[i]))
                        return true;
                }

                if (IsPointInsidePolygon2D(midX, midY, poly))
                    return true;
            }

            // 3. Запрет прохода сквозь одиночные пикеты покрытия (клиренс 0.5 м)
            if (SegmentPassesThroughRoadPoints(a, b, roadPts, 0.5))
                return true;

            return false;
        }

        private static bool IsPointInsidePolygon2D(double x, double y, IReadOnlyList<(double X, double Y)> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if (((poly[i].Y > y) != (poly[j].Y > y)) &&
                    (x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                    inside = !inside;
            }
            return inside;
        }

        private static double DistanceToEntity(double wx, double wy, CadPolylineEntity ent)
        {
            double best = double.MaxValue;

            for (int i = 1; i < ent.Points.Count; i++)
            {
                var a = ent.Points[i - 1];
                var b = ent.Points[i];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double l2 = dx * dx + dy * dy;
                if (l2 < 1e-6) continue;

                double t = Math.Clamp(((wx - a.X) * dx + (wy - a.Y) * dy) / l2, 0.0, 1.0);
                double d = Hypot(wx - (a.X + t * dx), wy - (a.Y + t * dy));
                if (d < best) best = d;
            }

            return best;
        }

        private static int BuildCoveragePolygonsBetweenCurbs(
            UnifiedProjectModel project,
            List<FieldSurveyPoint> asphaltPts,
            List<CadPolylineEntity> curbs,
            List<List<(double X, double Y)>> builtCoveragePolygons)
        {
            if (asphaltPts.Count < 3) return 0;

            // 1. Убираем дублирующиеся точки в одной координате
            var pts = asphaltPts
                .GroupBy(p => $"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}")
                .Select(g => g.First())
                .ToList();

            if (pts.Count < 3) return 0;

            // 2. Пошаговый обход внешнего периметра точек АСФ по ближайшим соседям (K-Nearest Concave Hull, K = 5)
            //    Работает для любой формы: вытянутая дорога, площадка у магазина, перекрёсток
            var start = pts.OrderBy(p => p.Y).ThenBy(p => p.X).First();
            var hull = new List<FieldSurveyPoint> { start };
            var visited = new HashSet<FieldSurveyPoint> { start };
            var hullSegs = new List<((double X, double Y) A, (double X, double Y) B)>();

            var cur = start;
            double prevAngle = Math.PI; // первый шаг — вправо по нижней кромке

            for (int step = 0; step < pts.Count * 3; step++)
            {
                // 6 самых ближних кандидатов вокруг текущей точки (включая старт после 3 вершин)
                var nearestCandidates = pts
                    .Where(p => p != cur && (!visited.Contains(p) || (p == start && hull.Count >= 3)))
                    .OrderBy(p => Hypot(p.X - cur.X, p.Y - cur.Y))
                    .Take(6)
                    .ToList();

                if (nearestCandidates.Count == 0) break;

                FieldSurveyPoint? bestNext = null;
                double bestRightTurn = double.MaxValue;

                foreach (var cand in nearestCandidates)
                {
                    // Запрещаем пересекать уже построенные рёбра контура асфальта
                    if (cand != start && CrossesAnyWall((cur.X, cur.Y), (cand.X, cand.Y), hullSegs))
                        continue;

                    double ang = Math.Atan2(cand.Y - cur.Y, cand.X - cur.X);
                    double backAng = (prevAngle + Math.PI) % (2.0 * Math.PI);
                    double turn = (backAng - ang + 4.0 * Math.PI) % (2.0 * Math.PI);
                    if (turn < 1e-4) turn = 2.0 * Math.PI;

                    if (turn < bestRightTurn)
                    {
                        bestRightTurn = turn;
                        bestNext = cand;
                    }
                }

                if (bestNext == null)
                {
                    // Если среди 6 ближайших все пересекают — берём самую близкую непересекающую
                    bestNext = pts
                        .Where(p => p != cur && (!visited.Contains(p) || (p == start && hull.Count >= 3)))
                        .OrderBy(p => Hypot(p.X - cur.X, p.Y - cur.Y))
                        .FirstOrDefault(p => p == start || !CrossesAnyWall((cur.X, cur.Y), (p.X, p.Y), hullSegs));
                }

                if (bestNext == null || bestNext == start) break;

                hullSegs.Add(((cur.X, cur.Y), (bestNext.X, bestNext.Y)));
                prevAngle = Math.Atan2(bestNext.Y - cur.Y, bestNext.X - cur.X);
                cur = bestNext;
                hull.Add(cur);
                visited.Add(cur);
            }

            if (hull.Count < 3) return 0;

            var polyEnt = new CadPolylineEntity
            {
                LayerName = "Дороги_Асфальт_Покрытие",
                NetworkType = "Автомобильная дорога",
                Material = "ДОР_МАГ",
                BlockName = "AUTO_VISION",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsUserEdited = true
            };

            foreach (var h in hull)
            {
                // Если рядом (<= 0.25 м) есть вершина бордюра — притягиваем «точка в точку»
                double vx = h.X, vy = h.Y, vz = h.Z;
                if (curbs.Count > 0)
                {
                    var snap = FindNearestPointOnEntities(vx, vy, curbs, 0.25);
                    if (snap.HasValue) { vx = snap.Value.X; vy = snap.Value.Y; }
                }
                polyEnt.Points.Add((vx, vy));
                polyEnt.PointZ.Add(vz);
            }

            // Замыкаем контур асфальта
            polyEnt.Points.Add(polyEnt.Points[0]);
            polyEnt.PointZ.Add(polyEnt.PointZ[0]);

            project.CadEntities.Add(polyEnt);
            builtCoveragePolygons.Add(polyEnt.Points.ToList());
            return 1;
        }

        private static (int GcpCount, int CircleWells, int Braces) ProcessSpecialFieldBehaviors(UnifiedProjectModel project)
        {
            int gcpCount = 0, circleWells = 0, braces = 0;

            var classified = SurveyPoints
                .Select(pt => (Pt: pt, Info: FieldCodeDictionaryEngine.RefineWithSpatialContext(
                    pt, FieldCodeDictionaryEngine.ClassifyCode(pt.RawCode), SurveyPoints, project)))
                .ToList();

            // 1. Точки «угол» -> опорные точки привязки ортофотоплана (GCP)
            foreach (var item in classified.Where(x => x.Info.Behavior == FieldFeatureBehavior.GcpOrthoAnchor))
            {
                if (!PhotogrammetryEngine.DxfControlPoints.Any(g => Hypot(g.E - item.Pt.X, g.N - item.Pt.Y) < 0.05))
                {
                    PhotogrammetryEngine.DxfControlPoints.Add(new DxfControlPoint
                    {
                        E = item.Pt.X,
                        N = item.Pt.Y,
                        Z = item.Pt.Z,
                        Kind = $"Угол_{item.Pt.Number}"
                    });
                    gcpCount++;
                }
            }

            // 2. «колод.край» -> окружность колодца по диаметру от края до края (0.35 .. 3.0 м)
            var rimPts = new HashSet<FieldSurveyPoint>(classified.Where(x => x.Info.Behavior == FieldFeatureBehavior.WellRimCircle).Select(x => x.Pt));
            while (rimPts.Count >= 2)
            {
                var p1 = rimPts.First();
                rimPts.Remove(p1);

                var p2 = rimPts
                    .Where(o => { double d = Hypot(o.X - p1.X, o.Y - p1.Y); return d >= 0.35 && d <= 3.0; })
                    .OrderBy(o => Hypot(o.X - p1.X, o.Y - p1.Y))
                    .FirstOrDefault();

                if (p2 == null) continue;
                rimPts.Remove(p2);

                double cx = (p1.X + p2.X) * 0.5;
                double cy = (p1.Y + p2.Y) * 0.5;
                double cz = (p1.Z + p2.Z) * 0.5;
                double r = Hypot(p2.X - p1.X, p2.Y - p1.Y) * 0.5;

                var circleEnt = new CadPolylineEntity
                {
                    LayerName = "Подземные_Колодцы_Контур",
                    NetworkType = "Канализация / Колодец",
                    Material = "КР_КОЛ",
                    BlockName = "AUTO_VISION",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsEngineeringNetwork = true,
                    IsUserEdited = true
                };

                const int segs = 24;
                for (int s = 0; s <= segs; s++)
                {
                    double ang = 2.0 * Math.PI * s / segs;
                    circleEnt.Points.Add((cx + r * Math.Cos(ang), cy + r * Math.Sin(ang)));
                    circleEnt.PointZ.Add(cz);
                }

                project.CadEntities.Add(circleEnt);
                circleWells++;
            }

            // 3. Упоры: «нога» -> подкос к ближайшей опоре (<= 2.5 м), «кам.упор» -> к забору (<= 0.8 м)
            var poles = classified.Where(x => x.Info.NormalizedCode is "71400020" or "ФОНАРЬ").Select(x => x.Pt).ToList();

            foreach (var leg in classified.Where(x => x.Info.NormalizedCode == "НОГА"))
            {
                var nearestPole = poles
                    .Where(p => Hypot(p.X - leg.Pt.X, p.Y - leg.Pt.Y) <= 2.5)
                    .OrderBy(p => Hypot(p.X - leg.Pt.X, p.Y - leg.Pt.Y))
                    .FirstOrDefault();

                if (nearestPole != null)
                {
                    var braceLine = new CadPolylineEntity
                    {
                        LayerName = "ЛЭП_Упоры_Опор",
                        NetworkType = "Электроснабжение",
                        Material = "НОГА",
                        BlockName = "AUTO_VISION",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };
                    braceLine.Points.Add((nearestPole.X, nearestPole.Y)); braceLine.PointZ.Add(nearestPole.Z);
                    braceLine.Points.Add((leg.Pt.X, leg.Pt.Y));           braceLine.PointZ.Add(leg.Pt.Z);
                    project.CadEntities.Add(braceLine);
                    braces++;
                }
            }

            return (gcpCount, circleWells, braces);
        }

        public static (int BuiltLines, int SuppressedOutliers) StitchSurveyPointsWithVision(
            UnifiedProjectModel project,
            double maxStepMeters = 14.0,
            bool refineEdgesWithVision = false)
        {
            if (SurveyPoints.Count < 2) return (0, 0);

            // Удаляем только прошлый прогон автосшивки
            project.CadEntities.RemoveAll(e => string.Equals(e.BlockName, "AUTO_VISION", StringComparison.Ordinal));

            // Собираем координаты пикетов, которые пользователь уже собрал через «Обвести зону» (USER_STITCHED),
            // чтобы автосборка не дублировала их, а строила только оставшиеся объекты вокруг них
            var alreadyUsedCoords = new HashSet<string>();
            foreach (var uEnt in project.CadEntities.Where(e => e.IsVisible && string.Equals(e.BlockName, "USER_STITCHED", StringComparison.Ordinal)))
            {
                foreach (var uPt in uEnt.Points)
                    alreadyUsedCoords.Add($"{Math.Round(uPt.X, 2)}_{Math.Round(uPt.Y, 2)}");
            }

            var remainingPoints = SurveyPoints
                .Where(p => !alreadyUsedCoords.Contains($"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}"))
                .ToList();
            var (_, wellsBuilt, bracesBuilt) = ProcessSpecialFieldBehaviors(project);

            int builtCount = wellsBuilt + bracesBuilt;
            int outliers = 0;

            var classified = remainingPoints
                .Select(pt => (Pt: pt, Info: FieldCodeDictionaryEngine.RefineWithSpatialContext(
                    pt, FieldCodeDictionaryEngine.ClassifyCode(pt.RawCode), SurveyPoints, project)))
                .ToList();

            // 1. Все точки покрытия (асф, дор.грун, плита)
            var asphaltPts = classified
                .Where(x => x.Info.NormalizedCode is "ДОР_МАГ" or "ДОР_КВ" or "ПЛИТА" ||
                            (x.Pt.RawCode ?? "").Contains("асф", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Pt)
                .ToList();

            var builtCurbs = new List<CadPolylineEntity>();
            var allBuiltSegments = new List<((double X, double Y) A, (double X, double Y) B)>();

            // 2. Сначала строим бордюры (шаг строго <= 14 м, плавный ход)
            var curbPts = classified.Where(x => x.Info.NormalizedCode == "БР").Select(x => x.Pt).ToList();

            foreach (var chain in BuildCleanNearestChains(curbPts, maxStep: 14.0, maxTurnDeg: 75.0, isClosedPolygon: false, allBuiltSegments))
            {
                var ent = CreateAutoEntity("Дороги_Бордюры", "Автомобильная дорога", "БР", "", false, chain);
                project.CadEntities.Add(ent);
                builtCurbs.Add(ent);
                builtCount++;
            }

            // 3. Единый контур асфальта по точкам АСФ (без прыжков > 15 м)
            if (asphaltPts.Count >= 3)
            {
                builtCount += BuildCleanAsphaltHull(project, asphaltPts, builtCurbs, maxEdgeM: 15.0);
            }

            // 4. Здания и строения (шаг <= 18 м, замыкание контура)
            var buildingGroups = classified
                .Where(x => x.Info.NormalizedCode is "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП")
                .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName, x.Info.ExtractedSemantics));

            foreach (var grp in buildingGroups)
            {
                var info = grp.First().Info;
                var pts = grp.Select(x => x.Pt).ToList();

                foreach (var chain in BuildCleanNearestChains(pts, maxStep: 18.0, maxTurnDeg: 115.0, isClosedPolygon: true, allBuiltSegments))
                {
                    if (chain.Count < 3) continue;

                    var ent = CreateAutoEntity(info.LayerName, info.NetworkType, info.NormalizedCode, info.ExtractedSemantics, false, chain);

                    if (Hypot(chain[0].X - chain[^1].X, chain[0].Y - chain[^1].Y) <= 20.0)
                    {
                        ent.Points.Add((chain[0].X, chain[0].Y));
                        ent.PointZ.Add(chain[0].Z);
                    }

                    project.CadEntities.Add(ent);
                    builtCount++;
                }
            }

            // 5. Остальные линейные объекты: заборы, откосы, подошвы, сети
            var otherGroups = classified
                .Where(x => x.Info.Behavior is FieldFeatureBehavior.PolylineFeature or FieldFeatureBehavior.ClosedPolygonFeature &&
                            x.Info.NormalizedCode is not ("БР" or "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП" or "ДОР_МАГ" or "ДОР_КВ" or "ПЛИТА"))
                .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName, x.Info.ExtractedSemantics));

            foreach (var grp in otherGroups)
            {
                var info = grp.First().Info;
                var pts = grp.Select(x => x.Pt).ToList();
                bool isClosed = info.Behavior == FieldFeatureBehavior.ClosedPolygonFeature;
                double step = info.NormalizedCode == "ЗАБ" ? 16.0 : 14.0;

                foreach (var chain in BuildCleanNearestChains(pts, maxStep: step, maxTurnDeg: 85.0, isClosedPolygon: isClosed, allBuiltSegments))
                {
                    var ent = CreateAutoEntity(info.LayerName, info.NetworkType, info.NormalizedCode, info.ExtractedSemantics, info.IsEngineeringNetwork, chain);

                    if (isClosed && chain.Count >= 3 && Hypot(chain[0].X - chain[^1].X, chain[0].Y - chain[^1].Y) <= step)
                    {
                        ent.Points.Add((chain[0].X, chain[0].Y));
                        ent.PointZ.Add(chain[0].Z);
                    }

                    project.CadEntities.Add(ent);
                    builtCount++;
                }
            }

            project.RebuildLayerStatesFromEntities();
            return (builtCount, outliers);
        }

        private static List<List<FieldSurveyPoint>> BuildCleanNearestChains(
            List<FieldSurveyPoint> pool,
            double maxStep,
            double maxTurnDeg,
            bool isClosedPolygon,
            List<((double X, double Y) A, (double X, double Y) B)> globalSegments)
        {
            var result = new List<List<FieldSurveyPoint>>();
            var unvisited = new HashSet<FieldSurveyPoint>(pool);

            while (unvisited.Count >= 2)
            {
                // Стартуем с крайней точки (у которой меньше всего соседей в радиусе maxStep)
                var start = unvisited
                    .OrderBy(p => unvisited.Count(o => o != p && Hypot(o.X - p.X, o.Y - p.Y) <= maxStep))
                    .ThenBy(p => p.Number)
                    .First();

                unvisited.Remove(start);
                var chain = new List<FieldSurveyPoint> { start };
                var localSegs = new List<((double X, double Y) A, (double X, double Y) B)>();
                double dirX = 0, dirY = 0;
                bool hasDir = false;

                while (unvisited.Count > 0)
                {
                    var cur = chain[^1];
                    FieldSurveyPoint? bestNext = null;

                    var candidates = unvisited
                        .Select(c => (Pt: c, Dx: c.X - cur.X, Dy: c.Y - cur.Y, Dist: Hypot(c.X - cur.X, c.Y - cur.Y)))
                        .Where(x => x.Dist >= 0.15 && x.Dist <= maxStep)
                        .OrderBy(x => x.Dist);

                    foreach (var cand in candidates)
                    {
                        if (CrossesAnyWall((cur.X, cur.Y), (cand.Pt.X, cand.Pt.Y), localSegs)) continue;
                        if (!isClosedPolygon && CrossesAnyWall((cur.X, cur.Y), (cand.Pt.X, cand.Pt.Y), globalSegments)) continue;

                        if (hasDir)
                        {
                            double ux = cand.Dx / cand.Dist, uy = cand.Dy / cand.Dist;
                            double dot = Math.Clamp(dirX * ux + dirY * uy, -1.0, 1.0);
                            double turnDeg = Math.Acos(dot) * 180.0 / Math.PI;
                            if (turnDeg > maxTurnDeg) continue;
                        }

                        bestNext = cand.Pt;
                        break;
                    }

                    if (bestNext == null) break;

                    double stepD = Hypot(bestNext.X - cur.X, bestNext.Y - cur.Y);
                    dirX = (bestNext.X - cur.X) / stepD;
                    dirY = (bestNext.Y - cur.Y) / stepD;
                    hasDir = true;

                    localSegs.Add(((cur.X, cur.Y), (bestNext.X, bestNext.Y)));
                    chain.Add(bestNext);
                    unvisited.Remove(bestNext);
                }

                if (chain.Count >= 2)
                {
                    globalSegments.AddRange(localSegs);
                    result.Add(chain);
                }
            }

            return result;
        }

        private static int BuildCleanAsphaltHull(
            UnifiedProjectModel project,
            List<FieldSurveyPoint> asphaltPts,
            List<CadPolylineEntity> curbs,
            double maxEdgeM)
        {
            var pts = asphaltPts
                .GroupBy(p => $"{Math.Round(p.X, 2)}_{Math.Round(p.Y, 2)}")
                .Select(g => g.First())
                .ToList();
            if (pts.Count < 3) return 0;

            var start = pts.OrderBy(p => p.Y).ThenBy(p => p.X).First();
            var hull = new List<FieldSurveyPoint> { start };
            var visited = new HashSet<FieldSurveyPoint> { start };
            var hullSegs = new List<((double X, double Y) A, (double X, double Y) B)>();
            var cur = start;
            double prevAngle = Math.PI;

            for (int step = 0; step < pts.Count * 2; step++)
            {
                var nearestCandidates = pts
                    .Where(p => p != cur && (!visited.Contains(p) || (p == start && hull.Count >= 3)))
                    .Select(p => (Pt: p, Dist: Hypot(p.X - cur.X, p.Y - cur.Y)))
                    .Where(x => x.Dist >= 0.2 && x.Dist <= maxEdgeM)
                    .OrderBy(x => x.Dist)
                    .Take(6)
                    .Select(x => x.Pt)
                    .ToList();

                if (nearestCandidates.Count == 0) break;

                FieldSurveyPoint? bestNext = null;
                double bestRightTurn = double.MaxValue;

                foreach (var cand in nearestCandidates)
                {
                    if (cand != start && CrossesAnyWall((cur.X, cur.Y), (cand.X, cand.Y), hullSegs))
                        continue;

                    double ang = Math.Atan2(cand.Y - cur.Y, cand.X - cur.X);
                    double backAng = (prevAngle + Math.PI) % (2.0 * Math.PI);
                    double turn = (backAng - ang + 4.0 * Math.PI) % (2.0 * Math.PI);
                    if (turn < 1e-4) turn = 2.0 * Math.PI;

                    if (turn < bestRightTurn)
                    {
                        bestRightTurn = turn;
                        bestNext = cand;
                    }
                }

                if (bestNext == null || bestNext == start) break;

                hullSegs.Add(((cur.X, cur.Y), (bestNext.X, bestNext.Y)));
                prevAngle = Math.Atan2(bestNext.Y - cur.Y, bestNext.X - cur.X);
                cur = bestNext;
                hull.Add(cur);
                visited.Add(cur);
            }

            if (hull.Count < 3) return 0;

            var polyEnt = new CadPolylineEntity
            {
                LayerName = "Дороги_Асфальт_Покрытие",
                NetworkType = "Автомобильная дорога",
                Material = "ДОР_МАГ",
                BlockName = "AUTO_VISION",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsUserEdited = true
            };

            foreach (var h in hull)
            {
                double vx = h.X, vy = h.Y, vz = h.Z;
                if (curbs.Count > 0)
                {
                    var snap = FindNearestPointOnEntities(vx, vy, curbs, 0.25);
                    if (snap.HasValue) { vx = snap.Value.X; vy = snap.Value.Y; }
                }

                polyEnt.Points.Add((vx, vy));
                polyEnt.PointZ.Add(vz);
            }

            polyEnt.Points.Add(polyEnt.Points[0]);
            polyEnt.PointZ.Add(polyEnt.PointZ[0]);

            project.CadEntities.Add(polyEnt);
            return 1;
        }

        private static bool SegmentPassesThroughRoadPoints(
            (double X, double Y) a, (double X, double Y) b,
            List<FieldSurveyPoint> roadPts, double clearanceM)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-4) return false;

            foreach (var rp in roadPts)
            {
                double t = ((rp.X - a.X) * dx + (rp.Y - a.Y) * dy) / len2;
                if (t <= 0.08 || t >= 0.92) continue; // не считаем саму стену у края
                double px = a.X + t * dx, py = a.Y + t * dy;
                if (Hypot(rp.X - px, rp.Y - py) < clearanceM)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Строит замкнутые полигоны асфальтового покрытия по облаку точек АСФ (без зигзагообразных линий).
        /// </summary>
        private static int BuildAsphaltRoadPolygonsFromPoints(UnifiedProjectModel project, List<FieldSurveyPoint> pts, double clusterRadiusM)
        {
            var remaining = new HashSet<FieldSurveyPoint>(pts);
            int created = 0;

            while (remaining.Count >= 3)
            {
                var seed = remaining.First();
                remaining.Remove(seed);
                var cluster = new List<FieldSurveyPoint> { seed };
                var q = new Queue<FieldSurveyPoint>();
                q.Enqueue(seed);

                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    var neighbors = remaining.Where(o => Hypot(o.X - cur.X, o.Y - cur.Y) <= clusterRadiusM).ToList();
                    foreach (var nb in neighbors)
                    {
                        remaining.Remove(nb);
                        cluster.Add(nb);
                        q.Enqueue(nb);
                    }
                }

                if (cluster.Count < 3) continue;

                // Внешний огибающий контур проезжей части (Monotone Chain Hull) для заливки асфальтом
                var hull = ComputeConvexHull(cluster.Select(p => (p.X, p.Y)).ToList());
                if (hull.Count < 3) continue;
                hull.Add(hull[0]);

                var roadPoly = new CadPolylineEntity
                {
                    LayerName = "Дороги_Асфальт_Покрытие",
                    NetworkType = "Автомобильная дорога",
                    Material = "ДОР_МАГ",
                    BlockName = "AUTO_VISION",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsUserEdited = true
                };
                roadPoly.Points.AddRange(hull);
                project.CadEntities.Add(roadPoly);
                created++;
            }

            return created;
        }

        private static List<(double X, double Y)> SimplifySmoothPolyline(List<(double X, double Y)> pts, double toleranceM)
        {
            if (pts.Count <= 2) return pts;

            var res = new List<(double X, double Y)> { pts[0] };
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var prev = res[^1];
                var cur = pts[i];
                var next = pts[i + 1];
                double dx = next.X - prev.X, dy = next.Y - prev.Y;
                double len = Hypot(dx, dy);
                if (len < 1e-4) continue;

                double perpDist = Math.Abs((cur.X - prev.X) * dy - (cur.Y - prev.Y) * dx) / len;
                if (perpDist >= toleranceM)
                    res.Add(cur);
            }
            res.Add(pts[^1]);
            return res;
        }

        private static List<(double X, double Y)> RegularizeBuildingRightAngles(List<(double X, double Y)> pts)
        {
            if (pts.Count < 4) return pts;

            var res = new List<(double X, double Y)>(pts);
            for (int i = 1; i < res.Count - 1; i++)
            {
                var p0 = res[i - 1];
                var p1 = res[i];
                var p2 = res[i + 1];

                double v1x = p1.X - p0.X, v1y = p1.Y - p0.Y;
                double v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
                double l1 = Hypot(v1x, v1y), l2 = Hypot(v2x, v2y);
                if (l1 < 0.5 || l2 < 0.5) continue;

                double dot = Math.Clamp((v1x * v2x + v1y * v2y) / (l1 * l2), -1.0, 1.0);
                double ang = Math.Acos(dot) * 180.0 / Math.PI;

                if (ang >= 78.0 && ang <= 102.0)
                {
                    // Проецируем p2 на перпендикуляр к p0->p1
                    double nx = -v1y / l1, ny = v1x / l1;
                    double proj = (p2.X - p1.X) * nx + (p2.Y - p1.Y) * ny;
                    res[i + 1] = (p1.X + nx * proj, p1.Y + ny * proj);
                }
            }
            return res;
        }

        private static List<(double X, double Y)> ComputeConvexHull(List<(double X, double Y)> points)
        {
            var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
            if (sorted.Count <= 3) return sorted;

            static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b)
                => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

            var lower = new List<(double X, double Y)>();
            foreach (var p in sorted)
            {
                while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0) lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }

            var upper = new List<(double X, double Y)>();
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                var p = sorted[i];
                while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0) upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }

            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }

        /// <summary>
        /// Правило ГОСТ: горизонтали и линии рельефа/откосов обрываются на контурах зданий и проезжей части дорог
        /// (не перепрыгивают через дома и асфальт).
        /// </summary>
        public static int ClipReliefLinesByBuildingsAndRoads(UnifiedProjectModel project)
        {
            // 1. Замкнутые полигоны преград (здания и дорожные покрытия)
            var barriers = new List<List<(double X, double Y)>>();
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 4) continue;
                string l = (ent.LayerName ?? string.Empty).ToLowerInvariant();
                bool isBarrier = l.Contains("здан") || l.Contains("дом") || l.Contains("строен") ||
                                 l.Contains("асфальт_покрытие") || l.Contains("пр_мост");
                if (!isBarrier) continue;

                if (Hypot(ent.Points[0].X - ent.Points[^1].X, ent.Points[0].Y - ent.Points[^1].Y) <= 1.0)
                    barriers.Add(ent.Points.ToList());
            }

            if (barriers.Count == 0) return 0;

            int clippedCount = 0;
            var newEntities = new List<CadPolylineEntity>();
            var toRemove = new List<CadPolylineEntity>();

            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 2) continue;
                string l = (ent.LayerName ?? string.Empty).ToLowerInvariant();
                bool isRelief = l.StartsWith("цмм_горизонталь") || l.Contains("рельеф") || l.Contains("горизонт") || ent.Material == "РЕЛ";
                if (!isRelief) continue;

                // Оставляем только сегменты, середина которых НЕ лежит внутри здания или дороги
                var currentRun = new List<(double X, double Y)>();
                var currentZ = new List<double>();
                bool wasCut = false;

                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var pt = ent.Points[i];
                    double z = i < ent.PointZ.Count ? ent.PointZ[i] : 0.0;

                    if (i == 0)
                    {
                        if (!IsPointInsideAnyBarrier(pt.X, pt.Y, barriers))
                        {
                            currentRun.Add(pt);
                            currentZ.Add(z);
                        }
                        else wasCut = true;
                        continue;
                    }

                    var prev = ent.Points[i - 1];
                    double midX = (prev.X + pt.X) * 0.5;
                    double midY = (prev.Y + pt.Y) * 0.5;
                    bool segInside = IsPointInsideAnyBarrier(midX, midY, barriers) || IsPointInsideAnyBarrier(pt.X, pt.Y, barriers);

                    if (!segInside)
                    {
                        if (currentRun.Count == 0)
                        {
                            currentRun.Add(prev);
                            currentZ.Add(i - 1 < ent.PointZ.Count ? ent.PointZ[i - 1] : 0.0);
                        }
                        currentRun.Add(pt);
                        currentZ.Add(z);
                    }
                    else
                    {
                        wasCut = true;
                        if (currentRun.Count >= 2)
                        {
                            newEntities.Add(CloneSubRelief(ent, currentRun, currentZ));
                            clippedCount++;
                        }
                        currentRun.Clear();
                        currentZ.Clear();
                    }
                }

                if (wasCut)
                {
                    toRemove.Add(ent);
                    if (currentRun.Count >= 2)
                    {
                        newEntities.Add(CloneSubRelief(ent, currentRun, currentZ));
                        clippedCount++;
                    }
                }
            }

            if (toRemove.Count > 0)
            {
                var remSet = new HashSet<CadPolylineEntity>(toRemove);
                project.CadEntities.RemoveAll(remSet.Contains);
                project.CadEntities.AddRange(newEntities);
            }

            return clippedCount;
        }

        private static bool IsPointInsideAnyBarrier(double x, double y, List<List<(double X, double Y)>> barriers)
        {
            foreach (var poly in barriers)
            {
                bool inside = false;
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                {
                    if (((poly[i].Y > y) != (poly[j].Y > y)) &&
                        (x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                        inside = !inside;
                }
                if (inside) return true;
            }
            return false;
        }

        private static CadPolylineEntity CloneSubRelief(CadPolylineEntity src, List<(double X, double Y)> pts, List<double> zs)
        {
            var copy = new CadPolylineEntity
            {
                LayerName = src.LayerName,
                NetworkType = src.NetworkType,
                Material = src.Material,
                WorkStatus = src.WorkStatus,
                IsUserEdited = true
            };
            copy.Points.AddRange(pts);
            copy.PointZ.AddRange(zs);
            return copy;
        }

        private static bool CrossesAnyWall((double X, double Y) p1, (double X, double Y) p2, List<((double X, double Y) A, (double X, double Y) B)> walls)
        {
            foreach (var w in walls)
            {
                if (SegmentsIntersectStrict(p1, p2, w.A, w.B)) return true;
            }
            return false;
        }

        private static bool SegmentsIntersectStrict((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
        {
            double ccw1 = (d.Y - a.Y) * (c.X - a.X) - (c.Y - a.Y) * (d.X - a.X);
            double ccw2 = (d.Y - b.Y) * (c.X - b.X) - (c.Y - b.Y) * (d.X - b.X);
            double ccw3 = (c.Y - a.Y) * (b.X - a.X) - (b.Y - a.Y) * (c.X - a.X);
            double ccw4 = (d.Y - a.Y) * (b.X - a.X) - (b.Y - a.Y) * (d.X - a.X);
            return ((ccw1 > 0) != (ccw2 > 0)) && ((ccw3 > 0) != (ccw4 > 0));
        }

        private static double EvaluateVisionCorridorPenalty(double x1, double y1, double x2, double y2, UnifiedProjectModel project)
        {
            var cStart = SampleCombinedPhotoColor(x1, y1, project);
            var cEnd = SampleCombinedPhotoColor(x2, y2, project);
            var cMid = SampleCombinedPhotoColor((x1 + x2) * 0.5, (y1 + y2) * 0.5, project);
            if (!cStart.HasValue || !cEnd.HasValue || !cMid.HasValue) return 0.0;
            double lumStart = 0.299 * cStart.Value.Red + 0.587 * cStart.Value.Green + 0.114 * cStart.Value.Blue;
            double lumEnd = 0.299 * cEnd.Value.Red + 0.587 * cEnd.Value.Green + 0.114 * cEnd.Value.Blue;
            double lumMid = 0.299 * cMid.Value.Red + 0.587 * cMid.Value.Green + 0.114 * cMid.Value.Blue;
            // Если середина отрезка резко отличается по яркости от обеих точек (например, перепрыгнули через тёмный асфальт или зелёный газон)
            double endpointsAvg = (lumStart + lumEnd) * 0.5;
            return Math.Abs(lumMid - endpointsAvg);
        }
        private static (double X, double Y) SnapMidpointToVisualEdge(double x1, double y1, double x2, double y2, UnifiedProjectModel project)
        {
            double mx = (x1 + x2) * 0.5, my = (y1 + y2) * 0.5;
            double dx = x2 - x1, dy = y2 - y1;
            double len = Math.Max(1e-4, Hypot(dx, dy));
            double nx = -dy / len, ny = dx / len; // Нормаль поперёк отрезка
            double bestGradient = -1.0;
            (double X, double Y) bestPt = (mx, my);
            // Ищем максимальный перепад яркости (грань бордюра / цоколя) в коридоре ±1.2 м
            for (double offset = -1.2; offset <= 1.2; offset += 0.3)
            {
                var cLeft = SampleCombinedPhotoColor(mx + nx * (offset - 0.25), my + ny * (offset - 0.25), project);
                var cRight = SampleCombinedPhotoColor(mx + nx * (offset + 0.25), my + ny * (offset + 0.25), project);
                if (!cLeft.HasValue || !cRight.HasValue) continue;
                double grad = Math.Abs(cLeft.Value.Red - cRight.Value.Red) +
                Math.Abs(cLeft.Value.Green - cRight.Value.Green) +
                Math.Abs(cLeft.Value.Blue - cRight.Value.Blue);
                if (grad > bestGradient)
                {
                    bestGradient = grad;
                    bestPt = (mx + nx * offset, my + ny * offset);
                }
            }
            return bestGradient > 35.0 ? bestPt : (mx, my);
        }
        private static SKColor? SampleCombinedPhotoColor(double wx, double wy, UnifiedProjectModel project)
        {
            // Сначала ищем в сшитых 3D-треугольниках панорам/БПЛА
            foreach (var tri in PhotogrammetryEngine.LoadedMeshTriangles)
            {
                double minX = Math.Min(tri.V1.X, Math.Min(tri.V2.X, tri.V3.X));
                double maxX = Math.Max(tri.V1.X, Math.Max(tri.V2.X, tri.V3.X));
                double minY = Math.Min(tri.V1.Y, Math.Min(tri.V2.Y, tri.V3.Y));
                double maxY = Math.Max(tri.V1.Y, Math.Max(tri.V2.Y, tri.V3.Y));
                if (wx >= minX && wx <= maxX && wy >= minY && wy <= maxY)
                    return new SKColor(tri.R, tri.G, tri.B);
            }
            return GeoAndRasterEngine.SampleTerrainColorAtMsk25(wx, wy, project.Orthophotos);
        }
        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}