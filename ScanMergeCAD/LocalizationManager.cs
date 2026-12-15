using SkiaSharp;
using System.Collections.Generic;
using System.Windows.Controls;

namespace FrankenPlan
{
    public static class LocalizationManager
    {
        private static readonly Dictionary<string, Dictionary<string, string>> Dict = new()
        {
            ["ru"] = new()
            {
                ["WindowTitle"] = "ScanMerge CAD v1.0 — Сборщик планов и CAD-раскладчик | Соколов Антон",
                ["TabStitch"] = "🧩 Сшивка сканов и PDF",
                ["TabCad"] = "📐 CAD-раскладчик (DWG / DXF) + ГОСТ",
                ["BtnLoadFiles"] = "📂 Добавить PDF / картинки...",
                ["BtnScanSheet"] = "📠 Скан (WIA)",
                ["BtnStitch"] = "🧩 СШИТЬ ПЛАН",
                ["BtnSplitPlan"] = "✂️ Разбить на листы",
                ["BtnSave"] = "💾 Сохранить весь план...",
                ["BtnExportSingleSheet"] = "📤 Вынести лист",
                ["BtnClear"] = "Очистить",
                ["BtnLoadCad"] = "📂 Открыть DWG или DXF...",
                ["ChkCadLandscape"] = "Альбомная ориентация (горизонтально)",
                ["ChkCadAutoLabels"] = "🏷 Авторазнос подписей и выноски",
                ["ChkCadFullPlan"] = "📐 Накрыть 100% чертежа (без обрезки по красной границе)",
                ["BtnLoadSatellite"] = "🛰 Подгрузить космос под чертёж",
                ["BtnCadPan"] = "✋ Лапка",
                ["BtnMaskRect"] = "▭ Квадрат",
                ["BtnMaskFreehand"] = "✏️ Контур",
                ["BtnMaskClear"] = "🧹 Сброс зон",
                ["BtnMoveSheetTile"] = "✥ Двигать лист",
                ["BtnAddSheetTile"] = "➕ Лист",
                ["BtnDelSheetTile"] = "🗑 Лист",
                ["BtnExportCadPdf"] = "📄 Экспортировать альбом (PDF / DWG / DXF)",
                ["BtnAuditCadData"] = "Аудит данных (высоты и сети)",
                ["BtnAddQuestionMode"] = "❓ Поставить вопрос (?1, ?2...)",
                ["StatusReady"] = "ScanMerge CAD v1.0 готов к работе. Разработка: Соколов Антон /Горыныч/",
                 ["ChkCadTaxation"] = "🌲 Таксация: сжать кусты (101-105) и разнести",
 ["BtnLoadTaxation"] = "📊 Ведомость таксации (.xlsx / .csv)...",
 ["AskMiniKeyMapTitle"] = "Схема совмещения на листах",
 ["AskMiniKeyMapBody"] = "В альбоме {0} листов — на маленькой схеме совмещения внутри каждого листа номера могут быть мелкими.\n\nВыводить мини-схему совмещения листов на каждый лист?\n(Общий обзорный лист расположения листов в начале альбома сохранится в любом случае).",
 ["AskCheckNewGridTitle"] = "Проверьте новую раскладку листов",
 ["AskCheckNewGridBody"] = "Плотные участки переведены в крупный масштаб 1:{0} и переложены на новые листы (всего листов: {1}).\n\nОсмотрите новую раскладку на схеме: при необходимости удалите лишние крайние листы или подвиньте их.\nКогда всё будет готово, снова нажмите «Экспортировать альбом» для сохранения файла.",
                // PDF и штамп ГОСТ
                ["DefaultObjectName"] = "Инженерно-топографический план",
                ["DefaultNotes"] = "1. Масштабный план составлен по материалам инженерно-геодезических изысканий ООО \"Интеркарто\".\n2. Система координат МСК-25 (г. Владивосток), система высот Балтийская.\n3. Проверка положения подземных коммуникаций производилась по архивным данным эксплуатирующих организаций по принадлежности.",
                ["PdfOverviewSuffix"] = "Схема расположения листов",
                ["PdfQuestionsPrefix"] = "Вопросы по чертежу:",
                ["PdfSheetQuestionsPrefix"] = "Вопросы:",
                ["PdfSheetWord"] = "Лист",
                ["PdfNorth"] = "С",
                ["PdfSouth"] = "Ю",
                ["PdfMatchLine"] = "Линия совмещения с Листом",
                ["PdfKeyMapTitle"] = "Схема совмещения листов",
                ["PdfLegendTitle"] = "Условные обозначения:",
                ["PdfLegPower"] = "линия ЛЭП",
                ["PdfLegComm"] = "связь",
                ["PdfLegHeat"] = "Теплоснабжение",
                ["PdfLegStorm"] = "Ливневая канализация",
                ["PdfLegSewer"] = "водоотведение",
                ["PdfLegWater"] = "водоснабжение",
                ["PdfNotesTitle"] = "Примечания:",
                ["PdfFormatWord"] = "Формат",
                ["PdfSideInvOrig"] = "Инв. № подл.",
                ["PdfSideSignDate"] = "Подп. и дата",
                ["PdfSideInvRepl"] = "Взам. инв. №",
                ["PdfColChg"] = "Изм.",
                ["PdfColQty"] = "Колуч.",
                ["PdfColSheet"] = "Лист",
                ["PdfColDoc"] = "№док.",
                ["PdfColSign"] = "Подпись",
                ["PdfColDate"] = "Дата",
                ["PdfRoleDirector"] = "Руководитель",
                ["PdfRoleApprover"] = "Утвердил",
                ["PdfRoleAuthor"] = "Разработал",
                ["PdfRoleGip"] = "ГИП",
                ["PdfRoleChecker"] = "Н.контроль",
                ["PdfScaleWord"] = "Масштаб",
                ["PdfStageWord"] = "Стадия",
                ["PdfSheetsWord"] = "Листов"
            },
            ["be"] = new()
            {
                ["WindowTitle"] = "ScanMerge CAD v1.0 — Зборшчык планаў і CAD-раскладчык | Сакалоў Антон",
                ["TabStitch"] = "🧩 Сшыўка сканаў і PDF",
                ["TabCad"] = "📐 CAD-раскладчык (DWG / DXF) + ДАСТ",
                ["BtnLoadFiles"] = "📂 Дадаць PDF / выявы...",
                ["BtnScanSheet"] = "📠 Скан (WIA)",
                ["BtnStitch"] = "🧩 СШЫЦЬ ПЛАН",
                ["BtnSplitPlan"] = "✂️ Разбіць на аркушы",
                ["BtnSave"] = "💾 Захаваць увесь план...",
                ["BtnExportSingleSheet"] = "📤 Вынесці аркуш",
                ["BtnClear"] = "Ачысціць",
                ["BtnLoadCad"] = "📂 Адкрыць DWG або DXF...",
                ["ChkCadLandscape"] = "Альбомная арыентацыя (гарызантальна)",
                ["ChkCadAutoLabels"] = "🏷 Аўтаразнос подпісаў і вынаскі",
                ["ChkCadFullPlan"] = "📐 Накрыць 100% чарцяжа (без абрэзкі па чырвонай мяжы)",
                ["BtnLoadSatellite"] = "🛰 Падгрузіць космаздымак пад чарцёж",
                ["BtnCadPan"] = "✋ Лапка",
                ["BtnMaskRect"] = "▭ Квадрат",
                ["BtnMaskFreehand"] = "✏️ Контур",
                ["BtnMaskClear"] = "🧹 Скід зон",
                ["BtnMoveSheetTile"] = "✥ Рухаць аркуш",
                ["BtnAddSheetTile"] = "➕ Аркуш",
                ["BtnDelSheetTile"] = "🗑 Аркуш",
                ["BtnExportCadPdf"] = "📄 Экспартаваць альбом (PDF / DWG / DXF)",
                ["BtnAuditCadData"] = "Аўдыт даных (вышыні і сеткі)",
                ["BtnAddQuestionMode"] = "❓ Паставіць пытанне (?1, ?2...)",
                ["StatusReady"] = "ScanMerge CAD v1.0 гатовы да працы. Распрацоўка: Сакалоў Антон",
                ["ChkCadTaxation"] = "🌲 Таксацыя: сціснуць кусты (101-105) і разнесці",
                ["BtnLoadTaxation"] = "📊 Ведамасць таксацыі (.xlsx / .csv)...",
                ["AskMiniKeyMapTitle"] = "Схема сумяшчэння на аркушах",
                ["AskMiniKeyMapBody"] = "У альбоме {0} аркушаў — на маленькай схеме сумяшчэння ўнутры кожнага аркуша нумары могуць быць дробнымі.\n\nВыводзіць міні-схему сумяшчэння аркушаў на кожны аркуш?\n(Агульны аглядны аркуш размяшчэння аркушаў у пачатку альбома захаваецца ў любым выпадку).",
                ["AskCheckNewGridTitle"] = "Праверце новую раскладку аркушаў",
                ["AskCheckNewGridBody"] = "Шчыльныя ўчасткі пераведзены ў буйны маштаб 1:{0} і перакладзены на новыя аркушы (усяго аркушаў: {1}).\n\nАгледзьце новую раскладку на схеме: пры неабходнасці выдаліце лішнія крайнія аркушы або падсуньце іх.\nКалі ўсё будзе гатова, зноў націсніце «Экспартаваць альбом» для захавання файла.",

                // PDF и штамп ДАСТ
                ["DefaultObjectName"] = "Інжынерна-тапаграфічны план",
                ["DefaultNotes"] = "1. Маштабны план складзены па матэрыялах інжынерна-геадэзічных пошукаў ТАА \"Інтэркарта\".\n2. Сістэма каардынат МСК-25 (г. Уладзівасток), сістэма вышынь Балтыйская.\n3. Праверка становішча падземных камунікацый праводзілася па архіўных даных эксплуатуючых арганізацый па прыналежнасці.",
                ["PdfOverviewSuffix"] = "Схема размяшчэння аркушаў",
                ["PdfQuestionsPrefix"] = "Пытанні па чарцяжы:",
                ["PdfSheetQuestionsPrefix"] = "Пытанні:",
                ["PdfSheetWord"] = "Аркуш",
                ["PdfNorth"] = "Пн",
                ["PdfSouth"] = "Пд",
                ["PdfMatchLine"] = "Лінія сумяшчэння з Аркушам",
                ["PdfKeyMapTitle"] = "Схема сумяшчэння аркушаў",
                ["PdfLegendTitle"] = "Умоўныя абазначэнні:",
                ["PdfLegPower"] = "лінія ЛЭП",
                ["PdfLegComm"] = "сувязь",
                ["PdfLegHeat"] = "Цеплазабеспячэнне",
                ["PdfLegStorm"] = "Ліўневая каналізацыя",
                ["PdfLegSewer"] = "водаадвядзенне",
                ["PdfLegWater"] = "водазабеспячэнне",
                ["PdfNotesTitle"] = "Заўвагі:",
                ["PdfFormatWord"] = "Фармат",
                ["PdfSideInvOrig"] = "Інв. № арыг.",
                ["PdfSideSignDate"] = "Подп. і дата",
                ["PdfSideInvRepl"] = "Узам. інв. №",
                ["PdfColChg"] = "Зм.",
                ["PdfColQty"] = "Кольк.",
                ["PdfColSheet"] = "Аркуш",
                ["PdfColDoc"] = "№дак.",
                ["PdfColSign"] = "Подпіс",
                ["PdfColDate"] = "Дата",
                ["PdfRoleDirector"] = "Кіраўнік",
                ["PdfRoleApprover"] = "Зацвердзіў",
                ["PdfRoleAuthor"] = "Распрацаваў",
                ["PdfRoleGip"] = "ГІП",
                ["PdfRoleChecker"] = "Н.кантроль",
                ["PdfScaleWord"] = "Маштаб",
                ["PdfStageWord"] = "Стадыя",
                ["PdfSheetsWord"] = "Аркушаў"
            },
            ["en"] = new()
            {
                ["WindowTitle"] = "ScanMerge CAD v1.0 — Plan Stitcher & GOST Sheet Layout | Anton Sokolov",
                ["TabStitch"] = "🧩 Scan & PDF Stitching",
                ["TabCad"] = "📐 CAD Sheet Layout (DWG / DXF) + GOST",
                ["BtnLoadFiles"] = "📂 Add PDF / Images...",
                ["BtnScanSheet"] = "📠 Scan (WIA)",
                ["BtnStitch"] = "🧩 STITCH PLAN",
                ["BtnSplitPlan"] = "✂️ Split into Sheets",
                ["BtnSave"] = "💾 Save Full Plan...",
                ["BtnExportSingleSheet"] = "📤 Export Sheet",
                ["BtnClear"] = "Clear",
                ["BtnLoadCad"] = "📂 Open DWG or DXF...",
                ["ChkCadLandscape"] = "Landscape Orientation (Horizontal)",
                ["ChkCadAutoLabels"] = "🏷 Auto-Deconflict Labels & Leaders",
                ["ChkCadFullPlan"] = "📐 Cover 100% of Drawing (Ignore Red Boundary)",
                ["BtnLoadSatellite"] = "🛰 Load Satellite Underlay",
                ["BtnCadPan"] = "✋ Pan",
                ["BtnMaskRect"] = "▭ Box",
                ["BtnMaskFreehand"] = "✏️ Lasso",
                ["BtnMaskClear"] = "🧹 Clear Zones",
                ["BtnMoveSheetTile"] = "✥ Move Sheet",
                ["BtnAddSheetTile"] = "➕ Sheet",
                ["BtnDelSheetTile"] = "🗑 Sheet",
                ["BtnExportCadPdf"] = "📄 Export Album (PDF / DWG / DXF)",
                ["BtnAuditCadData"] = "Audit Data (Elevations & Utilities)",
                ["BtnAddQuestionMode"] = "❓ Place Question (?1, ?2...)",
                ["StatusReady"] = "ScanMerge CAD v1.0 ready. Developed by Anton Sokolov",
                 ["ChkCadTaxation"] = "🌲 Tree Survey: group clusters (101-105) & deconflict",
 ["BtnLoadTaxation"] = "📊 Load Tree Survey Table (.xlsx / .csv)...",
 ["AskMiniKeyMapTitle"] = "Sheet Key Map Option",
 ["AskMiniKeyMapBody"] = "The album contains {0} sheets — sheet numbers inside the small key map on each page may be too small.\n\nInclude the mini key map on every sheet?\n(The full overview sheet at the beginning of the album will be kept either way).",
 ["AskCheckNewGridTitle"] = "Review Updated Sheet Layout",
 ["AskCheckNewGridBody"] = "Dense areas have been upscaled to 1:{0} across {1} sheets.\n\nReview the updated layout on the canvas: remove any extra edge sheets or adjust positions if needed.\nClick «Export Album» again when ready to save.",

                // PDF & Title Block
                ["DefaultObjectName"] = "Engineering Topographic Plan",
                ["DefaultNotes"] = "1. Topographic plan compiled from engineering survey data by Intercarto LLC.\n2. Coordinate system: MSK-25 (Vladivostok), Elevation datum: Baltic.\n3. Underground utilities verified according to utility operators' archival records.",
                ["PdfOverviewSuffix"] = "Sheet Index Layout",
                ["PdfQuestionsPrefix"] = "Drawing Questions:",
                ["PdfSheetQuestionsPrefix"] = "Questions:",
                ["PdfSheetWord"] = "Sheet",
                ["PdfNorth"] = "N",
                ["PdfSouth"] = "S",
                ["PdfMatchLine"] = "Match Line with Sheet",
                ["PdfKeyMapTitle"] = "Sheet Key Map",
                ["PdfLegendTitle"] = "Legend:",
                ["PdfLegPower"] = "Power Line",
                ["PdfLegComm"] = "Telecom",
                ["PdfLegHeat"] = "District Heating",
                ["PdfLegStorm"] = "Storm Drain",
                ["PdfLegSewer"] = "Sanitary Sewer",
                ["PdfLegWater"] = "Water Supply",
                ["PdfNotesTitle"] = "Notes:",
                ["PdfFormatWord"] = "Format",
                ["PdfSideInvOrig"] = "Orig. Inv. No.",
                ["PdfSideSignDate"] = "Sign & Date",
                ["PdfSideInvRepl"] = "Repl. Inv. No.",
                ["PdfColChg"] = "Rev.",
                ["PdfColQty"] = "Qty",
                ["PdfColSheet"] = "Sheet",
                ["PdfColDoc"] = "Doc No.",
                ["PdfColSign"] = "Sign",
                ["PdfColDate"] = "Date",
                ["PdfRoleDirector"] = "Director",
                ["PdfRoleApprover"] = "Approved",
                ["PdfRoleAuthor"] = "Designed",
                ["PdfRoleGip"] = "Chief Eng.",
                ["PdfRoleChecker"] = "Checked",
                ["PdfScaleWord"] = "Scale",
                ["PdfStageWord"] = "Stage",
                ["PdfSheetsWord"] = "Sheets"
            },
            ["zh"] = new()
            {
                ["WindowTitle"] = "ScanMerge CAD v1.0 — 测绘图纸拼接与GOST分幅系统 | Anton Sokolov",
                ["TabStitch"] = "🧩 扫描件与PDF拼接",
                ["TabCad"] = "📐 CAD智能分幅 (DWG / DXF) + 图签",
                ["BtnLoadFiles"] = "📂 添加 PDF / 图片...",
                ["BtnScanSheet"] = "📠 扫描 (WIA)",
                ["BtnStitch"] = "🧩 自动拼接图纸",
                ["BtnSplitPlan"] = "✂️ 拆分为图幅",
                ["BtnSave"] = "💾 保存完整图纸...",
                ["BtnExportSingleSheet"] = "📤 导出单页",
                ["BtnClear"] = "清空",
                ["BtnLoadCad"] = "📂 打开 DWG 或 DXF...",
                ["ChkCadLandscape"] = "横向布局 (水平方向)",
                ["ChkCadAutoLabels"] = "🏷 注记自动避让与引线",
                ["ChkCadFullPlan"] = "📐 覆盖100%全图（不按红线裁剪）",
                ["BtnLoadSatellite"] = "🛰 加载卫星底图",
                ["BtnCadPan"] = "✋ 抓手",
                ["BtnMaskRect"] = "▭ 矩形",
                ["BtnMaskFreehand"] = "✏️ 自由框选",
                ["BtnMaskClear"] = "🧹 清除区域",
                ["BtnMoveSheetTile"] = "✥ 移动图幅",
                ["BtnAddSheetTile"] = "➕ 添加图幅",
                ["BtnDelSheetTile"] = "🗑 删除图幅",
                ["BtnExportCadPdf"] = "📄 导出图册 (PDF / DWG / DXF)",
                ["BtnAuditCadData"] = "数据检查（高程与管线）",
                ["BtnAddQuestionMode"] = "❓ 添加疑问标记 (?1, ?2...)",
                ["StatusReady"] = "ScanMerge CAD v1.0 已就绪。开发：Anton Sokolov",
                 ["ChkCadTaxation"] = "🌲 树木调查：合并编号范围 (101-105) 并防重叠",
 ["BtnLoadTaxation"] = "📊 导入树木调查表 (.xlsx / .csv)...",
 ["AskMiniKeyMapTitle"] = "分幅接合表选项",
 ["AskMiniKeyMapBody"] = "图册共有 {0} 页，单页内的小型接合表页码可能过小。\n\n是否在每一页上都显示小型接合表？\n（图册开头的总览分幅图仍会保留）。",
 ["AskCheckNewGridTitle"] = "请检查新的分幅布局",
 ["AskCheckNewGridBody"] = "密集区域已放大至 1:{0} 比例尺并重新分幅（共 {1} 页）。\n\n请在预览图中检查新布局：如有需要可删除多余边缘图幅或微调位置。\n确认无误后，请再次点击“导出图册”保存文件。",
                // PDF & 标题栏
                ["DefaultObjectName"] = "工程地形平面图",
                ["DefaultNotes"] = "1. 本比例尺地形图根据“Intercarto”有限责任公司工程勘察资料编制。\n2. 坐标系：MSK-25（符拉迪沃斯托克），高程系：波罗的海高程系。\n3. 地下管线位置已根据各权属管理单位档案资料进行核对。",
                ["PdfOverviewSuffix"] = "图幅接合示意图",
                ["PdfQuestionsPrefix"] = "图纸疑问：",
                ["PdfSheetQuestionsPrefix"] = "疑问：",
                ["PdfSheetWord"] = "图幅",
                ["PdfNorth"] = "北",
                ["PdfSouth"] = "南",
                ["PdfMatchLine"] = "接图线 — 第",
                ["PdfKeyMapTitle"] = "图幅接合表",
                ["PdfLegendTitle"] = "图例：",
                ["PdfLegPower"] = "电力线",
                ["PdfLegComm"] = "通信线",
                ["PdfLegHeat"] = "热力管线",
                ["PdfLegStorm"] = "雨水管线",
                ["PdfLegSewer"] = "污水管线",
                ["PdfLegWater"] = "给水管线",
                ["PdfNotesTitle"] = "附注：",
                ["PdfFormatWord"] = "图幅规格",
                ["PdfSideInvOrig"] = "原底图号",
                ["PdfSideSignDate"] = "签字与日期",
                ["PdfSideInvRepl"] = "代用底图号",
                ["PdfColChg"] = "修改",
                ["PdfColQty"] = "数量",
                ["PdfColSheet"] = "图幅",
                ["PdfColDoc"] = "文件号",
                ["PdfColSign"] = "签字",
                ["PdfColDate"] = "日期",
                ["PdfRoleDirector"] = "负责人",
                ["PdfRoleApprover"] = "审定",
                ["PdfRoleAuthor"] = "设计",
                ["PdfRoleGip"] = "总工",
                ["PdfRoleChecker"] = "校核",
                ["PdfScaleWord"] = "比例尺",
                ["PdfStageWord"] = "阶段",
                ["PdfSheetsWord"] = "总张数"
            }
        };
        public static string CurrentLang => AppSettingsManager.Current.LanguageCode ?? "ru";
        public static string T(string key, string? lang = null)
        {
            string code = string.IsNullOrWhiteSpace(lang) ? CurrentLang : lang;
            if (Dict.TryGetValue(code, out var map) && map.TryGetValue(key, out var val))
                return val;
            return Dict["ru"].TryGetValue(key, out var fallback) ? fallback : key;
        }
        public static SKTypeface GetPdfTypeface(bool bold = false)
        {
            var style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;
            if (CurrentLang == "zh")
            {
                var cjk = SKTypeface.FromFamilyName("Microsoft YaHei", style)
                ?? SKTypeface.FromFamilyName("SimHei", style)
                ?? SKTypeface.FromFamilyName("SimSun", style);
                if (cjk != null) return cjk;
            }
            return bold ? SKTypeface.FromFamilyName(null, SKFontStyle.Bold) : SKTypeface.Default;
        }
        public static void ApplyToMainWindow(MainWindow win, string lang)
        {
            if (!Dict.ContainsKey(lang)) lang = "ru";
            var m = Dict[lang];
            win.Title = m["WindowTitle"];
            win.TabStitchItem.Header = m["TabStitch"];
            win.TabCadItem.Header = m["TabCad"];
            win.BtnLoadFiles.Content = m["BtnLoadFiles"];
            win.BtnScanSheet.Content = m["BtnScanSheet"];
            win.BtnStitch.Content = m["BtnStitch"];
            win.BtnSplitPlan.Content = m["BtnSplitPlan"];
            win.BtnSave.Content = m["BtnSave"];
            win.BtnExportSingleSheet.Content = m["BtnExportSingleSheet"];
            win.BtnClear.Content = m["BtnClear"];
            win.BtnLoadCad.Content = m["BtnLoadCad"];
            win.ChkCadLandscape.Content = m["ChkCadLandscape"];
            win.ChkCadAutoLabels.Content = m["ChkCadAutoLabels"];
            win.ChkCadFullPlan.Content = m["ChkCadFullPlan"];
            win.ChkCadTaxation.Content = m["ChkCadTaxation"];
            win.BtnLoadTaxationTable.Content = m["BtnLoadTaxation"];

            win.BtnLoadSatellite.Content = m["BtnLoadSatellite"];
            win.BtnCadPan.Content = m["BtnCadPan"];
            win.BtnMaskRect.Content = m["BtnMaskRect"];
            win.BtnMaskFreehand.Content = m["BtnMaskFreehand"];
            win.BtnMaskClear.Content = m["BtnMaskClear"];
            win.BtnMoveSheetTile.Content = m["BtnMoveSheetTile"];
            win.BtnAddSheetTile.Content = m["BtnAddSheetTile"];
            win.BtnDelSheetTile.Content = m["BtnDelSheetTile"];
            win.BtnExportCadPdf.Content = m["BtnExportCadPdf"];
            win.BtnAuditCadData.Content = m["BtnAuditCadData"];
            win.BtnAddQuestionMode.Content = m["BtnAddQuestionMode"];
            win.TxtStatus.Text = m["StatusReady"];
            // Если пользователь не менял стандартный текст объекта и примечаний вручную — переводим и их!
            string curObj = win.TxtGostObject.Text.Trim();
            foreach (var kv in Dict.Values)
            {
                if (curObj == kv["DefaultObjectName"])
                {
                    win.TxtGostObject.Text = m["DefaultObjectName"];
                    break;
                }
            }
            string curNotes = win.TxtGostNotes.Text.Replace("\r\n", "\n").Trim();
            foreach (var kv in Dict.Values)
            {
                if (curNotes == kv["DefaultNotes"].Replace("\r\n", "\n").Trim())
                {
                    win.TxtGostNotes.Text = m["DefaultNotes"];
                    break;
                }
            }
        }
    }
}