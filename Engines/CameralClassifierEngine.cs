using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace ExpertNormCAD.Engines
{
    public enum CameralMapScale
    {
        Scale500,
        Scale1000,
        Scale2000,
        Scale50000,
        Common
    }

    public enum CameralLocalization
    {
        Point,
        Line,
        Polygon,
        Text
    }

    public sealed class CameralObjItem
    {
        public string Code { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Group { get; init; } = string.Empty;
        public string SubGroup { get; init; } = string.Empty;
        public CameralMapScale Scale { get; init; } = CameralMapScale.Common;
        public CameralLocalization Localization { get; init; } = CameralLocalization.Line;
        public string LayerName { get; init; } = string.Empty;

        // В проекте сетевое назначение хранится строкой (В1, К1, ТС, Г, КЭ, КС, ВЛ...)
        public string NetworkType { get; init; } = string.Empty;

        public bool IsEngineeringNetwork { get; init; }
        public SKColor Color { get; init; } = SKColors.White;
        public string[] CombinationCodes { get; init; } = Array.Empty<string>();
        public bool IsCombination => CombinationCodes.Length > 0;

        public string LocTag => Localization switch
        {
            CameralLocalization.Point => "T",
            CameralLocalization.Line => "L",
            CameralLocalization.Polygon => "P",
            CameralLocalization.Text => "U",
            _ => "L"
        };

        public string DisplayLabel => IsCombination
            ? $"[{Code}] {Title} (Комбинация)"
            : $"[{Code}] {Title} ({LocTag})";
    }

    public sealed class CameralObjGroupNode
    {
        public string Title { get; init; } = string.Empty;
        public List<CameralObjGroupNode> SubGroups { get; } = new();
        public List<CameralObjItem> Items { get; } = new();
        public bool IsExpanded { get; set; } = true;
    }

    public sealed class CameralEditorSettings
    {
        public bool AutoSnapCommonPoint { get; set; } = true;
        public bool ClipByOtherObjects { get; set; } = false;
        public bool ClipBySheetFrame { get; set; } = false;
        public bool PromptAttributesOnCreate { get; set; } = false;
        public bool RepeatLastAttributes { get; set; } = true;
        public bool AutoExpandCombinations { get; set; } = true;
        public bool ShowEnlargedNodes { get; set; } = true;
        public double CursorRadiusMeters { get; set; } = 3.5;
        public double TopologyToleranceMeters { get; set; } = 0.05;
        public string LastAttributeText { get; set; } = string.Empty;

        public Dictionary<string, Key> ToolHotkeys { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Select"] = Key.Escape,
            ["Polyline"] = Key.F2,
            ["Polygon"] = Key.F3,
            ["Rect90"] = Key.F4,
            ["PointSign"] = Key.F5,
            ["JoinGap"] = Key.J,
            ["DelInRadius"] = Key.X,
            ["DotInRadius"] = Key.C,
            ["CutHole"] = Key.H,
            ["SplitLine"] = Key.K,
            ["EditorSettings"] = Key.F8
        };

        public HashSet<string> EnabledToolbarCommands { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "Select", "Polyline", "Polygon", "Rect90", "PointSign",
            "JoinGap", "CutHole", "SplitPoly", "Recode", "DeleteObj",
            "DelInRadius", "DotInRadius", "CommonNode", "MoveSegment", "CleanLoops",
            "CliffEdge", "ContourBypassHydro", "ContourLabel", "CreatePoles", "CreateCulverts", "HatchSwamp",
            "RelationFilter", "CoverageCheck", "SheetGrid", "EditorSettings"
        };
    }

    public static partial class CameralClassifierEngine
    {
        public static CameralEditorSettings Settings { get; } = new();
        public static List<CameralObjItem> HotPalette { get; } = new();
        public static List<CameralObjItem> AllItems { get; } = BuildCatalog();

        public static void RegisterHotItem(CameralObjItem item)
        {
            if (item == null) return;
            HotPalette.RemoveAll(x => x.Code == item.Code && x.Scale == item.Scale);
            HotPalette.Insert(0, item);
            if (HotPalette.Count > 14)
                HotPalette.RemoveRange(14, HotPalette.Count - 14);
        }

        public static CameralObjItem ResolveByCode(string? code, CameralMapScale preferredScale = CameralMapScale.Common)
        {
            if (string.IsNullOrWhiteSpace(code))
                return AllItems[0];

            var exact = AllItems.FirstOrDefault(x =>
                x.Code.Equals(code, StringComparison.OrdinalIgnoreCase) && x.Scale == preferredScale);
            if (exact != null) return exact;

            return AllItems.FirstOrDefault(x => x.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
                   ?? AllItems[0];
        }

        public static List<CameralObjGroupNode> BuildTree(CameralMapScale scale, string? searchFilter = null)
        {
            string q = (searchFilter ?? string.Empty).Trim();
            var filtered = AllItems.Where(item =>
                (scale == CameralMapScale.Common || item.Scale == scale || item.Scale == CameralMapScale.Common) &&
                (string.IsNullOrEmpty(q)
                 || item.Code.Contains(q, StringComparison.OrdinalIgnoreCase)
                 || item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                 || item.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                 || item.SubGroup.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

            var roots = new List<CameralObjGroupNode>();
            foreach (var grp in filtered.GroupBy(x => x.Group))
            {
                var rootNode = new CameralObjGroupNode { Title = grp.Key };
                foreach (var sub in grp.GroupBy(x => x.SubGroup))
                {
                    if (string.IsNullOrWhiteSpace(sub.Key))
                    {
                        rootNode.Items.AddRange(sub);
                    }
                    else
                    {
                        var subNode = new CameralObjGroupNode { Title = sub.Key };
                        subNode.Items.AddRange(sub);
                        rootNode.SubGroups.Add(subNode);
                    }
                }
                roots.Add(rootNode);
            }
            return roots;
        }

        private static List<CameralObjItem> BuildCatalog()
        {
            var list = new List<CameralObjItem>();

            Add(list, "41100000", "Квартал жилой застройки", "Кварталы и застройка", "Кварталы", CameralMapScale.Common, CameralLocalization.Polygon, "Кварталы_Жилые", new SKColor(251, 191, 36));
            Add(list, "41200000", "Квартал дачный / садовый", "Кварталы и застройка", "Кварталы", CameralMapScale.Scale2000, CameralLocalization.Polygon, "Кварталы_Дачные", new SKColor(163, 230, 53));
            Add(list, "41300000", "Квартал нового строительства", "Кварталы и застройка", "Кварталы", CameralMapScale.Scale50000, CameralLocalization.Polygon, "Кварталы_Строящиеся", new SKColor(249, 115, 22));
            Add(list, "42100000", "Здание жилое капитальное", "Кварталы и застройка", "Здания и сооружения", CameralMapScale.Scale500, CameralLocalization.Polygon, "Здания_Жилые", new SKColor(244, 63, 94));
            Add(list, "42200000", "Здание нежилое / общественное", "Кварталы и застройка", "Здания и сооружения", CameralMapScale.Scale500, CameralLocalization.Polygon, "Здания_Нежилые", new SKColor(217, 70, 239));
            Add(list, "42300000", "Разновысотная часть / надстройка", "Кварталы и застройка", "Здания и сооружения", CameralMapScale.Scale1000, CameralLocalization.Polygon, "Здания_Надстройки", new SKColor(192, 132, 252));
            Add(list, "42400000", "Пунсон / адресная точка здания", "Кварталы и застройка", "Здания и сооружения", CameralMapScale.Scale50000, CameralLocalization.Point, "Здания_Пунсоны", new SKColor(253, 224, 71));
            Add(list, "42500000", "Ограждение капитальное / забор", "Кварталы и застройка", "Ограждения", CameralMapScale.Scale500, CameralLocalization.Line, "Ограждения", new SKColor(148, 163, 184));

            Add(list, "43100000", "Промышленная площадка (контур)", "Промышленные зоны", "Территории", CameralMapScale.Scale50000, CameralLocalization.Polygon, "Промзоны_Контур", new SKColor(168, 85, 247));
            Add(list, "43200000", "Складская / логистическая база", "Промышленные зоны", "Территории", CameralMapScale.Scale2000, CameralLocalization.Polygon, "Промзоны_Склады", new SKColor(139, 92, 246));
            Add(list, "43300000", "Автостоянка асфальтированная", "Промышленные зоны", "Инфраструктура", CameralMapScale.Scale500, CameralLocalization.Polygon, "Промзоны_Стоянки", new SKColor(100, 116, 139));
            Add(list, "43400000", "Электроподстанция (ПС / РП)", "Промышленные зоны", "Энергообъекты", CameralMapScale.Scale1000, CameralLocalization.Point, "Промзоны_Подстанции", new SKColor(239, 68, 68));
            Add(list, "43500000", "Спортивная площадка / стадион", "Промышленные зоны", "Социальные объекты", CameralMapScale.Scale1000, CameralLocalization.Polygon, "Спорт_Объекты", new SKColor(34, 197, 94));

            Add(list, "61111000", "Автомагистраль / федеральная трасса", "Дорожная сеть", "Автодороги", CameralMapScale.Scale50000, CameralLocalization.Line, "Дороги_Магистрали", new SKColor(239, 68, 68));
            Add(list, "61210000", "Шоссе / дорога с усов. покрытием", "Дорожная сеть", "Автодороги", CameralMapScale.Common, CameralLocalization.Line, "Дороги_Асфальт", new SKColor(249, 115, 22));
            Add(list, "61220000", "Грунтовая просёлочная дорога", "Дорожная сеть", "Автодороги", CameralMapScale.Common, CameralLocalization.Line, "Дороги_Грунтовые", new SKColor(217, 119, 6));
            Add(list, "61230000", "Полевая / лесная дорога, тропа", "Дорожная сеть", "Автодороги", CameralMapScale.Scale50000, CameralLocalization.Line, "Дороги_Лесные", new SKColor(180, 83, 9));
            Add(list, "БР", "Бортовой камень / поребрик", "Дорожная сеть", "Элементы дорог", CameralMapScale.Scale500, CameralLocalization.Line, "Дороги_Бордюры", new SKColor(226, 232, 240));
            Add(list, "61300000", "Покрытие проезжей части (контур)", "Дорожная сеть", "Элементы дорог", CameralMapScale.Scale500, CameralLocalization.Polygon, "Дороги_Покрытие", new SKColor(71, 85, 105));
            Add(list, "62100000", "Железная дорога (ось пути)", "Дорожная сеть", "Рельсовый транспорт", CameralMapScale.Scale2000, CameralLocalization.Line, "ЖД_Пути", new SKColor(248, 250, 252));
            Add(list, "62318000", "Мост / путепровод / труба на дороге", "Дорожная сеть", "Искусственные сооружения", CameralMapScale.Common, CameralLocalization.Point, "Дороги_МостыТрубы", new SKColor(56, 189, 248));

            AddNet(list, "В1", "Водопровод подземный (В)", "Сети: Подземные", "Водоснабжение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Водопровод", "В1", new SKColor(59, 130, 246));
            AddNet(list, "К1", "Канализация бытовая подземная (К1)", "Сети: Подземные", "Водоотведение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Канализация", "К1", new SKColor(168, 85, 247));
            AddNet(list, "К2", "Ливневая канализация / дренаж (К2)", "Сети: Подземные", "Водоотведение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Ливневка", "К2", new SKColor(6, 182, 212));
            AddNet(list, "ТС-П", "Тепловая сеть подземная (канал)", "Сети: Подземные", "Теплоснабжение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Теплосеть", "ТС", new SKColor(244, 63, 94));
            AddNet(list, "Г-П", "Газопровод подземный", "Сети: Подземные", "Газоснабжение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Газ", "Г", new SKColor(234, 179, 8));
            AddNet(list, "КЭ", "Кабель силовой подземный", "Сети: Подземные", "Электроснабжение", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_КабельЭл", "КЭ", new SKColor(239, 68, 68));
            AddNet(list, "КС", "Кабель связи / ВОЛС подземный", "Сети: Подземные", "Связь", CameralMapScale.Scale500, CameralLocalization.Line, "Сети_Подзем_Связь", "КС", new SKColor(34, 197, 94));
            AddNet(list, "КОЛ", "Колодец смотровой / камера подземная", "Сети: Подземные", "Узлы и колодцы", CameralMapScale.Scale500, CameralLocalization.Point, "Сети_Подзем_Колодцы", "К1", new SKColor(146, 64, 14));

            AddNet(list, "ВЛ", "Воздушная ЛЭП (ВЛ 0.4–110 кВ)", "Сети: Наземные", "Электроснабжение", CameralMapScale.Common, CameralLocalization.Line, "Сети_Назем_ЛЭП", "ВЛ", new SKColor(220, 38, 38));
            AddNet(list, "51470000", "Опора / столб ЛЭП и связи", "Сети: Наземные", "Электроснабжение", CameralMapScale.Common, CameralLocalization.Point, "Сети_Назем_Опоры", "ВЛ", new SKColor(251, 146, 60));
            AddNet(list, "ТС-Н", "Теплотрасса надземная на опорах", "Сети: Наземные", "Теплоснабжение", CameralMapScale.Scale1000, CameralLocalization.Line, "Сети_Назем_Теплотрасса", "ТС", new SKColor(251, 113, 133));
            AddNet(list, "Г-Н", "Газопровод надземный на опорах", "Сети: Наземные", "Газоснабжение", CameralMapScale.Scale1000, CameralLocalization.Line, "Сети_Назем_Газопровод", "Г", new SKColor(250, 204, 21));
            AddNet(list, "ТП", "Трансформаторная подстанция / ГРП", "Сети: Наземные", "Сооружения сетей", CameralMapScale.Scale500, CameralLocalization.Polygon, "Сети_Назем_ТП_ГРП", "КЭ", new SKColor(248, 113, 113));

            Add(list, "21100000", "Горизонталь утолщённая", "Рельеф", "Горизонтали", CameralMapScale.Common, CameralLocalization.Line, "Рельеф_ГоризонталиУтолщ", new SKColor(180, 83, 9));
            Add(list, "21200000", "Горизонталь основная", "Рельеф", "Горизонтали", CameralMapScale.Common, CameralLocalization.Line, "Рельеф_ГоризонталиОсн", new SKColor(217, 119, 6));
            Add(list, "22100000", "Бровка обрыва / откоса (с бергштрихом)", "Рельеф", "Обрывы и откосы", CameralMapScale.Scale500, CameralLocalization.Line, "Рельеф_Обрывы", new SKColor(146, 64, 14));
            Add(list, "23110000", "Бергштрих / указатель ската", "Рельеф", "Горизонтали", CameralMapScale.Common, CameralLocalization.Point, "Рельеф_Бергштрихи", new SKColor(245, 158, 11));
            Add(list, "31100000", "Река / водоём площадной", "Гидрография", "Водоёмы", CameralMapScale.Common, CameralLocalization.Polygon, "Гидро_Площадные", new SKColor(14, 165, 233));
            Add(list, "31410021", "Река / ручей линейный", "Гидрография", "Водотоки", CameralMapScale.Common, CameralLocalization.Line, "Гидро_Линейные", new SKColor(56, 189, 248));
            Add(list, "72310001", "Болото (контур со штриховкой)", "Гидрография", "Болота", CameralMapScale.Scale50000, CameralLocalization.Polygon, "Гидро_Болота", new SKColor(45, 212, 191));

            Add(list, "71111210", "Лесной массив / древесная растительность", "Растительность", "Контуры", CameralMapScale.Scale50000, CameralLocalization.Polygon, "Растительность_Лес", new SKColor(34, 197, 94));
            Add(list, "73000000", "Контур растительного покрова (точечный)", "Растительность", "Контуры", CameralMapScale.Common, CameralLocalization.Line, "Растительность_Граница", new SKColor(74, 222, 128));

            list.Add(new CameralObjItem
            {
                Code = "711+730",
                Title = "Лес + граница контура (автораскрытие)",
                Group = "Растительность",
                SubGroup = "Комбинации кодов",
                Scale = CameralMapScale.Common,
                Localization = CameralLocalization.Polygon,
                LayerName = "Растительность_Лес",
                Color = new SKColor(16, 185, 129),
                CombinationCodes = new[] { "71111210", "73000000" }
            });

            return list;
        }

        private static void Add(List<CameralObjItem> list, string code, string title, string group, string sub,
            CameralMapScale scale, CameralLocalization loc, string layer, SKColor color)
        {
            list.Add(new CameralObjItem
            {
                Code = code,
                Title = title,
                Group = group,
                SubGroup = sub,
                Scale = scale,
                Localization = loc,
                LayerName = layer,
                Color = color
            });
        }

        private static void AddNet(List<CameralObjItem> list, string code, string title, string group, string sub,
            CameralMapScale scale, CameralLocalization loc, string layer, string netType, SKColor color)
        {
            list.Add(new CameralObjItem
            {
                Code = code,
                Title = title,
                Group = group,
                SubGroup = sub,
                Scale = scale,
                Localization = loc,
                LayerName = layer,
                NetworkType = netType,
                IsEngineeringNetwork = true,
                Color = color
            });
        }
    }
}
