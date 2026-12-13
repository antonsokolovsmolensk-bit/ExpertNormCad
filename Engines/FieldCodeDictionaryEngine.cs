using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public enum FieldFeatureBehavior
    {
        ElevationOnlyPoint,   // Одиночный высотный пикет (отм, навал, рельеф, мусор) — НИКОГДА не соединяется линией
        GcpOrthoAnchor,       // Точка привязки ортофотоплана (угол) — передаётся в PhotogrammetryEngine.DxfControlPoints
        PointSymbol,          // Точечный условный знак (люк, опора, фонарь, полусфера, дор.знак, колонка, насос, молниеотвод)
        WellRimCircle,        // Край колодца (колод.край) — строит окружность по диаметру от края до края
        SupportBrace,         // Упор / подкос (нога к опоре, кам.упор к забору в плане <= 0.8 м)
        StairToBuilding,      // Лестница / крыльцо (лест/лист/лес) — перпендикулярами к стене дома
        CoverageSurface,      // Покрытие (асф, щеб, бет.площ, плит) — натягивается между границами
        PolylineFeature,      // Линейный объект (борд, отк/бров, подош, забор, отбойник, мет.отб, пласт.отб, вал.асф, промоин, кирпич, шлаг, стенд, сети)
        ClosedPolygonFeature  // Замкнутый контур (здн/здан, гараж, метал.пав/контейн, ТП, клумб, скал)
    }

    public sealed class FieldCodeInterpretation
    {
        public string NormalizedCode = string.Empty;
        public string LayerName = "Ситуация_Прочее";
        public string NetworkType = "Ситуация";
        public FieldFeatureBehavior Behavior = FieldFeatureBehavior.ElevationOnlyPoint;
        public bool IsEngineeringNetwork;
        public string ExtractedSemantics = string.Empty; // например: кол-во кабелей КЛ, номер ТП, ОВТ/ОНТ
    }

    /// <summary>
    /// Распознаватель живых полевых кодов съёмки (по вхождению корней слов, с точками или без)
    /// с контекстным анализом соседних пикетов в плане (радиус 0.5 .. 0.8 м).
    /// </summary>
    public static class FieldCodeDictionaryEngine
    {
        public static FieldCodeInterpretation ClassifyCode(string? rawCode)
        {
            string raw = (rawCode ?? string.Empty).Trim();
            string c = raw.ToLowerInvariant().Replace('ё', 'е');

            if (string.IsNullOrWhiteSpace(c) || c == "0" || c == "defpoints" ||
                double.TryParse(c.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                return new FieldCodeInterpretation { NormalizedCode = "ОТМ", LayerName = "Рельеф_Отметки", Behavior = FieldFeatureBehavior.ElevationOnlyPoint };
            }

            // 1. Опорные точки привязки ортофотоплана / космоснимка (угол)
            if (c.Contains("угол") || c.Contains("опорн") || c == "gcp")
                return new FieldCodeInterpretation { NormalizedCode = "УГОЛ_GCP", LayerName = "Геодезия_Опорные_Точки", Behavior = FieldFeatureBehavior.GcpOrthoAnchor };

            // 2. Одиночные высотные отметки и навалы (отм, от м, навал, рельеф, мусор) — НИКОГДА не соединяются линиями
            if (Regex.IsMatch(c, @"(^|[\s\._-])от\s*м") || c.Contains("отмет") || c.Contains("навал") ||
                c.Contains("рельеф") || c.Contains("мусор") || c.Contains("свалк") || c.Contains("пикет"))
                return new FieldCodeInterpretation { NormalizedCode = "ОТМ", LayerName = "Рельеф_Отметки", Behavior = FieldFeatureBehavior.ElevationOnlyPoint };

            // 3. Край колодца (колод.край / кр.кол / край кол) -> окружность от края до края
            if ((c.Contains("колод") || c.Contains("кол")) && c.Contains("край") || c.StartsWith("кр.кол") || c.StartsWith("кр кол"))
                return new FieldCodeInterpretation { NormalizedCode = "КР_КОЛ", LayerName = "Подземные_Колодцы_Контур", NetworkType = "Канализация / Колодец", Behavior = FieldFeatureBehavior.WellRimCircle, IsEngineeringNetwork = true };

            // 4. Смотровые сооружения сетей: канализационный колодец отдельно от общего люка.
            if (c.Contains("колод") && c.Contains("канализац"))
                return new FieldCodeInterpretation { NormalizedCode = "КОЛОДЕЦ_КАН", LayerName = "Канализация_Колодцы", NetworkType = "Канализация", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("люк") || c.Contains("колод"))
                return new FieldCodeInterpretation { NormalizedCode = "ЛЮК", LayerName = "Подземные_Колодцы", NetworkType = "Канализация / Колодец", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };

            // 5. Упоры (нога -> упор столба; кам.упор -> подпорка забора)
            if (c.Contains("нога"))
                return new FieldCodeInterpretation { NormalizedCode = "НОГА", LayerName = "ЛЭП_Упоры_Опор", NetworkType = "Электроснабжение", Behavior = FieldFeatureBehavior.SupportBrace };
            if (c.Contains("упор"))
                return new FieldCodeInterpretation { NormalizedCode = "КАМ_УПОР", LayerName = "Границы_Упоры_Заборов", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.SupportBrace };

            // 6. Подошва / дно (контекстно уточняется в RefineWithSpatialContext по колодцам/стенкам/ливнёвкам/рекам в плане <= 0.8 м)
            if (c.Contains("подош") || c == "дно" || c.StartsWith("дно ") || c.StartsWith("дно."))
                return new FieldCodeInterpretation { NormalizedCode = "ПОДОШ", LayerName = "Рельеф_Подошвы_Откосов", NetworkType = "Рельеф", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 7. Откос / бровка / промоина / скала
            if (c.Contains("промоин"))
                return new FieldCodeInterpretation { NormalizedCode = "ПРОМОИН", LayerName = "Рельеф_Промоины", NetworkType = "Рельеф", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("отк") || c.Contains("бров"))
                return new FieldCodeInterpretation { NormalizedCode = "31200010", LayerName = "Рельеф_Откосы", NetworkType = "Рельеф", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("скал"))
                return new FieldCodeInterpretation { NormalizedCode = "61200020", LayerName = "Грунты_Скалы", NetworkType = "Грунты", Behavior = FieldFeatureBehavior.ClosedPolygonFeature };

            // Дополнительные коды дорожного профиля и городской пешеходной инфраструктуры.
            // Они уточняют семантику объекта; материал покрытия хранится отдельно.
            if (c.Contains("пешеходный переход") || c.Contains("зебр"))
                return new FieldCodeInterpretation { NormalizedCode = "ПЕШ_ПЕРЕХ", LayerName = "Дороги_ПешеходныеПереходы", NetworkType = "Пешеходная инфраструктура", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("тротуар"))
                return new FieldCodeInterpretation { NormalizedCode = "ТР", LayerName = "НП_Тротуары", NetworkType = "Пешеходная инфраструктура", Behavior = FieldFeatureBehavior.CoverageSurface, ExtractedSemantics = c.Contains("асф") ? "1=А" : (c.Contains("плит") ? "1=Бр" : "") };
            if (c.Contains("отмостк"))
                return new FieldCodeInterpretation { NormalizedCode = "ОТМОСТКА", LayerName = "НП_Отмостки", NetworkType = "Пешеходная инфраструктура", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("пешеход") && (c.Contains("дорож") || c.Contains("троп")))
                return new FieldCodeInterpretation { NormalizedCode = "ПЕШ_ДОР", LayerName = "НП_ПешеходныеДорожки", NetworkType = "Пешеходная инфраструктура", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("разделитель") && c.Contains("полос"))
                return new FieldCodeInterpretation { NormalizedCode = "РАЗД_ПОЛОСА", LayerName = "Дороги_РазделительнаяПолоса", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("обочин"))
                return new FieldCodeInterpretation { NormalizedCode = "ОБОЧ", LayerName = "Дороги_Обочины", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("кювет") || (c.Contains("придорож") && c.Contains("канав")))
                return new FieldCodeInterpretation { NormalizedCode = "КЮВЕТ", LayerName = "Дороги_Кюветы", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("лоток"))
                return new FieldCodeInterpretation { NormalizedCode = "ЛОТОК", LayerName = "Дороги_ВодоотводныеЛотки", NetworkType = "Водоотвод", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("смен") && c.Contains("покрыт"))
                return new FieldCodeInterpretation { NormalizedCode = "СМЕНА_ПОКР", LayerName = "Дороги_СменаПокрытия", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("стоянк") || c.Contains("парков"))
                return new FieldCodeInterpretation { NormalizedCode = "СТОЯНКА", LayerName = "Дороги_Стоянки", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("светофор"))
                return new FieldCodeInterpretation { NormalizedCode = "СВЕТОФОР", LayerName = "Дороги_Светофоры", NetworkType = "Дорожное движение", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("останов"))
                return new FieldCodeInterpretation { NormalizedCode = "ОСТАН", LayerName = "Дороги_Остановки", NetworkType = "Общественный транспорт", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("проезж") && c.Contains("част"))
                return new FieldCodeInterpretation { NormalizedCode = "ДОР_ПЧ", LayerName = "Дороги_ПроезжаяЧасть", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("ось") && (c.Contains("дорог") || c.Contains("улиц") || c.Contains("проезд")))
                return new FieldCodeInterpretation { NormalizedCode = "ДОР_ОСЬ", LayerName = "Улицы_Оси", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 8. Асфальтовый валик / лежачий полицейский (вал.асф / валик / лежач)
            if ((c.Contains("вал") && c.Contains("асф")) || c.Contains("валик") || c.Contains("лежач"))
                return new FieldCodeInterpretation { NormalizedCode = "ВАЛ_АСФ", LayerName = "Дороги_Водоотводные_Валики", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 9. Покрытия (асфальт, щебень, бетонная площадка / плита)
            if (c.Contains("асф"))
                return new FieldCodeInterpretation { NormalizedCode = "ДОР_МАГ", LayerName = "Дороги_Асфальт_Покрытие", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.CoverageSurface };
            if (c.Contains("щеб"))
                return new FieldCodeInterpretation { NormalizedCode = "ДОР_ГР", LayerName = "Дороги_Щебень_Покрытие", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.CoverageSurface };
            if ((c.Contains("бет") && (c.Contains("площ") || c.Contains("плит"))) || c.Contains("плит"))
                return new FieldCodeInterpretation { NormalizedCode = "ПЛИТА", LayerName = "Дороги_Бетонные_площадки", NetworkType = "Бетонное покрытие", Behavior = FieldFeatureBehavior.CoverageSurface };

            // 10. Бордюр
            if (c.Contains("борд") || Regex.IsMatch(c, @"(^|[\s\._-])бр($|[\s\._-])"))
                return new FieldCodeInterpretation { NormalizedCode = "БР", LayerName = "Дороги_Бордюры", NetworkType = "Автомобильная дорога", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 11. Ограждения: пластиковый отбойник, металлический отбойник, бетонный блок, забор, шлагбаум, стенд
            if (c.Contains("пласт") && c.Contains("отб"))
                return new FieldCodeInterpretation { NormalizedCode = "ПЛАСТ_ОТБ", LayerName = "Дороги_Отбойники_Пластиковые", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if ((c.Contains("мет") && c.Contains("отб")) || c.Contains("отбой") || c.Contains("отб"))
                return new FieldCodeInterpretation { NormalizedCode = "МЕТ_ОТБ", LayerName = "Дороги_Отбойники_Металлические", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if ((c.Contains("бет") && c.Contains("блок")) || c.Contains("блок") || c.Contains("фбс"))
                return new FieldCodeInterpretation { NormalizedCode = "БЕТ_БЛОК", LayerName = "Дороги_Бетонные_Блоки", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("ворот") || c.Contains("калит"))
                return new FieldCodeInterpretation { NormalizedCode = "ВОРОТА", LayerName = "Границы_Ворота", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("забор") || c.Contains("заб") || c.Contains("огр"))
                return new FieldCodeInterpretation { NormalizedCode = "ЗАБ", LayerName = "Границы_Ограждения", NetworkType = "Ограждение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("шлаг") || c.Contains("шла кб"))
                return new FieldCodeInterpretation { NormalizedCode = "ШАГ", LayerName = "Дороги_Шлагбаумы", NetworkType = "Дорожное сооружение", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("стенд"))
                return new FieldCodeInterpretation { NormalizedCode = "СТЕНД", LayerName = "Благоустройство_Стенды", NetworkType = "Ситуация", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 12. Лестница / крыльцо (лест, лист, лес)
            if (c.Contains("лест") || c.Contains("лист") || Regex.IsMatch(c, @"(^|[\s\._-])лес($|[\s\._-])"))
                return new FieldCodeInterpretation { NormalizedCode = "ЛЕСТН", LayerName = "Сооружения_Лестницы", NetworkType = "Здания и сооружения", Behavior = FieldFeatureBehavior.StairToBuilding };

            // 13. Подпорная стенка и кирпичная кладка
            if ((c.Contains("под") && c.Contains("ст")) || c.Contains("подпор"))
                return new FieldCodeInterpretation { NormalizedCode = "ПОД_СТ", LayerName = "Сооружения_Подпорные_стенки", NetworkType = "Подпорная стенка", Behavior = FieldFeatureBehavior.PolylineFeature };
            if (c.Contains("кирпич") || c.Contains("кирп") || c.Contains("кладк"))
                return new FieldCodeInterpretation { NormalizedCode = "КИРП_КЛАД", LayerName = "Сооружения_Кирпичная_кладка", NetworkType = "Сооружение", Behavior = FieldFeatureBehavior.PolylineFeature };

            // 14. Здания, гаражи, металлические павильоны/контейнеры, ТП
            var tpMatch = Regex.Match(c, @"(?:^|[\s.-])(?:к?тп)[\s.№-]*(\d+)?");
            if (tpMatch.Success)
            {
                string tpNum = tpMatch.Groups[1].Success ? $"-{tpMatch.Groups[1].Value}" : "";
                return new FieldCodeInterpretation
                {
                    NormalizedCode = "ТП",
                    LayerName = "Энергетика_ТП",
                    NetworkType = "Электроснабжение",
                    Behavior = FieldFeatureBehavior.ClosedPolygonFeature,
                    ExtractedSemantics = $"9=ТП{tpNum}"
                };
            }
            if (c.Contains("гараж") || c.StartsWith("гар.") || c == "гар")
                return new FieldCodeInterpretation { NormalizedCode = "ГАРАЖ", LayerName = "Здания_Гаражи", NetworkType = "Здания и сооружения", Behavior = FieldFeatureBehavior.ClosedPolygonFeature };
            if (c.Contains("павил") || c.Contains("контейн") || (c.Contains("метал") && c.Contains("пав")))
                return new FieldCodeInterpretation { NormalizedCode = "ПАВИЛЬОН", LayerName = "Сооружения_Павильоны_Контейнеры", NetworkType = "Некапитальное сооружение", Behavior = FieldFeatureBehavior.ClosedPolygonFeature };
            if (c.Contains("здн") || c.Contains("здан") || c.Contains("дом") || c.Contains("стр"))
                return new FieldCodeInterpretation { NormalizedCode = "ДОМ", LayerName = "Здания_Отдельные", NetworkType = "Здания и сооружения", Behavior = FieldFeatureBehavior.ClosedPolygonFeature };

            // 15. Благоустройство и точечные знаки (клумба, полусфера, опора, фонарь, дорожный знак, молниеотвод, насос, колонка)
            if (c.Contains("клумб"))
                return new FieldCodeInterpretation { NormalizedCode = "91200010", LayerName = "Благоустройство_Клумбы", NetworkType = "Растительность", Behavior = FieldFeatureBehavior.ClosedPolygonFeature };
            if (c.Contains("полусфер"))
                return new FieldCodeInterpretation { NormalizedCode = "ПОЛУСФЕР", LayerName = "Дороги_Полусферы", NetworkType = "Дорожное ограждение", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("фонар") || c.Contains("освещ"))
                return new FieldCodeInterpretation { NormalizedCode = "ФОНАРЬ", LayerName = "Освещение_Фонари", NetworkType = "Наружное освещение", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("опор") || c.Contains("столб"))
                return new FieldCodeInterpretation { NormalizedCode = "71400020", LayerName = "ЛЭП_Опоры", NetworkType = "Электроснабжение", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("знак"))
                return new FieldCodeInterpretation { NormalizedCode = "ДОР_ЗНАК", LayerName = "Дороги_ДорожныеЗнаки", NetworkType = "Дорожное движение", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("молн") || c.Contains("громоотв"))
                return new FieldCodeInterpretation { NormalizedCode = "МОЛНИЕОТВОД", LayerName = "Энергетика_Молниеотводы", NetworkType = "Молниезащита", Behavior = FieldFeatureBehavior.PointSymbol };
            if (c.Contains("насос"))
                return new FieldCodeInterpretation { NormalizedCode = "НАСОС", LayerName = "Водоснабжение_Насосы", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("колонк"))
                return new FieldCodeInterpretation { NormalizedCode = "КОЛОНКА", LayerName = "Водоснабжение_Колонки", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };

            // 16. Инженерные сети. Однобуквенные полевые коды принимаются только как отдельный токен.
            bool HasToken(string token) => Regex.IsMatch(c, $@"(^|[\s._-]){Regex.Escape(token)}($|[\s._-])");
            if (c.Contains("гидрант"))
                return new FieldCodeInterpretation { NormalizedCode = "ГИДРАНТ", LayerName = "Водоснабжение_Гидранты", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("задвиж") || c.Contains("вентил"))
                return new FieldCodeInterpretation { NormalizedCode = "АРМАТУРА_ВОД", LayerName = "Водоснабжение_Арматура", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("водомер"))
                return new FieldCodeInterpretation { NormalizedCode = "ВОДОМЕР", LayerName = "Водоснабжение_Водомеры", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("кнс") || (c.Contains("канализац") && c.Contains("насос")))
                return new FieldCodeInterpretation { NormalizedCode = "КНС", LayerName = "Канализация_КНС", NetworkType = "Канализация", Behavior = FieldFeatureBehavior.ClosedPolygonFeature, IsEngineeringNetwork = true };
            if (c.Contains("теплокамер") || c.Contains("камера тепл"))
                return new FieldCodeInterpretation { NormalizedCode = "ТЕПЛОКАМЕРА", LayerName = "Теплосеть_Камеры", NetworkType = "Теплоснабжение", Behavior = FieldFeatureBehavior.PointSymbol, IsEngineeringNetwork = true };
            if (c.Contains("грп") || c.Contains("газорегулятор"))
                return new FieldCodeInterpretation { NormalizedCode = "ГРП", LayerName = "Газоснабжение_ГРП", NetworkType = "Газоснабжение", Behavior = FieldFeatureBehavior.ClosedPolygonFeature, IsEngineeringNetwork = true };
            if (c.Contains("лив"))
                return new FieldCodeInterpretation { NormalizedCode = "КАН_ЛИВН", LayerName = "Коммуникации_Канализация_Ливневая", NetworkType = "Ливневая канализация", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("дренаж"))
                return new FieldCodeInterpretation { NormalizedCode = "ДРЕНАЖ_СЕТЬ", LayerName = "Коммуникации_Дренаж", NetworkType = "Дренаж", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("канализац") || c.Contains("хозбыт") || c.Contains("фекал") || HasToken("к"))
                return new FieldCodeInterpretation { NormalizedCode = "КАН_БЫТ", LayerName = "Коммуникации_Канализация_Бытовая", NetworkType = "Канализация бытовая", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("водопровод") || c.Contains("водоснабж") || HasToken("в"))
                return new FieldCodeInterpretation { NormalizedCode = "ВОД_СЕТЬ", LayerName = "Коммуникации_Водопровод", NetworkType = "Водоснабжение", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("теплосет") || c.Contains("теплотрас") || HasToken("т"))
                return new FieldCodeInterpretation { NormalizedCode = "ТЕПЛОСЕТЬ", LayerName = "Коммуникации_Теплосеть", NetworkType = "Теплоснабжение", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("газопровод") || HasToken("г"))
                return new FieldCodeInterpretation { NormalizedCode = "ГАЗОПРОВОД", LayerName = "Коммуникации_Газопровод", NetworkType = "Газоснабжение", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("воздуш") && c.Contains("связ"))
                return new FieldCodeInterpretation { NormalizedCode = "ВЛ_СВЯЗЬ", LayerName = "Коммуникации_Воздушная_Связь", NetworkType = "Связь", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (HasToken("вл") || c.Contains("лэп"))
                return new FieldCodeInterpretation { NormalizedCode = "ВЛ_СЕТЬ", LayerName = "Коммуникации_Воздушная_ЛЭП", NetworkType = "Электроснабжение", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("волс") || c.Contains("связ") || HasToken("сс"))
                return new FieldCodeInterpretation { NormalizedCode = "КАБЕЛЬ_СВЯЗЬ", LayerName = "Коммуникации_Кабель_Связь", NetworkType = "Связь", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("электрокаб") || c.Contains("силов") || c.Contains("кабел") || HasToken("э"))
                return new FieldCodeInterpretation { NormalizedCode = "КАБЕЛЬ_СИЛ", LayerName = "Коммуникации_Кабель_Силовой", NetworkType = "Электроснабжение", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };

            // 17. Совместимость с историческими сокращениями «КЛ», «ливн», «труб верх/низ».

            var klMatch = Regex.Match(c, @"(\d+)?\s*кл(?:$|[\s._-])");
            if (klMatch.Success)
            {
                string cnt = klMatch.Groups[1].Success ? klMatch.Groups[1].Value : "1";
                return new FieldCodeInterpretation
                {
                    NormalizedCode = "71100030",
                    LayerName = "Подземные_Кабель_КЛ",
                    NetworkType = "Кабельная линия",
                    Behavior = FieldFeatureBehavior.PolylineFeature,
                    IsEngineeringNetwork = true,
                    ExtractedSemantics = $"9={cnt}КЛ;КАБЕЛЕЙ={cnt}"
                };
            }
            if (c.Contains("лив"))
                return new FieldCodeInterpretation { NormalizedCode = "ЛИВН", LayerName = "Подземные_Ливневка", NetworkType = "Ливневая канализация", Behavior = FieldFeatureBehavior.PolylineFeature, IsEngineeringNetwork = true };
            if (c.Contains("труб"))
            {
                string mark = c.Contains("верх") ? "ОВТ" : (c.Contains("низ") ? "ОНТ" : "Труба");
                return new FieldCodeInterpretation
                {
                    NormalizedCode = "ТРУБА",
                    LayerName = "Подземные_Трубопроводы",
                    NetworkType = "Трубопровод",
                    Behavior = FieldFeatureBehavior.PolylineFeature,
                    IsEngineeringNetwork = true,
                    ExtractedSemantics = $"9={mark}"
                };
            }

            return new FieldCodeInterpretation { NormalizedCode = "ОТМ", LayerName = "Рельеф_Отметки", Behavior = FieldFeatureBehavior.ElevationOnlyPoint };
        }

        /// <summary>
        /// Контекстное уточнение кодов «подош» и «дно» строго в плане (2D радиус &lt;= 0.8 м, независимо от перепада высоты Z):
        /// если рядом колодец -> дно колодца (точка); если подпорная стенка -> подошва стенки; если ливнёвка -> лоток; если река -> дно водоёма.
        /// </summary>
        public static FieldCodeInterpretation RefineWithSpatialContext(
            FieldSurveyPoint pt,
            FieldCodeInterpretation baseInterp,
            IReadOnlyList<FieldSurveyPoint> allPoints,
            UnifiedProjectModel project)
        {
            if (baseInterp.NormalizedCode != "ПОДОШ") return baseInterp;

            const double planRadiusM = 0.8; // строго в плане 2D (высота Z может отличаться на 2-5 м)

            foreach (var other in allPoints)
            {
                if (other == pt) continue;

                double d2d = Math.Sqrt((other.X - pt.X) * (other.X - pt.X) + (other.Y - pt.Y) * (other.Y - pt.Y));
                if (d2d > planRadiusM) continue;

                string oc = (other.RawCode ?? "").ToLowerInvariant().Replace('ё', 'е');

                if (oc.Contains("люк") || oc.Contains("колод"))
                {
                    return new FieldCodeInterpretation
                    {
                        NormalizedCode = "ДНО_КОЛОДЦА",
                        LayerName = "Подземные_Колодцы",
                        NetworkType = "Канализация / Колодец",
                        Behavior = FieldFeatureBehavior.ElevationOnlyPoint,
                        IsEngineeringNetwork = true,
                        ExtractedSemantics = $"ЛОТОК_Z={pt.Z:F2}"
                    };
                }

                if ((oc.Contains("под") && oc.Contains("ст")) || oc.Contains("подпор"))
                {
                    return new FieldCodeInterpretation
                    {
                        NormalizedCode = "ПОД_СТ_НИЗ",
                        LayerName = "Сооружения_Подпорные_стенки",
                        NetworkType = "Подпорная стенка",
                        Behavior = FieldFeatureBehavior.PolylineFeature
                    };
                }

                if (oc.Contains("лив"))
                {
                    return new FieldCodeInterpretation
                    {
                        NormalizedCode = "ЛИВН_ДНО",
                        LayerName = "Подземные_Ливневка",
                        NetworkType = "Ливневая канализация",
                        Behavior = FieldFeatureBehavior.PolylineFeature,
                        IsEngineeringNetwork = true
                    };
                }
            }

            // «Дно» внутри контура реки / водоёма (гидрография)
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 3) continue;
                string l = (ent.LayerName ?? "").ToLowerInvariant();
                if (l.Contains("гидро") || l.Contains("рек") || l.Contains("вод") || l.Contains("озер"))
                {
                    double minD = ent.Points.Min(p => Math.Sqrt((p.X - pt.X) * (p.X - pt.X) + (p.Y - pt.Y) * (p.Y - pt.Y)));
                    if (minD <= 5.0)
                    {
                        return new FieldCodeInterpretation
                        {
                            NormalizedCode = "ДНО_ВОДОЕМА",
                            LayerName = "Гидрография_Отметки_Дна",
                            NetworkType = "Гидрография",
                            Behavior = FieldFeatureBehavior.ElevationOnlyPoint
                        };
                    }
                }
            }

            return baseInterp;
        }
    }
}
