using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public partial class CameralToolPaletteWindow : Window
    {
        public event Action<string>? ToolSelected;
        public event Action<string>? MenuCommandTriggered;

        private string _activePkg = "Object";
        private bool _handPanActive;
        private bool _fillActive;
        private string _activeTool = "Select";

        public static readonly Dictionary<string, (string Glyph, string Label, string Tip)> RussianTools = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Select"] = ("↖", "Выбор", "Выбор объекта и инфо (Esc)"),
            ["HandPan"] = ("✋", "Лапка", "Перетаскивание карты рукой (или зажмите колёсико мыши)"),
            ["ToggleFill"] = ("🎨", "Заливка", "Включить / выключить заливку площадных объектов (O)"),
            ["ClipByObj"] = ("✂▣", "Обрезать", "Обрезать объект по границе площадного объекта"),
            ["NewObj"] = ("✎", "Создать", "Создать объект по выбранному коду ГОСТ"),
            ["AddChild"] = ("↳", "Дочерний", "Привязать подпись / знак к родителю"),
            ["MakeHole"] = ("回", "Вырез", "Вырезать внутренний контур (остров в озере)"),
            ["CodeObj"] = ("🏷", "Код", "Изменить код OBJ у объекта на карте"),
            ["ObjInfo"] = ("❓", "Инфо", "Свойства, метрика и семантика объекта"),
            ["TextObj"] = ("Аа", "Подпись", "Создать подпись по ГОСТ (Ctrl+T)"),
            ["ColorObj"] = ("🎨", "Графика", "Изменить цвет / толщину объекта (Ctrl+G)"),
            ["MoveObj"] = ("✥", "Перенос", "Перенести объект целиком"),
            ["DotMove"] = ("•→", "Узел", "Переместить вершину с резиновой нитью"),
            ["DelVertex"] = ("✕•", "Уд.узел", "Удалить вершину по клику"),
            ["SegRedraw"] = ("✎~", "Участок", "Перерисовать участок линии (ЛКМ старт → ПКМ финиш)"),
            ["AddLineEnd"] = ("➕", "Дорис.", "Продолжить рисование линии с конца"),
            ["ScissorsDiv"] = ("✂", "Ножницы", "1 клик — разрезать, 2 клика — вырезать участок"),
            ["JoinSegs"] = ("🔗", "Сшить", "Соединить отрезки и собрать контур"),
            ["DotCircle"] = ("◎", "Круг.уз", "Стянуть вершины в круге в общую точку"),
            ["DelCircle"] = ("⊗", "Круг.уд", "Удалить вершины в круге захвата"),
            ["LockMetric"] = ("⬠", "Замкнуть", "Замкнуть полилинию в полигон (Z)"),
            ["SwapMetric"] = ("⇄", "Разверн.", "Развернуть направление линии (L)"),
            ["RunTrace"] = ("▶", "Пробег", "Показать направление цифрования по линии"),
            ["FlatSmooth"] = ("〰", "Сгладить", "Сгладить метрику после карандаша"),
            ["FilterCls"] = ("⑂", "Фильтр", "Проредить лишние точки метрики"),
            ["CenterLine"] = ("∥", "Осевая", "Построить осевую линию между двумя границами"),
            ["CopyObj"] = ("⧉", "Копия", "Дублировать объект (двойной клик)"),
            ["RotateObj"] = ("↻", "Поворот", "Повернуть объект вокруг точки"),
            ["MirrorObj"] = ("🪞", "Зеркало", "Зеркально отразить объект"),
            ["OrthoRect"] = ("▭", "Прям.90°", "Выпрямить углы строения под 90°"),
            ["SplineCurve"] = ("∿", "Кривая", "Преобразовать ломаную в плавную кривую"),
            ["CalcMetric"] = ("📐", "Расчёт", "Длина, периметр и площадь объекта"),
            ["DelChild"] = ("↰", "Отвяз.", "Отвязать дочерний объект"),
            ["SelRect"] = ("⬚", "Рамка", "Выбрать объекты прямоугольником"),
            ["SelPoly"] = ("⬠", "Контур", "Выбрать объекты произвольным контуром"),
            ["SelByPoly"] = ("▣", "Объектом", "Выбрать всё внутри указанного полигона"),
            ["SelAdd"] = ("⊕", "+Выбор", "Добавить объект в выборку"),
            ["SelSub"] = ("⊖", "-Выбор", "Исключить объект из выборки"),
            ["SelScale"] = ("⤢", "Масштаб", "Масштабировать выделенную группу"),
            ["RasterAdd"] = ("🖼", "+Растр", "Подгрузить ортофото / растр"),
            ["RasterMove"] = ("✥", "Сдвиг", "Сдвинуть / привязать растр"),
            ["RasterOrtho"] = ("🗺", "Орто", "Фотограмметрия и ЦМР БПЛА")
        };

        public CameralToolPaletteWindow()
        {
            InitializeComponent();
            RefreshCustomTabs();
            LoadPackage("Object");
        }

        public void RefreshCustomTabs()
        {
            IcUserTabs.ItemsSource = null;
            IcUserTabs.ItemsSource = CameralClassifierEngineV2.Settings.CustomTabs;
        }

        /// <summary>Подсветка активного способа ввода (По точкам / Карандаш / Прямоугольник / Окружность).</summary>
        public void HighlightInputShape(string shapeMode)
        {
            var activeBg = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1D4ED8"));
            var activeBd = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#38BDF8"));
            var normalBg = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E293B"));
            var normalBd = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#475569"));

            void SetBtn(Button b, bool on)
            {
                if (b == null) return;
                b.Background = on ? activeBg : normalBg;
                b.BorderBrush = on ? activeBd : normalBd;
                b.Foreground = on ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F8FAFC"));
                b.BorderThickness = new System.Windows.Thickness(on ? 2 : 1);
            }

            SetBtn(BtnShapeClick, shapeMode == "ClickPoints");
            SetBtn(BtnShapeFreehand, shapeMode == "Freehand");
            SetBtn(BtnShapeRect, shapeMode == "RectBox");
            SetBtn(BtnShapeCircle, shapeMode == "CircleRad");
        }

        /// <summary>Подсветка кнопок-переключателей: ✋ Лапка и 🎨 Заливка.</summary>
        public void SetToggleStates(bool handPanActive, bool fillActive)
        {
            _handPanActive = handPanActive;
            _fillActive = fillActive;
            SetActiveToolHighlight(_activeTool);
        }

        public void SetActiveToolHighlight(string toolId)
        {
            _activeTool = toolId;
            if (_activePkg.StartsWith("Custom:", StringComparison.Ordinal))
            {
                var id = _activePkg.Substring("Custom:".Length);
                var tab = CameralClassifierEngineV2.Settings.CustomTabs.FirstOrDefault(t => t.TabId == id);
                if (tab != null) BindTools(tab.ToolIds);
            }
            else LoadPackage(_activePkg);
        }

        private void LoadPackage(string pkg)
        {
            _activePkg = pkg;
            IEnumerable<string> ids = pkg switch
            {
                "Relief" => new[] { "DotMove", "NewObj", "CenterLine", "SegRedraw", "ObjInfo", "AddLineEnd", "ScissorsDiv", "JoinSegs", "DelVertex", "FlatSmooth", "FilterCls" },
                "CreatePkg" => new[] { "HandPan", "ClipByObj", "NewObj", "AddChild", "MakeHole", "CodeObj", "ObjInfo", "MoveObj", "DotMove", "DelVertex", "SegRedraw", "AddLineEnd", "ScissorsDiv", "JoinSegs" },
                "Points" => new[] { "DotMove", "DotCircle", "DelCircle", "SegRedraw", "AddLineEnd", "DelVertex", "LockMetric", "SwapMetric", "ScissorsDiv", "JoinSegs", "RunTrace" },
                "MiscPkg" => new[] { "ClipByObj", "CopyObj", "RotateObj", "MirrorObj", "FilterCls", "FlatSmooth", "OrthoRect", "SplineCurve", "CalcMetric", "AddChild", "DelChild", "CenterLine" },
                "SelectPkg" => new[] { "HandPan", "ToggleFill", "SelRect", "SelPoly", "SelByPoly", "SelAdd", "SelSub", "MoveObj", "CopyObj", "RotateObj", "MirrorObj", "SelScale" },
                "RasterPkg" => new[] { "RasterAdd", "RasterMove", "RasterOrtho", "NewObj", "DotMove" },
                _ => new[] { "HandPan", "Select", "ClipByObj", "ToggleFill", "NewObj", "CodeObj", "ObjInfo", "TextObj", "ColorObj", "MoveObj", "DotMove", "DelVertex" }
            };
            BindTools(ids);
        }

        private void BindTools(IEnumerable<string> ids)
        {
            var list = new List<PackageToolUiModel>();
            foreach (var id in ids)
            {
                if (!RussianTools.TryGetValue(id, out var m)) continue;
                CameralClassifierEngineV2.Settings.Hotkeys.TryGetValue(id, out var hk);
                bool active = string.Equals(_activeTool, id, StringComparison.OrdinalIgnoreCase)
                              || (id == "HandPan" && _handPanActive)
                              || (id == "ToggleFill" && _fillActive);
                list.Add(new PackageToolUiModel
                {
                    ToolId = id,
                    IconGlyph = m.Glyph,
                    ShortLabel = m.Label,
                    Tooltip = m.Tip,
                    HotkeyBadge = hk ?? "",
                    BgHex = active ? "#1D4ED8" : "#1E293B",
                    BorderHex = active ? "#38BDF8" : "#475569"
                });
            }
            IcTools.ItemsSource = list;
        }

        private void ToolBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                SetActiveToolHighlight(id);
                ToolSelected?.Invoke(id);
            }
        }

        private void SwitchTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string pkg) LoadPackage(pkg);
        }

        private void SwitchCustomTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var tab = CameralClassifierEngineV2.Settings.CustomTabs.FirstOrDefault(t => t.TabId == id);
                if (tab != null) { _activePkg = "Custom:" + id; BindTools(tab.ToolIds); }
            }
        }

        private void AddCustomTab_Click(object sender, RoutedEventArgs e) => MenuCommandTriggered?.Invoke("OpenCustomTabs");
        private void MenuAction_Click(object sender, RoutedEventArgs e) { if (sender is MenuItem mi && mi.Tag is string cmd) MenuCommandTriggered?.Invoke(cmd); }
        private void PaletteWindow_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.F8) MenuCommandTriggered?.Invoke("OpenOptionsF8"); }
    }
}
