using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ExpertNormCAD.Engines
{

    public enum ObjGeometryKind
    {
        Point,
        Line,
        Polygon,
        Rect90
    }

    public sealed class ObjClassifierItem
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Section { get; set; } = "";
        public string SubGroup { get; set; } = "";
        public string ScaleTag { get; set; } = "Scale500";
        public ObjGeometryKind GeomKind { get; set; } = ObjGeometryKind.Line;
        public string HexColor { get; set; } = "#38BDF8";
        public string FillHex { get; set; } = "#2238BDF8";
        public double LineWidth { get; set; } = 1.6;
        public bool IsDashed { get; set; }
        public string LayerName { get; set; } = "Общий";
        public string DefaultSemantics { get; set; } = "";
        public string CatalogOrigin { get; set; } = "Внутренний идентификатор каталога ExpertNormCAD; нормативный номер не подтверждён";
        public string NormativeSymbolNumber { get; set; } = "";
        public string NormativeStatus { get; set; } = "Unverified";
        public string NormativeReference { get; set; } = "";
        public string NormativeScaleTag { get; set; } = "";
        public string DxfLayerName { get; set; } = "";
        public string MapInfoLayerName { get; set; } = "";
        public Dictionary<string, string> ExternalCodeMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int UsageCount { get; set; }

        public string DisplayLabel => $"{Code} · {Name}";
        public string GeomBadge => GeomKind switch
        {
            ObjGeometryKind.Point => "T",
            ObjGeometryKind.Polygon => "P",
            ObjGeometryKind.Rect90 => "90°",
            _ => "L"
        };
    }

    public sealed class CustomToolTabConfig
    {
        public string TabId { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "Мои инструменты";
        public List<string> ToolIds { get; set; } = new()
        {
            "Select", "NewObj", "CodeObj", "DotMove", "SegRedraw",
            "AddLineEnd", "ScissorsDiv", "JoinSegs", "DelVertex", "FlatSmooth"
        };
    }

    public sealed class CameralEditorSettingsV2
    {
        public bool FillPolygons { get; set; } = true;
        public bool FillTextBackground { get; set; } = true;
        public bool ThinLinesMode { get; set; } = false;
        public bool ShowAttributes { get; set; } = true;
        public bool ShowGrid { get; set; } = true;
        public bool UnderlineText { get; set; } = false;
        public bool DeclutterText { get; set; } = true;
        public bool MarkVertices { get; set; } = true;
        public double FontScaleFactor { get; set; } = 1.0;
        public string SelectMode { get; set; } = "Confirm";
        public string AngleFormat { get; set; } = "DMS";

        public bool ClipBySheetFrame { get; set; } = false;
        public bool CutByOtherObjects { get; set; } = false;
        public bool CommonPointSnap { get; set; } = true;
        public bool CommonPointPriority { get; set; } = true;
        public bool ScaleOnInsert { get; set; } = false;
        public bool ConfirmDelete { get; set; } = true;
        public string AssembleMode { get; set; } = "Import";
        public bool PointsOnlyToggle { get; set; } = false;
        public bool AutoAssemble { get; set; } = false;
        public double CaptureRadiusMeters { get; set; } = 3.5;
        public double RadiusExpandPercent { get; set; } = 25.0;
        public double MaxJoinEdgeMeters { get; set; } = 25.0;
        public double SnapToleranceMeters { get; set; } = 0.8;
        public bool RemoveSelfIntersections { get; set; } = true;
        public bool SmoothSharpTurns { get; set; } = false;
        public double SharpTurnAngleDeg { get; set; } = 25.0;
        public string PostCreateMacro { get; set; } = "";

        public double MoveStepMeters { get; set; } = 0.5;
        public bool MoveChildObjects { get; set; } = true;
        public int CoordinateDecimals { get; set; } = 2;
        public bool UseMillimeters { get; set; } = false;
        public bool ZFromAttribute { get; set; } = true;
        public bool ZFromStereo { get; set; } = false;
        public bool ZFromRelief { get; set; } = true;
        public bool ZFromBase { get; set; } = false;
        public string LengthAttrCode { get; set; } = "LEN";
        public string AreaAttrCode { get; set; } = "AREA";
        public bool AutoBackupEnabled { get; set; } = true;
        public int AutoBackupMinutes { get; set; } = 30;
        public string AutoBackupFolder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD", "AutoBackup");

        public string GeometryPrimitiveMode { get; set; } = "Rect2";
        public double TeethStepMeters { get; set; } = 2.0;
        public double TeethDepthMeters { get; set; } = 0.8;
        public bool ShowStepHints { get; set; } = true;

        // --- Настройки подсветки выборки ---
        public string SelectionHighlightHex { get; set; } = "#00E5FF";
        public string CurrentItemHighlightHex { get; set; } = "#FFEA00";
        public double SelectionHaloWidth { get; set; } = 3.6;
        public bool HighlightVerticesOnSelect { get; set; } = true;

        /// <summary>0 = По краю/линии/узлу, 1 = Внутри площади полигона, 2 = Комбинированный (по краю и внутри)</summary>
        public int ObjectPickMode { get; set; } = 2;

        public List<CustomToolTabConfig> CustomTabs { get; set; } = new()
        {
            new CustomToolTabConfig { Title = "Мои инструменты" }
        };

        public Dictionary<string, string> Hotkeys { get; set; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Select"] = "Esc",
            ["NewObj"] = "W",
            ["CodeObj"] = "C",
            ["TextObj"] = "Ctrl+T",
            ["ColorObj"] = "Ctrl+G",
            ["FindObj"] = "Ctrl+F",
            ["FindNext"] = "Ctrl+L",
            ["CopyToNextMap"] = "Ctrl+A",
            ["SignHeight"] = "Ctrl+H",
            ["DotMove"] = "E",
            ["SegRedraw"] = "R",
            ["AddLineEnd"] = "A",
            ["ScissorsDiv"] = "D",
            ["JoinSegs"] = "J",
            ["DelVertex"] = "X",
            ["FlatSmooth"] = "S",
            ["SwapMetric"] = "L",
            ["LockMetric"] = "Z",
            ["SnapVertex"] = "K",
            ["SnapEdgeProj"] = "P",
            ["SnapPerp"] = "N",
            ["SnapMid"] = "M",
            ["ToggleFill"] = "O",
            ["ToggleThinLine"] = "Shift+S",
            ["FontUp"] = "Alt+T",
            ["FontDown"] = "Shift+T",
            ["ObjInfo"] = "Alt+I",
            ["OptionsF8"] = "F8",
            ["Undo"] = "Ctrl+Z",
            ["Redo"] = "Ctrl+Y"
        };
    }

    public static class CameralClassifierEngineV2
    {
        private static readonly string ConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD");
        private static readonly string SettingsPath = Path.Combine(ConfigDir, "cameral_f8_settings.json");

        public static CameralEditorSettingsV2 Settings { get; private set; } = LoadSettings();

        private static readonly List<ObjClassifierItem> _catalog = BuildFullGostCatalog();

        private static readonly string MappingOverridesPath = Path.Combine(ConfigDir, "digital_map_mappings.json");

        private sealed class MappingOverrideRecord
        {
            public string Code { get; set; } = "";
            public string NormativeSymbolNumber { get; set; } = "";
            public string NormativeStatus { get; set; } = "Unverified";
            public string NormativeReference { get; set; } = "";
            public string NormativeScaleTag { get; set; } = "";
            public string DxfLayerName { get; set; } = "";
            public string MapInfoLayerName { get; set; } = "";
            public Dictionary<string, string> ExternalCodeMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        static CameralClassifierEngineV2() => LoadMappingOverrides();

        public static IReadOnlyList<ObjClassifierItem> Catalog => _catalog;

        public static CameralEditorSettingsV2 LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    var loaded = JsonSerializer.Deserialize<CameralEditorSettingsV2>(json);
                    if (loaded != null)
                    {
                        loaded.CustomTabs ??= new List<CustomToolTabConfig>();
                        loaded.Hotkeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        Settings = loaded;
                        return loaded;
                    }
                }
            }
            catch { }
            Settings = new CameralEditorSettingsV2();
            return Settings;
        }

        public static void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                var json = JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsPath, json);
            }
            catch { }
        }

        public static IEnumerable<ObjClassifierItem> QueryScale(string scaleTag, string? search = null)
        {
            bool isTopographic10k5k = scaleTag is "Scale10000" or "Scale5000" or "Scale50000";

            var q = _catalog.Where(x =>
                string.Equals(scaleTag, "Common", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.ScaleTag, scaleTag, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.ScaleTag, "Common", StringComparison.OrdinalIgnoreCase) ||
                (!isTopographic10k5k && x.ScaleTag == "Scale500"));

            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                q = q.Where(x =>
                    x.Code.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                    x.Name.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                    x.Section.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                    x.SubGroup.Contains(s, StringComparison.OrdinalIgnoreCase));
            }
            return q
                .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => string.Equals(x.ScaleTag, scaleTag, StringComparison.OrdinalIgnoreCase)).First());
        }

        public static ObjClassifierItem? FindByCode(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            return _catalog.FirstOrDefault(x => string.Equals(x.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Точное сопоставление внешнего кода по явно заданной системе кодирования; без эвристик.</summary>
        public static ObjClassifierItem? FindByExternalCode(string? externalCode, string? codeSystem)
        {
            if (string.IsNullOrWhiteSpace(externalCode) || string.IsNullOrWhiteSpace(codeSystem)) return null;
            var matches = _catalog.Where(item => item.ExternalCodeMappings.TryGetValue(codeSystem.Trim(), out var value) &&
                string.Equals(value, externalCode.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static void LoadMappingOverrides()
        {
            try
            {
                if (!File.Exists(MappingOverridesPath)) return;
                var records = JsonSerializer.Deserialize<List<MappingOverrideRecord>>(File.ReadAllText(MappingOverridesPath)) ?? new();
                foreach (var record in records)
                {
                    var item = FindByCode(record.Code);
                    if (item == null) continue;
                    item.NormativeSymbolNumber = record.NormativeSymbolNumber ?? "";
                    item.NormativeStatus = record.NormativeStatus ?? "Unverified";
                    item.NormativeReference = record.NormativeReference ?? "";
                    item.NormativeScaleTag = record.NormativeScaleTag ?? "";
                    item.DxfLayerName = record.DxfLayerName ?? "";
                    item.MapInfoLayerName = record.MapInfoLayerName ?? "";
                    item.ExternalCodeMappings = new Dictionary<string, string>(
                        record.ExternalCodeMappings ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
        }

        private static void SaveMappingOverrides()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                var records = _catalog.Where(item =>
                    !string.IsNullOrWhiteSpace(item.NormativeSymbolNumber) ||
                    !string.IsNullOrWhiteSpace(item.NormativeReference) ||
                    !string.IsNullOrWhiteSpace(item.DxfLayerName) ||
                    !string.IsNullOrWhiteSpace(item.MapInfoLayerName) ||
                    item.ExternalCodeMappings.Count > 0)
                    .Select(item => new MappingOverrideRecord
                    {
                        Code = item.Code,
                        NormativeSymbolNumber = item.NormativeSymbolNumber,
                        NormativeStatus = item.NormativeStatus,
                        NormativeReference = item.NormativeReference,
                        NormativeScaleTag = item.NormativeScaleTag,
                        DxfLayerName = item.DxfLayerName,
                        MapInfoLayerName = item.MapInfoLayerName,
                        ExternalCodeMappings = new Dictionary<string, string>(item.ExternalCodeMappings, StringComparer.OrdinalIgnoreCase)
                    }).ToList();
                File.WriteAllText(MappingOverridesPath, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        public static string SetNormativeMapping(string internalCode, string symbolNumber, string reference, string scaleTag, bool confirmedFromSource)
        {
            var item = FindByCode(internalCode);
            if (item == null) return $"Внутренний код не найден: {internalCode}";
            if (confirmedFromSource && (string.IsNullOrWhiteSpace(symbolNumber) ||
                string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(scaleTag)))
                return "Для подтверждения нужны номер знака, нормативный источник и масштаб.";
            item.NormativeSymbolNumber = (symbolNumber ?? "").Trim();
            item.NormativeReference = (reference ?? "").Trim();
            item.NormativeScaleTag = (scaleTag ?? "").Trim();
            item.NormativeStatus = confirmedFromSource ? "Verified" :
                (string.IsNullOrWhiteSpace(item.NormativeSymbolNumber) ? "Unverified" : "PendingVerification");
            SaveMappingOverrides();
            return confirmedFromSource
                ? $"Соответствие {item.Code} подтверждено и сохранено."
                : $"Черновое соответствие {item.Code} сохранено без статуса подтверждения.";
        }

        public static string SetExternalCodeMapping(string internalCode, string codeSystem, string externalCode)
        {
            var item = FindByCode(internalCode);
            if (item == null) return $"Внутренний код не найден: {internalCode}";
            if (string.IsNullOrWhiteSpace(codeSystem) || string.IsNullOrWhiteSpace(externalCode))
                return "Укажите систему кодирования и внешний код.";
            string system = codeSystem.Trim();
            string value = externalCode.Trim();
            var conflict = _catalog.FirstOrDefault(x => !ReferenceEquals(x, item) &&
                x.ExternalCodeMappings.TryGetValue(system, out var existing) &&
                string.Equals(existing, value, StringComparison.OrdinalIgnoreCase));
            if (conflict != null)
                return $"Конфликт: {system}/{value} уже назначен внутреннему коду {conflict.Code}.";
            item.ExternalCodeMappings[system] = value;
            SaveMappingOverrides();
            return $"Внешний код {system}/{value} связан с {item.Code}.";
        }

        public static string RemoveExternalCodeMapping(string internalCode, string codeSystem)
        {
            var item = FindByCode(internalCode);
            if (item == null) return $"Внутренний код не найден: {internalCode}";
            item.ExternalCodeMappings.Remove(codeSystem ?? "");
            SaveMappingOverrides();
            return $"Сопоставление системы {codeSystem} для {item.Code} удалено.";
        }

        public static string SetExportLayerNames(string internalCode, string dxfLayerName, string mapInfoLayerName)
        {
            var item = FindByCode(internalCode);
            if (item == null) return $"Внутренний код не найден: {internalCode}";
            item.DxfLayerName = (dxfLayerName ?? "").Trim();
            item.MapInfoLayerName = (mapInfoLayerName ?? "").Trim();
            SaveMappingOverrides();
            return $"Слои экспорта для {item.Code} сохранены.";
        }

        public static void MarkUsed(ObjClassifierItem? item)
        {
            if (item == null) return;
            item.UsageCount++;
        }

        public static IEnumerable<ObjClassifierItem> GetHotWorkset(string scaleTag, int maxCount = 18)
        {
            return QueryScale(scaleTag)
                .Where(x => x.UsageCount > 0)
                .OrderByDescending(x => x.UsageCount)
                .Take(maxCount);
        }

        public static double GetGostSymbolSizeMeters(string scaleTag, double paperMm)
        {
            double denom = scaleTag switch
            {
                "Scale1000" => 1000.0,
                "Scale2000" => 2000.0,
                "Scale50000" => 50000.0,
                _ => 500.0
            };
            return (paperMm / 1000.0) * denom;
        }

        public static string RebindHotkey(string toolId, string newGesture, bool forceOverride = true)
        {
            if (string.IsNullOrWhiteSpace(toolId)) return "";
            if (string.IsNullOrWhiteSpace(newGesture))
            {
                Settings.Hotkeys.Remove(toolId);
                SaveSettings();
                return "Клавиша очищена";
            }

            var conflict = Settings.Hotkeys.FirstOrDefault(kv =>
                !string.Equals(kv.Key, toolId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kv.Value, newGesture, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(conflict.Key))
            {
                if (!forceOverride)
                    return $"Конфликт: {newGesture} занята ({conflict.Key})";
                Settings.Hotkeys.Remove(conflict.Key);
            }

            Settings.Hotkeys[toolId] = newGesture;
            SaveSettings();
            return string.IsNullOrEmpty(conflict.Key)
                ? $"Назначено: {newGesture}"
                : $"Перенесено с [{conflict.Key}] → {newGesture}";
        }

        public static CustomToolTabConfig AddOrUpdateCustomTab(string? tabId, string title, IEnumerable<string> toolIds)
        {
            var existing = !string.IsNullOrWhiteSpace(tabId)
                ? Settings.CustomTabs.FirstOrDefault(t => t.TabId == tabId)
                : null;

            if (existing == null)
            {
                existing = new CustomToolTabConfig { Title = string.IsNullOrWhiteSpace(title) ? "Моя вкладка" : title.Trim() };
                Settings.CustomTabs.Add(existing);
            }
            else if (!string.IsNullOrWhiteSpace(title))
            {
                existing.Title = title.Trim();
            }

            existing.ToolIds = toolIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            SaveSettings();
            return existing;
        }

        /// <summary>Прямая загрузка родного классификатора (.obj / .csv) в текущий каталог.</summary>
        public static int ImportExternalObjClassifierFile(string filePath, string targetScaleTag)
        {
            if (!System.IO.File.Exists(filePath)) return 0;

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var lines = System.IO.File.ReadAllLines(filePath, System.Text.Encoding.GetEncoding(1251));
            int added = 0;
            string curSec = "4. Населённые пункты";
            string curSub = "Импортированные знаки";

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#") || line.StartsWith("//")) continue;

                var parts = line.Split(new[] { ';', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length >= 4 && parts[0].All(char.IsLetterOrDigit))
                {
                    string code = parts[0].Trim();
                    string name = parts[1].Trim();
                    if (parts.Length >= 3) curSec = parts[2].Trim();
                    if (parts.Length >= 4) curSub = parts[3].Trim();

                    var geom = name.Contains("квартал", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("застройк", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("област", StringComparison.OrdinalIgnoreCase)
                        ? ObjGeometryKind.Polygon
                        : (name.Contains("пункт", StringComparison.OrdinalIgnoreCase) ||
                           name.Contains("знак", StringComparison.OrdinalIgnoreCase) ? ObjGeometryKind.Point : ObjGeometryKind.Line);

                    if (!_catalog.Any(x => x.Code == code && x.ScaleTag == targetScaleTag))
                    {
                        _catalog.Add(new ObjClassifierItem
                        {
                            ScaleTag = targetScaleTag,
                            Section = curSec,
                            SubGroup = curSub,
                            Code = code,
                            Name = name,
                            GeomKind = geom,
                            LayerName = $"ГОСТ_{code}"
                        });
                        added++;
                    }
                }
            }
            return added;
        }

        private static List<ObjClassifierItem> BuildFullGostCatalog()
        {
            var list = new List<ObjClassifierItem>();

            void Add(string scale, string section, string sub, string code, string name,
                ObjGeometryKind geom, string color, string fill, double width, bool dashed, string acadLayer, string sem = "")
            {
                list.Add(new ObjClassifierItem
                {
                    ScaleTag = scale, Section = section, SubGroup = sub, Code = code, Name = name,
                    GeomKind = geom, HexColor = color, FillHex = fill, LineWidth = width,
                    IsDashed = dashed, LayerName = acadLayer, DefaultSemantics = sem
                });
            }

            void AddLocal(string scale, string section, string sub, string code, string name,
                ObjGeometryKind geom, string color, string fill, double width, bool dashed, string acadLayer)
            {
                Add(scale, section, sub, code, name, geom, color, fill, width, dashed, acadLayer);
                list[^1].CatalogOrigin = "Внутреннее расширение ExpertNormCAD; не официальный номер условного знака";
            }

            // 1. Опорные пункты
            Add("Common", "1. Опорные пункты", "Пункты ГГС и ОГС", "11100010", "Пункт ГГС (триангуляция / полигонометрия)", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.8, false, "Геодезия_Пункты_ГГС", "9=;401=");
            Add("Common", "1. Опорные пункты", "Пункты ГГС и ОГС", "11100020", "Пункт астрономический / ориентирный", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.8, false, "Геодезия_Пункты_ГГС", "9=;401=");
            Add("Common", "1. Опорные пункты", "Реперы и высотная основа", "11200010", "Репер грунтовый / пункт нивелирования", ObjGeometryKind.Point, "#F97316", "#44F97316", 1.6, false, "Геодезия_Реперы", "9=;401=");
            Add("Scale500", "1. Опорные пункты", "Реперы и высотная основа", "11200020", "Репер стенной / марка на здании", ObjGeometryKind.Point, "#F97316", "#44F97316", 1.6, false, "Геодезия_Реперы_Стенные", "9=;401=");
            Add("Common", "1. Опорные пункты", "Съёмочное обоснование", "11200030", "Точка съёмочного обоснования / временный знак", ObjGeometryKind.Point, "#FBBF24", "#44FBBF24", 1.4, false, "Геодезия_Съемочные", "9=;401=");
            Add("Common", "1. Опорные пункты", "Съёмочное обоснование", "11300010", "Пересечение координатной сетки (крест)", ObjGeometryKind.Point, "#94A3B8", "#2294A3B8", 1.0, false, "Сетка_Кресты");

            // 2. Рельеф
            Add("Scale500", "2. Рельеф", "Отметки высот", "21100010", "Отметка высоты земли (пикет)", ObjGeometryKind.Point, "#E2E8F0", "#33E2E8F0", 1.2, false, "Рельеф_Пикеты", "401=");
            Add("Common", "2. Рельеф", "Горизонтали", "31100010", "Горизонталь утолщённая (5-я)", ObjGeometryKind.Line, "#B45309", "#00000000", 2.3, false, "Рельеф_Горизонтали_Утолщ", "401=");
            Add("Common", "2. Рельеф", "Горизонтали", "31100020", "Горизонталь основная", ObjGeometryKind.Line, "#F59E0B", "#00000000", 1.3, false, "Рельеф_Горизонтали_Осн", "401=");
            Add("Common", "2. Рельеф", "Горизонтали", "31100030", "Горизонталь половинная", ObjGeometryKind.Line, "#FBBF24", "#00000000", 1.1, true, "Рельеф_Горизонтали_Пол", "401=");
            Add("Common", "2. Рельеф", "Горизонтали", "31100040", "Горизонталь вспомогательная", ObjGeometryKind.Line, "#FCD34D", "#00000000", 0.9, true, "Рельеф_Горизонтали_Вспом", "401=");
            Add("Common", "2. Рельеф", "Откосы, обрывы и стенки", "31200010", "Бровка откоса неукреплённого (с бергштрихами)", ObjGeometryKind.Line, "#D97706", "#00000000", 1.8, false, "Рельеф_Откосы_Бровка");
            Add("Common", "2. Рельеф", "Откосы, обрывы и стенки", "31200020", "Бровка откоса укреплённого", ObjGeometryKind.Line, "#EA580C", "#00000000", 1.8, false, "Рельеф_Откосы_Укрепл");
            Add("Common", "2. Рельеф", "Откосы, обрывы и стенки", "31200030", "Подошва откоса / подножие склона", ObjGeometryKind.Line, "#92400E", "#00000000", 1.1, true, "Рельеф_Откосы_Подошва");
            Add("Common", "2. Рельеф", "Откосы, обрывы и стенки", "31200040", "Обрыв / скалистый обрыв", ObjGeometryKind.Line, "#DC2626", "#00000000", 2.0, false, "Рельеф_Обрывы");
            Add("Common", "2. Рельеф", "Откосы, обрывы и стенки", "31200050", "Подпорная стенка (каменная / ж-б / габионная)", ObjGeometryKind.Line, "#F97316", "#00000000", 2.2, false, "Сооружения_ПодпорныеСтенки", "1=ЖБ;401=");
            Add("Common", "2. Рельеф", "Овраги и микроформы", "31200060", "Овраг / промоина / рытвина (контур)", ObjGeometryKind.Polygon, "#DC2626", "#22DC2626", 1.4, true, "Рельеф_Овраги");
            Add("Scale500", "2. Рельеф", "Овраги и микроформы", "31200070", "Яма / карстовая воронка / шурф", ObjGeometryKind.Point, "#D97706", "#33D97706", 1.4, false, "Рельеф_Ямы");

            // 3. Гидрография
            Add("Common", "3. Гидрография", "Площадные водные объекты", "51100010", "Река широкая (в двух берегах, площадная)", ObjGeometryKind.Polygon, "#0284C7", "#440284C7", 1.7, false, "Гидрография_Реки_Площ", "9=;401=");
            Add("Common", "3. Гидрография", "Площадные водные объекты", "51100020", "Озеро / пруд / водохранилище (акватория)", ObjGeometryKind.Polygon, "#0369A1", "#440369A1", 1.7, false, "Гидрография_Озера", "9=;401=");
            Add("Common", "3. Гидрография", "Площадные водные объекты", "51100030", "Канал широкий / акватория порта / затон", ObjGeometryKind.Polygon, "#0EA5E9", "#330EA5E9", 1.6, false, "Гидрография_Каналы_Площ", "9=");
            Add("Common", "3. Гидрография", "Площадные водные объекты", "51100050", "Отмель / осушка / пляж", ObjGeometryKind.Polygon, "#7DD3FC", "#227DD3FC", 1.2, true, "Гидрография_Отмели");
            Add("Common", "3. Гидрография", "Линейные водотоки и берега", "51200010", "Река узкая / ручей постоянный (линейный)", ObjGeometryKind.Line, "#0284C7", "#00000000", 1.8, false, "Гидрография_Ручьи", "9=");
            Add("Common", "3. Гидрография", "Линейные водотоки и берега", "51200020", "Ручей пересыхающий / временный водоток", ObjGeometryKind.Line, "#38BDF8", "#00000000", 1.4, true, "Гидрография_Пересых");
            Add("Common", "3. Гидрография", "Линейные водотоки и берега", "51200030", "Канава водоотводная / кювет / арык / дренаж", ObjGeometryKind.Line, "#06B6D4", "#00000000", 1.4, false, "Гидрография_Канавы");
            Add("Common", "3. Гидрография", "Линейные водотоки и берега", "51200040", "Береговая линия постоянная / непостоянная", ObjGeometryKind.Line, "#0EA5E9", "#00000000", 1.5, false, "Гидрография_Берега");
            Add("Common", "3. Гидрография", "Гидротехника и источники", "51300010", "Набережная / берегоукрепление / причал / пирс", ObjGeometryKind.Line, "#6366F1", "#00000000", 2.0, false, "Гидрография_Причалы");
            Add("Common", "3. Гидрография", "Гидротехника и источники", "51300020", "Дамба / плотина / вал земляной / шлюз", ObjGeometryKind.Line, "#8B5CF6", "#00000000", 2.2, false, "Гидрография_Плотины");
            Add("Scale500", "3. Гидрография", "Гидротехника и источники", "51400010", "Источник / родник / ключ / урез воды", ObjGeometryKind.Point, "#0284C7", "#440284C7", 1.6, false, "Гидрография_Источники", "9=;401=");

            // 4. Населённые пункты
            Add("Common", "4. Населённые пункты", "Города, посёлки, ПГТ", "40100010", "Граница города / посёлка городского типа (ПГТ)", ObjGeometryKind.Polygon, "#F97316", "#18F97316", 2.0, true, "НП_Границы_Городов", "9=");
            Add("Common", "4. Населённые пункты", "Города, посёлки, ПГТ", "40100020", "Посёлок сельского типа / дачный / прочие посёлки", ObjGeometryKind.Polygon, "#FB923C", "#18FB923C", 1.6, true, "НП_Поселки", "9=");
            // Внутренняя структура населённого пункта (кварталы по этажности и плотности застройки ГОСТ)
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200010", "Кварталы населённых пунктов (общий контур)", ObjGeometryKind.Polygon, "#F97316", "#22F97316", 1.6, false, "НП_Кварталы", "9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200020", "Жилая городская застройка многоэтажная (8 и более этажей) плотная", ObjGeometryKind.Polygon, "#EA580C", "#33EA580C", 1.7, false, "НП_Застройка_Многоэтажная_Плотная", "2=8+;9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200030", "Жилая городская застройка 3–7 этажей плотная", ObjGeometryKind.Polygon, "#F97316", "#2EF97316", 1.6, false, "НП_Застройка_3_7_Плотная", "2=3-7;9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200040", "Жилая городская застройка 3–7 этажей неплотная", ObjGeometryKind.Polygon, "#FB923C", "#24FB923C", 1.6, false, "НП_Застройка_3_7_Неплотная", "2=3-7;9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200050", "Жилая застройка малоэтажная (1–2 этажа) регулярная", ObjGeometryKind.Polygon, "#FDBA74", "#22FDBA74", 1.5, false, "НП_Застройка_1_2_Регулярная", "2=1-2;9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200060", "Нерегулярная / бессистемная застройка населённых пунктов", ObjGeometryKind.Polygon, "#FBBF24", "#22FBBF24", 1.5, true, "НП_Застройка_Нерегулярная", "9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200070", "Усадебная / сельская / дачная застройка с участками", ObjGeometryKind.Polygon, "#FCD34D", "#20FCD34D", 1.4, true, "НП_Застройка_Усадебная", "9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200080", "Кварталы промышленной / коммунально-складской застройки", ObjGeometryKind.Polygon, "#A855F7", "#25A855F7", 1.6, false, "НП_Застройка_Промзона", "9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200090", "Кварталы строящейся / реконструируемой застройки", ObjGeometryKind.Polygon, "#94A3B8", "#2294A3B8", 1.5, true, "НП_Застройка_Строящаяся", "9=");
            Add("Common", "4. Населённые пункты", "Внутренняя структура НП", "40200100", "Кварталы разрушенной застройки / пустыри в НП", ObjGeometryKind.Polygon, "#64748B", "#2264748B", 1.4, true, "НП_Застройка_Разрушенная", "9=");
            Add("Common", "4. Населённые пункты", "Части кварталов", "40300010", "Часть квартала / дворовая территория / микрорайон", ObjGeometryKind.Polygon, "#FDBA74", "#18FDBA74", 1.3, true, "НП_ЧастиКварталов");
            Add("Common", "4. Населённые пункты", "Части кварталов", "40300020", "Сторона улицы / ребро квартала (красная линия)", ObjGeometryKind.Line, "#F97316", "#00000000", 1.6, false, "НП_СтороныУлиц_Ребра");
            Add("Scale500", "4. Населённые пункты", "Отдельные строения", "41100010", "Здание жилое каменное / ж-б (ОЖ)", ObjGeometryKind.Polygon, "#F97316", "#33F97316", 1.8, false, "Строения_Жилые_Кам", "2=;1=КЖ;9=");
            Add("Scale500", "4. Населённые пункты", "Отдельные строения", "41100020", "Здание жилое деревянное (ДЖ)", ObjGeometryKind.Polygon, "#FB923C", "#33FB923C", 1.6, false, "Строения_Жилые_Дер", "2=;1=Д;9=");
            Add("Scale500", "4. Населённые пункты", "Отдельные строения", "41200010", "Здание нежилое каменное / ж-б (КН)", ObjGeometryKind.Polygon, "#A855F7", "#33A855F7", 1.8, false, "Строения_Нежилые_Кам", "2=;1=КН;9=");
            Add("Scale500", "4. Населённые пункты", "Отдельные строения", "41200020", "Здание нежилое металлическое / ангар / гаражи", ObjGeometryKind.Polygon, "#C084FC", "#33C084FC", 1.6, false, "Строения_Нежилые_Мет", "2=;1=МН");
            Add("Scale500", "4. Населённые пункты", "Отдельные строения", "41300010", "Крыльцо / ступени / терраса / навес / арка", ObjGeometryKind.Polygon, "#FDBA74", "#22FDBA74", 1.2, false, "Строения_Пристройки");
            Add("Common", "4. Населённые пункты", "Улицы и проезды", "42100010", "Улица магистральная / важнейшая магистраль (область с подписью)", ObjGeometryKind.Polygon, "#EF4444", "#25EF4444", 2.0, false, "Улицы_ВажнейшиеМагистрали", "9=;1=Асфальт");
            Add("Common", "4. Населённые пункты", "Улицы и проезды", "42100020", "Улица городская / жилая (область с подписью)", ObjGeometryKind.Polygon, "#F97316", "#22F97316", 1.7, false, "Улицы_Городские", "9=;1=Асфальт");
            Add("Common", "4. Населённые пункты", "Улицы и проезды", "42100030", "Проезд / переулок / улица (линейная ось)", ObjGeometryKind.Line, "#F59E0B", "#00000000", 1.7, false, "Улицы_Проезды_Линейные", "9=");
            Add("Scale500", "4. Населённые пункты", "Покрытия, тротуары, переходы", "42200010", "Покрытие дороги / проезжей части / площади (асфальт / бетон)", ObjGeometryKind.Polygon, "#64748B", "#3364748B", 1.5, false, "НП_ПокрытияДорог", "1=Асфальт");
            Add("Scale500", "4. Населённые пункты", "Покрытия, тротуары, переходы", "42200020", "Тротуар / пешеходная дорожка / отмостка (покрытие)", ObjGeometryKind.Polygon, "#94A3B8", "#2894A3B8", 1.3, false, "НП_Тротуары_Пешеходные");
            Add("Scale500", "4. Населённые пункты", "Покрытия, тротуары, переходы", "42200030", "Вырез / дырка / люк / газон в асфальтовом покрытии", ObjGeometryKind.Polygon, "#22C55E", "#3322C55E", 1.3, true, "НП_ВырезыВПокрытии");
            Add("Scale500", "4. Населённые пункты", "Покрытия, тротуары, переходы", "42200040", "Подземный / надземный пешеходный переход", ObjGeometryKind.Polygon, "#C084FC", "#33C084FC", 1.6, true, "НП_ПодземныеПереходы", "9=");

            // 5. Промышленность, социокультурные объекты и инженерные коммуникации
            Add("Common", "5. Промышленность и соцобъекты", "Промпредприятия и складские зоны", "93100010", "Площадка промышленная / складская / автостоянка", ObjGeometryKind.Polygon, "#F59E0B", "#22F59E0B", 1.6, false, "Промзоны_Площадки", "9=");
            Add("Scale500", "5. Промышленность и соцобъекты", "Промпредприятия и складские зоны", "93100020", "Резервуар / цистерна / бак / силосная башня", ObjGeometryKind.Polygon, "#FB923C", "#33FB923C", 1.6, false, "Промзоны_Резервуары");
            Add("Scale500", "5. Промышленность и соцобъекты", "Промпредприятия и складские зоны", "93100030", "Кран башенный / козловой / эстакада / конвейер", ObjGeometryKind.Line, "#F97316", "#00000000", 1.7, false, "Промзоны_Краны");
            Add("Common", "5. Промышленность и соцобъекты", "Социокультурные и спецобъекты", "93200010", "Вышка связи / мачта / метеостанция / памятник", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.7, false, "Спецобъекты", "9=");
            Add("Common", "5. Промышленность и соцобъекты", "Социокультурные и спецобъекты", "93200020", "Спортплощадка / стадион / кладбище / парк культуры", ObjGeometryKind.Polygon, "#818CF8", "#22818CF8", 1.4, true, "Общественные_Объекты", "9=");
            Add("Common", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "71100010", "Водопровод подземный (В)", ObjGeometryKind.Line, "#3B82F6", "#00000000", 1.8, true, "Коммуникации_Водопровод_Сущ", "2=;1=;401=");
            Add("Common", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "71100020", "Канализация бытовая (К)", ObjGeometryKind.Line, "#92400E", "#00000000", 1.8, true, "Коммуникации_Канализация_Сущ", "2=;1=;401=");
            AddLocal("Common", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ЛИВН_СЕТЬ_СУЩ", "Канализация ливневая / дренаж (существующая сеть)", ObjGeometryKind.Line, "#06B6D4", "#00000000", 1.8, true, "Коммуникации_Ливневка_Сущ");
            Add("Common", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "71100040", "Теплосеть подземная (Т)", ObjGeometryKind.Line, "#EF4444", "#00000000", 2.0, true, "Коммуникации_Теплосеть_Сущ", "2=;3=");
            Add("Common", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "71100050", "Газопровод подземный (Г)", ObjGeometryKind.Line, "#EAB308", "#00000000", 1.8, true, "Коммуникации_Газопровод_Сущ", "3=;2=;1=");
            Add("Common", "5. Промышленность и соцобъекты", "Кабели и воздушные сети", "71200010", "Кабель силовой подземный (КЛ / Э)", ObjGeometryKind.Line, "#DC2626", "#00000000", 1.6, true, "Коммуникации_Кабель_Эл_Сущ", "3=");
            Add("Common", "5. Промышленность и соцобъекты", "Кабели и воздушные сети", "71200020", "Кабель связи / ВОЛС подземный (СС)", ObjGeometryKind.Line, "#10B981", "#00000000", 1.5, true, "Коммуникации_Связь_Сущ");
            Add("Common", "5. Промышленность и соцобъекты", "Кабели и воздушные сети", "71300010", "Воздушная ЛЭП (ВЛ) / линия связи (ЛС)", ObjGeometryKind.Line, "#F43F5E", "#00000000", 1.7, false, "Коммуникации_ВЛ_Сущ", "3=");
            Add("Common", "5. Промышленность и соцобъекты", "Сооружения на сетях", "71400010", "Колодец смотровой подземных сетей", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.6, false, "Коммуникации_Колодцы", "3=;401=");
            Add("Common", "5. Промышленность и соцобъекты", "Сооружения на сетях", "71400020", "Опора ЛЭП / связи (дер. / ж-б / мет.)", ObjGeometryKind.Point, "#F43F5E", "#44F43F5E", 1.6, false, "Коммуникации_Опоры", "1=;15=");
            Add("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "71400040", "ТП / КТП / ГРП / ШРП / насосная станция", ObjGeometryKind.Polygon, "#EF4444", "#33EF4444", 1.7, false, "Коммуникации_Подстанции", "9=");

            // 6. Дорожная сеть
            Add("Common", "6. Дорожная сеть", "Железные дороги ширококолейные", "81110010", "Ж/Д ширококолейная 1-путная действующая", ObjGeometryKind.Line, "#F8FAFC", "#00000000", 2.0, false, "Транспорт_ЖД_Широкая_1П");
            Add("Common", "6. Дорожная сеть", "Железные дороги ширококолейные", "81110020", "Ж/Д ширококолейная 2-путная и многопутная", ObjGeometryKind.Line, "#F8FAFC", "#00000000", 2.6, false, "Транспорт_ЖД_Широкая_2П");
            Add("Common", "6. Дорожная сеть", "Железные дороги узкоколейные и трамвай", "81110030", "Ж/Д узкоколейная / подъездная / трамвай", ObjGeometryKind.Line, "#38BDF8", "#00000000", 1.6, false, "Транспорт_ЖД_Узкая");
            Add("Scale500", "6. Дорожная сеть", "Сооружения при железных дорогах", "81120010", "Стрелочный перевод / упор / светофор ЖД / переезд", ObjGeometryKind.Point, "#FBBF24", "#44FBBF24", 1.6, false, "Транспорт_ЖД_СЦБ");
            Add("Common", "6. Дорожная сеть", "Автомобильные дороги с покрытием", "81220010", "Автомагистраль / шоссе (асфальтобетон / бетон)", ObjGeometryKind.Line, "#EF4444", "#00000000", 2.3, false, "Дороги_Шоссе", "9=;1=Асфальт");
            Add("Common", "6. Дорожная сеть", "Автомобильные дороги с покрытием", "81200020", "Дорога с покрытием (щебень / гравий / брусчатка)", ObjGeometryKind.Line, "#94A3B8", "#00000000", 1.8, false, "Дороги_Гравийные", "1=Щебень");
            Add("Common", "6. Дорожная сеть", "Грунтовые и полевые дороги", "81200030", "Дорога грунтовая просёлочная / полевая / лесная / тропа", ObjGeometryKind.Line, "#A16207", "#00000000", 1.5, true, "Дороги_Грунтовые");
            Add("Scale500", "6. Дорожная сеть", "Сооружения при участках дорог", "81200050", "Бортовой камень / отбойник / обочина / лоток", ObjGeometryKind.Line, "#E2E8F0", "#00000000", 1.4, false, "Дороги_Бордюры");
            Add("Scale500", "6. Дорожная сеть", "Придорожные сооружения", "81240010", "АЗС / остановка ОТ / дорожный знак / светофор", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.5, false, "Дороги_Придорожные", "9=");
            Add("Common", "6. Дорожная сеть", "Мосты и путепроводы", "81300010", "Мост / путепровод / эстакада / тоннель", ObjGeometryKind.Polygon, "#F43F5E", "#33F43F5E", 2.0, false, "Транспорт_Мосты", "1=;9=");
            Add("Common", "6. Дорожная сеть", "Мосты и путепроводы", "81300020", "Мост малый / труба водопропускная / брод / паром", ObjGeometryKind.Line, "#FB7185", "#00000000", 1.8, false, "Транспорт_Трубы_Мосты");
            Add("Common", "6. Дорожная сеть", "Характеристики дорожных сетей", "81250010", "Подпись характеристики дороги (ширина / покрытие)", ObjGeometryKind.Point, "#FDE047", "#00000000", 1.0, false, "Дороги_Характеристики", "9=;1=;2=");

            // Дополнительные объекты масштаба 1:500. Коды здесь семантические (ExpertNormCAD),
            // а не вымышленные номера знаков ГОСТ/топографического альбома.
            AddLocal("Scale500", "4. Населённые пункты", "Улицы и проезды", "ДОР_ОСЬ", "Ось улицы / дворового проезда", ObjGeometryKind.Line, "#F59E0B", "#00000000", 1.6, true, "Улицы_Оси");
            AddLocal("Scale500", "4. Населённые пункты", "Пешеходная инфраструктура", "ТР", "Тротуар / пешеходная полоса (контур)", ObjGeometryKind.Polygon, "#CBD5E1", "#33CBD5E1", 1.3, false, "НП_Тротуары");
            AddLocal("Scale500", "4. Населённые пункты", "Пешеходная инфраструктура", "ПЕШ_ДОР", "Пешеходная дорожка", ObjGeometryKind.Line, "#A5B4FC", "#00000000", 1.4, true, "НП_ПешеходныеДорожки");
            AddLocal("Scale500", "4. Населённые пункты", "Пешеходная инфраструктура", "ОТМОСТКА", "Отмостка здания (контур покрытия)", ObjGeometryKind.Polygon, "#94A3B8", "#2294A3B8", 1.2, false, "НП_Отмостки");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "БР", "Бортовой камень / бордюр", ObjGeometryKind.Line, "#E2E8F0", "#00000000", 1.8, false, "Дороги_Бордюры");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "ВАЛ_АСФ", "Асфальтовый валик / лежачий полицейский", ObjGeometryKind.Line, "#F59E0B", "#00000000", 1.8, false, "Дороги_Водоотводные_Валики");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные ограждения и устройства", "МЕТ_ОТБ", "Металлический дорожный отбойник", ObjGeometryKind.Line, "#CBD5E1", "#00000000", 1.8, false, "Дороги_Отбойники_Металлические");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные ограждения и устройства", "ПЛАСТ_ОТБ", "Пластиковый дорожный отбойник", ObjGeometryKind.Line, "#F97316", "#00000000", 1.8, false, "Дороги_Отбойники_Пластиковые");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные ограждения и устройства", "БЕТ_БЛОК", "Бетонный блок / разделительное ограждение", ObjGeometryKind.Line, "#94A3B8", "#00000000", 2.0, false, "Дороги_Бетонные_Блоки");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "ПОЛУСФЕР", "Дорожная ограничительная полусфера", ObjGeometryKind.Point, "#FBBF24", "#44FBBF24", 1.5, false, "Дороги_Полусферы");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "ФОНАРЬ", "Опора наружного освещения / фонарь", ObjGeometryKind.Point, "#FDE68A", "#44FDE68A", 1.5, false, "Освещение_Фонари");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "ДОР_ПЧ", "Проезжая часть (площадной контур)", ObjGeometryKind.Polygon, "#64748B", "#3364748B", 1.5, false, "Дороги_ПроезжаяЧасть");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "РАЗД_ПОЛОСА", "Разделительная полоса", ObjGeometryKind.Polygon, "#84CC16", "#2284CC16", 1.2, false, "Дороги_РазделительнаяПолоса");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "ОБОЧ", "Обочина / обрез дороги", ObjGeometryKind.Line, "#D6B98C", "#00000000", 1.3, true, "Дороги_Обочины");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "КЮВЕТ", "Придорожная канава / кювет", ObjGeometryKind.Line, "#06B6D4", "#00000000", 1.5, false, "Дороги_Кюветы");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "СМЕНА_ПОКР", "Граница смены материала покрытия", ObjGeometryKind.Line, "#FDE047", "#00000000", 1.2, true, "Дороги_СменаПокрытия");
            AddLocal("Scale500", "6. Дорожная сеть", "Поперечный профиль и элементы дороги", "ЛОТОК", "Водоотводный лоток вдоль дороги", ObjGeometryKind.Line, "#22D3EE", "#00000000", 1.4, false, "Дороги_ВодоотводныеЛотки");
            AddLocal("Scale500", "6. Дорожная сеть", "Пешеходная инфраструктура", "ПЕШ_ПЕРЕХ", "Пешеходный переход (контур)", ObjGeometryKind.Polygon, "#F8FAFC", "#33F8FAFC", 1.3, true, "Дороги_ПешеходныеПереходы");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "СТОЯНКА", "Площадка стоянки / парковки", ObjGeometryKind.Polygon, "#94A3B8", "#2294A3B8", 1.4, false, "Дороги_Стоянки");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "ДОР_ЗНАК", "Дорожный знак (точечный объект)", ObjGeometryKind.Point, "#FBBF24", "#44FBBF24", 1.5, false, "Дороги_ДорожныеЗнаки");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "СВЕТОФОР", "Светофор", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.5, false, "Дороги_Светофоры");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные устройства", "ОСТАН", "Остановка общественного транспорта", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.5, false, "Дороги_Остановки");

            AddLocal("Scale500", "2. Рельеф", "Откосы и бровки", "31200010", "Бровка / линия откоса", ObjGeometryKind.Line, "#D97706", "#00000000", 1.6, false, "Рельеф_Откосы");
            AddLocal("Scale500", "7. Растительный покров и грунты", "Озеленение и благоустройство", "91200010", "Клумба / цветник", ObjGeometryKind.Polygon, "#4ADE80", "#334ADE80", 1.4, false, "Благоустройство_Клумбы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Электроснабжение и связь", "71400020", "Опора электроснабжения", ObjGeometryKind.Point, "#FDE047", "#44FDE047", 1.5, false, "ЛЭП_Опоры");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные кабельные сети", "71100030", "Кабельная линия / КЛ", ObjGeometryKind.Line, "#A78BFA", "#00000000", 1.5, false, "Подземные_Кабель_КЛ");

            // Дополнение инженерных сетей 1:500: самостоятельные семантические объекты,
            // внутри прежней папки «5. Промышленность и соцобъекты».
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ВОД_СЕТЬ", "Водопроводная сеть (трасса)", ObjGeometryKind.Line, "#3B82F6", "#00000000", 1.7, true, "Коммуникации_Водопровод");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "КАН_БЫТ", "Канализация бытовая / хозяйственно-фекальная", ObjGeometryKind.Line, "#A16207", "#00000000", 1.7, true, "Коммуникации_Канализация_Бытовая");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "КАН_ЛИВН", "Канализация ливневая", ObjGeometryKind.Line, "#06B6D4", "#00000000", 1.7, true, "Коммуникации_Канализация_Ливневая");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ДРЕНАЖ_СЕТЬ", "Дренажная сеть", ObjGeometryKind.Line, "#22D3EE", "#00000000", 1.5, true, "Коммуникации_Дренаж");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ТЕПЛОСЕТЬ", "Тепловая сеть (подающий / обратный трубопровод)", ObjGeometryKind.Line, "#EF4444", "#00000000", 1.8, true, "Коммуникации_Теплосеть");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ГАЗОПРОВОД", "Газопровод", ObjGeometryKind.Line, "#EAB308", "#00000000", 1.7, true, "Коммуникации_Газопровод");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные кабельные сети", "КАБЕЛЬ_СИЛ", "Кабель силовой / электроснабжение", ObjGeometryKind.Line, "#DC2626", "#00000000", 1.6, true, "Коммуникации_Кабель_Силовой");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные кабельные сети", "КАБЕЛЬ_СВЯЗЬ", "Кабель связи / ВОЛС", ObjGeometryKind.Line, "#10B981", "#00000000", 1.5, true, "Коммуникации_Кабель_Связь");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Кабели и воздушные сети", "ВЛ_СЕТЬ", "Воздушная линия электроснабжения", ObjGeometryKind.Line, "#F43F5E", "#00000000", 1.7, false, "Коммуникации_Воздушная_ЛЭП");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Кабели и воздушные сети", "ВЛ_СВЯЗЬ", "Воздушная линия связи", ObjGeometryKind.Line, "#10B981", "#00000000", 1.5, true, "Коммуникации_Воздушная_Связь");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ГИДРАНТ", "Пожарный гидрант", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.6, false, "Водоснабжение_Гидранты");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "АРМАТУРА_ВОД", "Задвижка / вентиль водопроводной сети", ObjGeometryKind.Point, "#3B82F6", "#443B82F6", 1.5, false, "Водоснабжение_Арматура");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ВОДОМЕР", "Водомерный узел / водомер", ObjGeometryKind.Point, "#60A5FA", "#4460A5FA", 1.5, false, "Водоснабжение_Водомеры");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "КОЛОДЕЦ_КАН", "Канализационный смотровой колодец", ObjGeometryKind.Point, "#A16207", "#44A16207", 1.6, false, "Канализация_Колодцы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "КНС", "Канализационная насосная станция", ObjGeometryKind.Polygon, "#A16207", "#33A16207", 1.6, false, "Канализация_КНС");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ТЕПЛОКАМЕРА", "Тепловая камера", ObjGeometryKind.Point, "#EF4444", "#44EF4444", 1.6, false, "Теплосеть_Камеры");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ГРП", "Газорегуляторный пункт / шкаф", ObjGeometryKind.Polygon, "#EAB308", "#33EAB308", 1.6, false, "Газоснабжение_ГРП");
            // Городская улично-дорожная сеть: типы улиц и проездов разведены по существующим подразделам.
            AddLocal("Scale500", "4. Населённые пункты", "Улицы и проезды", "УЛ_МАГ_ОСЬ", "Ось магистральной улицы", ObjGeometryKind.Line, "#EF4444", "#00000000", 1.8, false, "Улицы_Магистральные_Оси");
            AddLocal("Scale500", "4. Населённые пункты", "Улицы и проезды", "УЛ_МЕСТ_ОСЬ", "Ось городской улицы местного значения", ObjGeometryKind.Line, "#F97316", "#00000000", 1.6, false, "Улицы_Местные_Оси");
            AddLocal("Scale500", "4. Населённые пункты", "Улицы и проезды", "ПРОЕЗД_ДВОР", "Внутриквартальный / дворовый проезд", ObjGeometryKind.Line, "#F59E0B", "#00000000", 1.4, true, "Улицы_Дворовые_Проезды");
            AddLocal("Scale500", "4. Населённые пункты", "Части кварталов", "ДВОР_ТЕР", "Дворовая территория / внутриквартальное пространство", ObjGeometryKind.Polygon, "#FDBA74", "#18FDBA74", 1.3, true, "НП_ДворовыеТерритории");
            AddLocal("Scale500", "4. Населённые пункты", "Улицы и проезды", "ПЛОЩАДЬ_УЛ", "Уличная площадь / разворотная площадка", ObjGeometryKind.Polygon, "#94A3B8", "#2294A3B8", 1.4, false, "Улицы_Площади_Развороты");
            // Коды полевой съёмки, ранее распознававшиеся, но не имевшие отдельной карточки в легенде.
            // Это семантические карточки ExpertNormCAD; они не являются официальными номерами знаков.
            AddLocal("Scale500", "2. Рельеф", "Отметки и съёмочные точки", "ОТМ", "Отметка высоты / высотный пикет", ObjGeometryKind.Point, "#FBBF24", "#44FBBF24", 1.4, false, "Рельеф_Отметки");
            AddLocal("Scale500", "1. Опорные пункты", "Опорные точки привязки", "УГОЛ_GCP", "Опорная точка привязки ортофотоплана", ObjGeometryKind.Point, "#F97316", "#44F97316", 1.6, false, "Геодезия_Опорные_Точки");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "КР_КОЛ", "Край / контур колодца", ObjGeometryKind.Polygon, "#38BDF8", "#2238BDF8", 1.5, false, "Подземные_Колодцы_Контур");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ЛЮК", "Люк / смотровой колодец", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.5, false, "Подземные_Колодцы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Опоры и упоры", "НОГА", "Упор / подкос опоры", ObjGeometryKind.Line, "#F97316", "#00000000", 1.5, false, "ЛЭП_Упоры_Опор");
            AddLocal("Scale500", "8. Границы и ограждения", "Опоры и упоры", "КАМ_УПОР", "Каменный упор ограждения", ObjGeometryKind.Line, "#A78BFA", "#00000000", 1.5, false, "Границы_Упоры_Заборов");
            AddLocal("Scale500", "2. Рельеф", "Откосы, подошвы и промоины", "ПОДОШ", "Подошва откоса / стенки", ObjGeometryKind.Line, "#D97706", "#00000000", 1.6, false, "Рельеф_Подошвы_Откосов");
            AddLocal("Scale500", "2. Рельеф", "Откосы, подошвы и промоины", "ПРОМОИН", "Промоина / размыв", ObjGeometryKind.Line, "#B45309", "#00000000", 1.5, true, "Рельеф_Промоины");
            AddLocal("Scale500", "7. Растительный покров и грунты", "Грунты и скалы", "61200020", "Скала / каменистый выход", ObjGeometryKind.Polygon, "#A3A3A3", "#33A3A3A3", 1.4, true, "Грунты_Скалы");
            AddLocal("Scale500", "6. Дорожная сеть", "Автомобильные дороги с покрытием", "ДОР_МАГ", "Асфальтовое покрытие (контур)", ObjGeometryKind.Polygon, "#64748B", "#3364748B", 1.5, false, "Дороги_Асфальт_Покрытие");
            AddLocal("Scale500", "6. Дорожная сеть", "Грунтовые и полевые дороги", "ДОР_ГР", "Щебёночное / гравийное покрытие (контур)", ObjGeometryKind.Polygon, "#A16207", "#33A16207", 1.4, false, "Дороги_Щебень_Покрытие");
            AddLocal("Scale500", "4. Населённые пункты", "Покрытия, тротуары, переходы", "ПЛИТА", "Бетонная площадка / плиточное покрытие", ObjGeometryKind.Polygon, "#94A3B8", "#3394A3B8", 1.4, false, "Дороги_Бетонные_площадки");
            AddLocal("Scale500", "8. Границы и ограждения", "Ограждения", "ВОРОТА", "Ворота / калитка", ObjGeometryKind.Line, "#E879F9", "#00000000", 1.6, false, "Границы_Ворота");
            AddLocal("Scale500", "8. Границы и ограждения", "Ограждения", "ЗАБ", "Забор / ограждение", ObjGeometryKind.Line, "#C084FC", "#00000000", 1.5, false, "Границы_Ограждения");
            AddLocal("Scale500", "6. Дорожная сеть", "Дорожные ограждения и устройства", "ШАГ", "Шлагбаум", ObjGeometryKind.Line, "#FBBF24", "#00000000", 1.5, false, "Дороги_Шлагбаумы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Социокультурные и спецобъекты", "СТЕНД", "Информационный стенд", ObjGeometryKind.Line, "#60A5FA", "#00000000", 1.5, false, "Благоустройство_Стенды");
            AddLocal("Scale500", "4. Населённые пункты", "Пешеходная инфраструктура", "ЛЕСТН", "Лестница / крыльцо", ObjGeometryKind.Line, "#CBD5E1", "#00000000", 1.5, false, "Сооружения_Лестницы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения и подпорные стенки", "ПОД_СТ", "Подпорная стенка", ObjGeometryKind.Line, "#A78BFA", "#00000000", 1.8, false, "Сооружения_Подпорные_стенки");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения и подпорные стенки", "КИРП_КЛАД", "Кирпичная кладка / стенка", ObjGeometryKind.Line, "#B45309", "#00000000", 1.6, false, "Сооружения_Кирпичная_кладка");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ТП", "Трансформаторная подстанция (контур)", ObjGeometryKind.Polygon, "#EF4444", "#33EF4444", 1.6, false, "Энергетика_ТП");
            AddLocal("Scale500", "4. Населённые пункты", "Отдельные строения", "ГАРАЖ", "Гараж (контур)", ObjGeometryKind.Polygon, "#FB923C", "#33FB923C", 1.5, false, "Здания_Гаражи");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Промпредприятия и складские зоны", "ПАВИЛЬОН", "Павильон / контейнер (самостоятельный контур)", ObjGeometryKind.Polygon, "#F97316", "#33F97316", 1.5, false, "Сооружения_Павильоны_Контейнеры");
            AddLocal("Scale500", "4. Населённые пункты", "Отдельные строения", "ДОМ", "Здание / дом (контур)", ObjGeometryKind.Polygon, "#FB923C", "#33FB923C", 1.6, false, "Здания_Отдельные");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "МОЛНИЕОТВОД", "Молниеотвод", ObjGeometryKind.Point, "#FDE047", "#44FDE047", 1.5, false, "Энергетика_Молниеотводы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Водоснабжение", "НАСОС", "Насос / насосное оборудование", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.5, false, "Водоснабжение_Насосы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Водоснабжение", "КОЛОНКА", "Водопроводная колонка", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.5, false, "Водоснабжение_Колонки");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ЛИВН", "Ливневая канализация / трасса", ObjGeometryKind.Line, "#06B6D4", "#00000000", 1.6, false, "Подземные_Ливневка");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ТРУБА", "Подземный трубопровод (трасса)", ObjGeometryKind.Line, "#0EA5E9", "#00000000", 1.6, false, "Подземные_Трубопроводы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения на сетях", "ДНО_КОЛОДЦА", "Отметка дна колодца / лотка", ObjGeometryKind.Point, "#22D3EE", "#4422D3EE", 1.4, false, "Подземные_Колодцы");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Сооружения и подпорные стенки", "ПОД_СТ_НИЗ", "Нижняя линия / отметка подпорной стенки", ObjGeometryKind.Line, "#A78BFA", "#00000000", 1.4, true, "Сооружения_Подпорные_стенки");
            AddLocal("Scale500", "5. Промышленность и соцобъекты", "Подземные трубопроводы", "ЛИВН_ДНО", "Дно / отметка ливневого лотка", ObjGeometryKind.Line, "#22D3EE", "#00000000", 1.4, true, "Подземные_Ливневка");
            AddLocal("Scale500", "3. Гидрография", "Отметки дна", "ДНО_ВОДОЕМА", "Отметка дна водоёма", ObjGeometryKind.Point, "#38BDF8", "#4438BDF8", 1.4, false, "Гидрография_Отметки_Дна");

            // 7. Растительный покров и грунты
            Add("Common", "7. Растительный покров и грунты", "Леса и кустарники", "91100010", "Лес хвойный / лиственный / смешанный (контур)", ObjGeometryKind.Polygon, "#22C55E", "#2222C55E", 1.4, true, "Растительность_Лес", "1=");
            Add("Common", "7. Растительный покров и грунты", "Леса и кустарники", "91100020", "Редколесье / поросль / кустарник сплошной (контур)", ObjGeometryKind.Polygon, "#4ADE80", "#224ADE80", 1.3, true, "Растительность_Кустарник");
            Add("Scale500", "7. Растительный покров и грунты", "Леса и кустарники", "91100040", "Дерево отдельно стоящее / куст", ObjGeometryKind.Point, "#16A34A", "#4416A34A", 1.5, false, "Растительность_Деревья", "1=");
            Add("Common", "7. Растительный покров и грунты", "Луга, пашни и сады", "91200010", "Газон / цветник / сквер / луг (контур)", ObjGeometryKind.Polygon, "#86EFAC", "#2286EFAC", 1.2, true, "Растительность_Газоны");
            Add("Common", "7. Растительный покров и грунты", "Луга, пашни и сады", "91200020", "Пашня / огород / сад фруктовый (контур)", ObjGeometryKind.Polygon, "#A3E635", "#22A3E635", 1.3, true, "Растительность_Угодья");
            Add("Common", "7. Растительный покров и грунты", "Болота и солончаки", "61100010", "Болото непроходимое / труднопроходимое (контур)", ObjGeometryKind.Polygon, "#0D9488", "#330D9488", 1.5, true, "Болота_Непроходимые", "3=Непроходимое");
            Add("Common", "7. Растительный покров и грунты", "Болота и солончаки", "61100020", "Болото проходимое / солончак (контур)", ObjGeometryKind.Polygon, "#14B8A6", "#2214B8A6", 1.4, true, "Болота_Проходимые", "3=Проходимое");
            Add("Common", "7. Растительный покров и грунты", "Грунты и скалы", "61200010", "Пески / галечник / каменистая россыпь / скалы (контур)", ObjGeometryKind.Polygon, "#EAB308", "#22EAB308", 1.3, true, "Грунты_Пески_Скалы");

            // 8. Границы и ограждения
            Add("Common", "8. Границы и ограждения", "Ограждения", "92100010", "Ограждение каменное / кирпичное / ж-б плиты", ObjGeometryKind.Line, "#A855F7", "#00000000", 1.8, false, "Ограждения_Капитальные", "1=ЖБ;401=");
            Add("Common", "8. Границы и ограждения", "Ограждения", "92100020", "Ограждение металлическое / сетка / деревянный забор", ObjGeometryKind.Line, "#C084FC", "#00000000", 1.4, false, "Ограждения_Заборы", "1=Мет");
            Add("Scale500", "8. Границы и ограждения", "Ограждения", "92100030", "Ворота / калитка / шлагбаум", ObjGeometryKind.Point, "#E879F9", "#44E879F9", 1.5, false, "Ограждения_Ворота");
            Add("Common", "8. Границы и ограждения", "Границы", "92200010", "Граница административная / земельного участка / ЗОУИТ", ObjGeometryKind.Line, "#EC4899", "#00000000", 1.8, true, "Границы_Земельные", "9=");

            // 9. Подписи
            Add("Common", "9. Подписи", "Подписи по ГОСТ", "99100010", "Подпись пояснительная / название / характеристика / высота", ObjGeometryKind.Point, "#F8FAFC", "#00000000", 1.0, false, "Подписи_ГОСТ", "9=;401=");

            // 10. Объекты (Специальные и технологические)
            Add("Common", "10. Объекты", "Технологические и специальные", "00000010", "Рамка планшета / технологический контур / объект", ObjGeometryKind.Polygon, "#38BDF8", "#1138BDF8", 1.4, true, "Технологические_Объекты", "9=");

            return list;
        }
    }
}
