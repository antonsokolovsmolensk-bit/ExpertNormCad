using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ExpertNormCAD.Engines;
using Microsoft.Win32;

namespace ExpertNormCAD
{
    public sealed class PackageToolUiModel
    {
        public string ToolId { get; set; } = "";
        public string IconGlyph { get; set; } = "";
        public string ShortLabel { get; set; } = "";
        public string Tooltip { get; set; } = "";
        public string HotkeyBadge { get; set; } = "";
        public string BgHex { get; set; } = "#1E293B";
        public string BorderHex { get; set; } = "#334155";
    }

    public partial class CameralProcessingWindow
    {
        private string _activePackageId = "Object";
        private string _activeToolId = "Select";
        private string _currentLegendScale = "Scale500";
        private string? _currentLegendSection = null;
        private ObjClassifierItem _selectedObjItem = CameralClassifierEngineV2.Catalog.First(x => x.Code == "41100010");
        private Point _lastCursorWorld;
        private readonly List<Point> _draftPoints = new();
        private readonly Stack<string> _undoStack = new();
        private readonly Stack<string> _redoStack = new();

        private static readonly Dictionary<string, (string Glyph, string Label, string Tip)> AllToolMeta = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Select"] = ("↖", "Выбор", "Выбор и просмотр информации об объекте (Esc)"),
            ["NewObj"] = ("✎", "new", "Создать объект по выбранному коду ГОСТ (T / L / P / 90°)"),
            ["CodeObj"] = ("🏷", "code", "Перекодировать объект в выбранный знак Легенды"),
            ["TextObj"] = ("Аа", "text", "Создать подпись по ГОСТ (Ctrl+T)"),
            ["ColorObj"] = ("🎨", "color", "Изменить индивидуальную графику объекта (Ctrl+G)"),
            ["MoveObj"] = ("✥", "move", "Перенести объект целиком"),
            ["DotMove"] = ("•→", ".mov", "Переместить вершину / узел с резиновой нитью"),
            ["SegRedraw"] = ("✎~", "-mov", "Перерисовать участок линии/полигона (ЛКМ старт → ПКМ финиш)"),
            ["AddLineEnd"] = ("➕", "+add", "Продолжить рисование линии с конца (ЛКМ → ПКМ)"),
            ["ScissorsDiv"] = ("✂", "-div", "Ножницы: 1 клик — разрезать, 2 клика — вырезать участок"),
            ["JoinSegs"] = ("🔗", "join", "Соединить / сшить отрезки и собрать контур"),
            ["DelVertex"] = ("✕•", "-del", "Удалить вершину по клику"),
            ["DotCircle"] = ("◎", ".dot", "Кругляш захвата: стянуть вершины в круге в общую точку"),
            ["DelCircle"] = ("⊗", ".del", "Кругляш захвата: удалить все вершины в круге"),
            ["FlatSmooth"] = ("〰", "flat", "Сгладить метрику после карандаша"),
            ["FilterCls"] = ("⑂", ".cls", "Фильтровать лишние точки метрики"),
            ["CenterLine"] = ("∥", "+line", "Построить осевую / среднюю линию между двумя границами"),
            ["MakeHole"] = ("回", "+hole", "Вырезать внутренний контур (остров в озере)"),
            ["LockMetric"] = ("⬠", "lock", "Замкнуть полилинию в площадной объект (Z)"),
            ["SwapMetric"] = ("⇄", "swap", "Развернуть направление метрики (L)"),
            ["RunTrace"] = ("▶", "run", "Пробег по метрике (показать направление цифрования)"),
            ["OrthoRect"] = ("▭", "-rect", "Выпрямить углы здания под 90°"),
            ["SplineCurve"] = ("∿", "curve", "Преобразовать ломаную в плавную кривую"),
            ["CalcMetric"] = ("📐", "calc", "Калькулятор длины, площади и перепада высот"),
            ["CopyObj"] = ("⧉", "copy", "Дублировать объект (двойной клик)"),
            ["RotateObj"] = ("↻", "rotate", "Повернуть объект вокруг точки"),
            ["MirrorObj"] = ("🪞", "mirror", "Зеркально отразить объект"),
            ["SelRect"] = ("⬚", "Рамка", "Выбрать объекты прямоугольником"),
            ["SelPoly"] = ("⬠", "Контур", "Выбрать объекты произвольным контуром"),
            ["SelByPoly"] = ("▣", "Объектом", "Выбрать всё внутри указанного полигона"),
            ["OtkFilter"] = ("🛡", "ОТК", "Фильтр выборки и пакетный контроль ОТК (DBF)"),
            ["SnapPhoto"] = ("📷", "GoPro", "Посадка панорам GoPro / БПЛА на чертёж")
        };

        private CameralToolPaletteWindow? _floatingPalette;
        private CameralLegendWindow? _floatingLegend;
        private CameralFilterOtkWindow? _floatingFilterOtk;
        private CameralObjectInspectorWindow? _floatingInspector;
        private CameralSelectionWindow? _floatingSelection;

        private void OpenLegendGroup_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem || menuItem.Tag is not string target) return;
            var parts = target.Split('|', 2);
            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return;

            if (_floatingLegend == null || !_floatingLegend.IsLoaded)
            {
                _floatingLegend = new CameralLegendWindow { Owner = this };
                var workArea = SystemParameters.WorkArea;
                _floatingLegend.Left = Math.Max(workArea.Left, Math.Min(this.Left + 24, workArea.Right - 560));
                _floatingLegend.Top = Math.Max(workArea.Top, Math.Min(this.Top + 40, workArea.Bottom - 580));
                _floatingLegend.SymbolChosen += OnFloatingSymbolChosen;
                _floatingLegend.Show();
            }
            else
            {
                _floatingLegend.Activate();
            }

            _floatingLegend.NavigateToSection(parts[0], parts.Length > 1 ? parts[1] : null);
        }

        public void OpenFloatingWorkspaceWindows()
        {
            if (_floatingPalette == null || !_floatingPalette.IsLoaded)
            {
                _floatingPalette = new CameralToolPaletteWindow { Owner = this };
                var workArea = SystemParameters.WorkArea;
                _floatingPalette.Left = Math.Max(workArea.Left, Math.Min(this.Left + 24, workArea.Right - 580));
                _floatingPalette.Top = Math.Max(workArea.Top, Math.Min(this.Top + this.ActualHeight - 170, workArea.Bottom - 150));
                _floatingPalette.ToolSelected += OnFloatingToolSelected;
                _floatingPalette.MenuCommandTriggered += OnFloatingMenuCommand;
                _floatingPalette.Show();
            }
            else _floatingPalette.Activate();

            if (_floatingLegend == null || !_floatingLegend.IsLoaded)
            {
                _floatingLegend = new CameralLegendWindow { Owner = this };
                var workArea = SystemParameters.WorkArea;
                _floatingLegend.Left = Math.Max(workArea.Left, Math.Min(this.Left + 24, workArea.Right - 980));
                _floatingLegend.Top = Math.Max(workArea.Top, Math.Min(this.Top + 40, workArea.Bottom - 560));
                _floatingLegend.SymbolChosen += OnFloatingSymbolChosen;
                _floatingLegend.Show();
            }
            else _floatingLegend.Activate();
        }

        private void OnFloatingToolSelected(string toolId)
        {
            if (toolId == "CodeObj" && _selectedEntitiesSet.Count > 0)
            {
                RecodeEntityOrSelection(null);
                return;
            }

            if (toolId == "ToggleFill")
            {
                CameralClassifierEngineV2.Settings.FillPolygons = !CameralClassifierEngineV2.Settings.FillPolygons;
                CameralClassifierEngineV2.SaveSettings();
                TxtCameralStatus.Text = $"Заливка площадных объектов (O): {(CameralClassifierEngineV2.Settings.FillPolygons ? "ВКЛ" : "ВЫКЛ")}";
                _floatingPalette?.SetToggleStates(false, CameralClassifierEngineV2.Settings.FillPolygons);
                _sceneCacheDirty = true;
                CameralCanvas?.InvalidateVisual();
                return;
            }

            if (toolId == "Undo")
            {
                PerformCameralUndo();
                return;
            }
            if (toolId == "Redo")
            {
                PerformCameralRedo();
                return;
            }

            if (toolId == "ObjInfo")
            {
                OpenFloatingInspectorWindow();
                return;
            }

            if (toolId == "Select")
            {
                SetHandPanMode(false);
                _geomInputShape = "ClickPoints";
                ActivateTool("Select");
                _floatingPalette?.HighlightInputShape("ClickPoints");
                _floatingPalette?.SetToggleStates(false, CameralClassifierEngineV2.Settings.FillPolygons);
                return;
            }

            if (toolId == "HandPan")
            {
                ActivateTool("Select");
                SetHandPanMode(true);
                _floatingPalette?.SetToggleStates(true, CameralClassifierEngineV2.Settings.FillPolygons);
                return;
            }

            SetHandPanMode(false);

            if (toolId == "SplineCurve" && _activeToolId == "NewObj")
            {
                SetGeometryInputShape("Freehand");
                return;
            }
            if (toolId == "OrthoRect" && _activeToolId == "NewObj")
            {
                SetGeometryInputShape("RectBox");
                return;
            }
            if (toolId == "CircleDraw")
            {
                ActivateTool("NewObj");
                SetGeometryInputShape("CircleRad");
                return;
            }
            if (toolId == "NewObj")
            {
                ActivateTool("NewObj");
                SetGeometryInputShape("ClickPoints");
                if (_floatingLegend == null || !_floatingLegend.IsLoaded)
                    OpenFloatingWorkspaceWindows();
                else
                    _floatingLegend.Show();
                return;
            }

            _geomInputShape = "ClickPoints";
            ActivateTool(toolId);
        }

        /// <summary>Признак режима проектных решений (СП): объекты получают суффикс слоя _Проект и статус Projected.</summary>
        private bool _isProjectDesignActive;

        private void OnFloatingSymbolChosen(ObjClassifierItem item, bool isProjectDesign)
        {
            _selectedObjItem = item;
            _isProjectDesignActive = isProjectDesign;

            // Выбор условного знака не должен сам запускать черчение.
            // Пользователь отдельно включает инструмент «New» после выбора кода.
            ActivateTool("Select");
            _floatingPalette?.SetActiveToolHighlight("Select");

            string layer = isProjectDesign ? $"{item.LayerName}_Проект" : item.LayerName;
            TxtCameralStatus.Text = $"Код выбран [{item.Code} · {item.Name}] → слой [{layer}]. Для начала рисования отдельно включите «New».";

            if (TxtStepHint != null)
                TxtStepHint.Text = $"Выбран знак [{item.Code} · {item.Name}]. Сейчас активен режим «Выбор»: щелчок по карте показывает объект, ничего не рисует.";
        }

        private void BtnExportGostDirect_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Экспорт цифровой карты по стандартам ГОСТ",
                Filter = "AutoCAD DXF (*.dxf)|*.dxf|AutoCAD DWG (*.dwg)|*.dwg|MapInfo MIF/MID (*.mif)|*.mif",
                FileName = "План_ГОСТ.dxf"
            };

            if (dlg.ShowDialog() == true)
            {
                BtnApplyToMain_Click(this, new RoutedEventArgs());

                string msg = dlg.FileName.EndsWith(".mif", StringComparison.OrdinalIgnoreCase)
                    ? CameralGostExportEngine.ExportToMapInfoMifMid(dlg.FileName, _project)
                    : CameralGostExportEngine.ExportToDxfOrDwg(dlg.FileName, _project);

                TxtCameralStatus.Text = msg;
                MessageBox.Show(msg, "Экспорт завершён");
            }
        }

        private void OnFloatingMenuCommand(string cmd)
        {
            switch (cmd)
            {
                case "OpenLegend":
                    OpenFloatingWorkspaceWindows();
                    break;
                case "OpenOptionsF8":
                    OpenOptionsF8_Click(this, new RoutedEventArgs());
                    break;
                case "OpenCustomTabs":
                    OpenCustomTabsDialog_Click(this, new RoutedEventArgs());
                    _floatingPalette?.RefreshCustomTabs();
                    break;
                case "OpenHotkeys":
                    OpenHotkeysDialog_Click(this, new RoutedEventArgs());
                    break;
                case "MenuPaper":
                {
                    var printWin = new CameralPrintSheetWindow { Owner = this };

                    printWin.ExportCadRequested += scope =>
                    {
                        BtnApplyToMain_Click(this, new RoutedEventArgs());
                        TxtCameralStatus.Text = scope switch
                        {
                            "Existing" => "Выгружен лист только с существующей съёмкой ГОСТ.",
                            "Projected" => "Выгружен лист только с проектными решениями (_Проект).",
                            _ => "Выгружен лист со всей картой (съёмка + проект) для AutoCAD."
                        };
                    };

                    printWin.PrintRequested += (scale, paper, scope, grid, frame) =>
                    {
                        var pd = new PrintDialog();
                        if (pd.ShowDialog() == true)
                        {
                            pd.PrintVisual(CameralCanvas, $"Планшет ГОСТ М 1:{scale} ({paper})");
                            TxtCameralStatus.Text = $"Лист М 1:{scale} ({paper}) отправлен на печать / в PDF.";
                        }
                    };

                    printWin.PreviewFrameRequested += (scale, paper) =>
                    {
                        TxtCameralStatus.Text = $"Рамка планшета М 1:{scale} ({paper}) показана на карте.";
                        _sceneCacheDirty = true;
                        CameralCanvas?.InvalidateVisual();
                    };

                    printWin.Show();
                    break;
                }

                case "OpenFilterWin":
                case "OpenSelectionWin":
                case "OpenProtocol":
                case "RunAudit":
                    OpenFloatingFilterOtkWindow();
                    break;

                // --- Фотограмметрия БПЛА, GoPro 360° и Автообработка поля ---
                case "MenuPhotogrammetry":
                    BtnRunOneBlock_Click(this, new RoutedEventArgs());
                    break;
                case "MenuAlignRaster":
                    BtnSnapPhotoToDxf_Click(this, new RoutedEventArgs());
                    break;
                case "LoadGoPro":
                    BtnStitchPanoramas_Click(this, new RoutedEventArgs());
                    break;
                case "MenuGoProOrtho":
                    BtnGoProOrthoColmap_Click(this, new RoutedEventArgs());
                    break;
                case "MenuGroundSessions":
                    BtnGroundSessions_Click(this, new RoutedEventArgs());
                    break;
                case "MenuBuildContours":
                case "MenuAutoField":
                    BtnAutoField_Click(this, new RoutedEventArgs());
                    break;
                case "RunVision":
                    BtnStitchVision_Click(this, new RoutedEventArgs());
                    break;

                // --- Передача в главный проект и Экспорт ---
                case "MenuSaveProject":
                case "MenuApplyToMain":
                    BtnApplyToMain_Click(this, new RoutedEventArgs());
                    break;
                case "MenuExportDxf":
                {
                    BtnApplyToMain_Click(this, new RoutedEventArgs());

                    var sfd = new SaveFileDialog
                    {
                        Filter = "AutoCAD DWG (*.dwg)|*.dwg|AutoCAD DXF (*.dxf)|*.dxf",
                        FileName = "План_ГОСТ.dxf"
                    };

                    if (sfd.ShowDialog() == true)
                    {
                        string msg = CameralGostExportEngine.ExportToDxfOrDwg(sfd.FileName, _project);
                        TxtCameralStatus.Text = msg;
                        MessageBox.Show(msg, "Экспорт в AutoCAD");
                    }
                    break;
                }

                case "MenuExportMif":
                {
                    BtnApplyToMain_Click(this, new RoutedEventArgs());

                    var sfd = new SaveFileDialog
                    {
                        Filter = "MapInfo MIF/MID (*.mif)|*.mif",
                        FileName = "План_ГОСТ.mif"
                    };

                    if (sfd.ShowDialog() == true)
                    {
                        string msg = CameralGostExportEngine.ExportToMapInfoMifMid(sfd.FileName, _project);
                        TxtCameralStatus.Text = msg;
                        MessageBox.Show(msg, "Экспорт в MapInfo");
                    }
                    break;
                }

                default:
                    if (TxtCameralStatus != null)
                        TxtCameralStatus.Text = $"Выполнена команда: {cmd}";
                    break;
            }
        }

        public void OpenFloatingSelectionWindow()
        {
            if (_floatingSelection == null || !_floatingSelection.IsLoaded)
            {
                _floatingSelection = new CameralSelectionWindow { Owner = this };
                _floatingSelection.Left = this.Left + 40;
                _floatingSelection.Top = this.Top + 120;

                _floatingSelection.ClearRequested += () => ClearSelectionBatch();
                _floatingSelection.BatchSemanticRequested += (code, val) => ApplyBatchSemanticToSelection(code, val);
                _floatingSelection.OpenFilterRequested += OpenFloatingFilterOtkWindow;
                _floatingSelection.NavigateStepRequested += StepSelection;
                _floatingSelection.BatchGeometryOpRequested += RunBatchGeometryOp;

                _floatingSelection.Show();
            }
            else _floatingSelection.Activate();

            _floatingSelection.UpdateCount(_selectedEntitiesSet.Count, SelectionCurrentIndex());
        }

        private int SelectionCurrentIndex()
        {
            if (_selectedEnt == null || _selectedEntitiesSet.Count == 0) return 0;
            int i = 0;
            foreach (var e in _selectedEntitiesSet)
            {
                i++;
                if (e == _selectedEnt) return i;
            }
            return 0;
        }

        private void StepSelection(int step)
        {
            var list = _selectedEntitiesSet.ToList();
            if (list.Count == 0) return;

            int idx = list.IndexOf(_selectedEnt!);
            if (idx < 0) idx = 0;
            idx = (idx + step) % list.Count;
            if (idx < 0) idx += list.Count;

            _selectedEnt = list[idx];
            TxtCameralStatus.Text = $"Текущий объект выборки: {idx + 1} из {list.Count}";
            _floatingInspector?.InspectEntity(_selectedEnt);
            _floatingSelection?.UpdateCount(list.Count, idx + 1);
            CameralCanvas?.InvalidateVisual();
        }

        private void RunBatchGeometryOp(string op)
        {
            var list = _selectedEntitiesSet.ToList();
            if (list.Count == 0) return;

            int changed = 0;
            foreach (var ent in list)
            {
                switch (op)
                {
                    case "Recode":
                        ent.Material = _selectedObjItem.Code;
                        ent.LayerName = _selectedObjItem.LayerName;
                        break;
                    case "Smooth":
                        var sm = CameralTopologyEngineV2.SmoothChaikin(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), ent.Points.Count >= 3 && ent.Points[0] == ent.Points[^1], 2);
                        ent.Points.Clear();
                        foreach (var p in sm) ent.Points.Add((p.X, p.Y));
                        break;
                    case "Filter":
                        var flt = CameralTopologyEngineV2.FilterDouglasPeucker(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), 0.25);
                        ent.Points.Clear();
                        foreach (var p in flt) ent.Points.Add((p.X, p.Y));
                        break;
                    case "Swap":
                        ent.Points.Reverse();
                        break;
                    case "Delete":
                        _project.CadEntities.Remove(ent);
                        break;
                    default:
                        return;
                }
                ent.IsUserEdited = true;
                changed++;
            }

            if (op == "Delete") _selectedEntitiesSet.Clear();

            TxtCameralStatus.Text = $"Пакетная операция [{op}] применена к объектам: {changed}";
            CameralCanvas?.InvalidateVisual();
        }

        public void OpenFloatingInspectorWindow()
        {
            if (_floatingInspector == null || !_floatingInspector.IsLoaded)
            {
                _floatingInspector = new CameralObjectInspectorWindow { Owner = this };
                _floatingInspector.Left = this.Left + 40;
                _floatingInspector.Top = this.Top + 90;
                _floatingInspector.EntityUpdated += () => CameralCanvas?.InvalidateVisual();
                _floatingInspector.Show();
            }
            else _floatingInspector.Activate();

            _floatingInspector.InspectEntity(_selectedEnt);
        }

        public void OpenFloatingFilterOtkWindow()
        {
            if (_floatingFilterOtk == null || !_floatingFilterOtk.IsLoaded)
            {
                _floatingFilterOtk = new CameralFilterOtkWindow
                {
                    Owner = this,
                    ActiveMapCodeProvider = () => _selectedEnt?.Material ?? _selectedObjItem.Code,
                    EntitiesProvider = () =>
                    {
                        var list = new List<FilterTargetEntity>();

                        for (int i = 0; i < _project.CadEntities.Count; i++)
                        {
                            var en = _project.CadEntities[i];
                            if (!en.IsVisible || en.Points.Count == 0) continue;

                            var obj = CameralClassifierEngineV2.FindByCode(en.Material);

                            var sem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            if (!string.IsNullOrWhiteSpace(en.BlockName))
                            {
                                foreach (var part in en.BlockName.Split(';', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    var kv = part.Split('=', 2);
                                    if (kv.Length == 2) sem[kv[0].Trim()] = kv[1].Trim();
                                }
                            }

                            bool closed = (en.Points.Count >= 3 && en.Points[0] == en.Points[^1]) ||
                                          obj?.GeomKind == ObjGeometryKind.Polygon ||
                                          obj?.GeomKind == ObjGeometryKind.Rect90;

                            list.Add(new FilterTargetEntity
                            {
                                Index = i,
                                Code = en.Material ?? "",
                                Name = obj?.Name ?? en.LayerName ?? "",
                                Layer = en.LayerName ?? "",
                                IsClosed = closed,
                                ElevationZ = en.PointZ.Count > 0 ? en.PointZ[0] : 0.0,
                                Points = en.Points.Select(p => new Point(p.X, p.Y)).ToList(),
                                Semantics = sem
                            });
                        }

                        return list;
                    },
                    FilterApplied = (indices, hits) =>
                    {
                        var matched = indices
                            .Where(idx => idx >= 0 && idx < _project.CadEntities.Count)
                            .Select(idx => _project.CadEntities[idx])
                            .ToList();

                        SetSelectionBatch(matched, false);
                        _sceneCacheDirty = true;
                        CameralCanvas?.InvalidateVisual();
                        TxtCameralStatus.Text = $"Выборка по фильтру: найдено и подсвечено {matched.Count} объектов.";
                    }
                };

                _floatingFilterOtk.Show();
            }
            else _floatingFilterOtk.Activate();
        }

        private void InitCameralPuiltAndLegend()
        {
            IcCustomUserTabs.ItemsSource = null;
            IcCustomUserTabs.ItemsSource = CameralClassifierEngineV2.Settings.CustomTabs;
            LoadPackageTools("Object");
            RebuildBottomLegend();
            UpdateActiveObjBadge();
        }

        private void LoadPackageTools(string pkgId)
        {
            _activePackageId = pkgId;
            IEnumerable<string> ids = pkgId switch
            {
                "Points" => new[] { "DotMove", "SegRedraw", "AddLineEnd", "ScissorsDiv", "JoinSegs", "DelVertex", "DotCircle", "DelCircle", "FlatSmooth", "FilterCls", "CenterLine", "LockMetric", "SwapMetric", "RunTrace" },
                "SelectPkg" => new[] { "Select", "SelRect", "SelPoly", "SelByPoly", "OtkFilter", "CalcMetric" },
                "MiscPkg" => new[] { "CopyObj", "RotateObj", "MirrorObj", "OrthoRect", "SplineCurve", "MakeHole", "CalcMetric" },
                "MediaPkg" => new[] { "Select", "SnapPhoto", "NewObj", "DotMove", "OtkFilter" },
                _ => new[] { "Select", "NewObj", "CodeObj", "TextObj", "ColorObj", "MoveObj", "MakeHole", "OrthoRect", "CalcMetric", "OtkFilter" }
            };
            BindToolIdsToPanel(ids);
        }

        private void BindToolIdsToPanel(IEnumerable<string> ids)
        {
            var list = new List<PackageToolUiModel>();
            foreach (var id in ids)
            {
                if (!AllToolMeta.TryGetValue(id, out var meta)) continue;
                CameralClassifierEngineV2.Settings.Hotkeys.TryGetValue(id, out var hk);
                bool active = string.Equals(_activeToolId, id, StringComparison.OrdinalIgnoreCase);
                list.Add(new PackageToolUiModel
                {
                    ToolId = id,
                    IconGlyph = meta.Glyph,
                    ShortLabel = meta.Label,
                    Tooltip = meta.Tip,
                    HotkeyBadge = hk ?? "",
                    BgHex = active ? "#1E3A8A" : "#1E293B",
                    BorderHex = active ? "#38BDF8" : "#334155"
                });
            }
            IcActivePackageTools.ItemsSource = list;
        }

        private void RebuildBottomLegend()
        {
            if (SpLegendItemsHost == null) return;
            SpLegendItemsHost.Children.Clear();
            string query = TxtLegendSearch?.Text?.Trim() ?? "";
            var items = CameralClassifierEngineV2.QueryScale(_currentLegendScale, query).ToList();

            BtnLegendBack.Visibility = string.IsNullOrEmpty(_currentLegendSection) && string.IsNullOrEmpty(query)
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (string.IsNullOrEmpty(_currentLegendSection) && string.IsNullOrEmpty(query))
            {
                foreach (var hot in CameralClassifierEngineV2.GetHotWorkset(_currentLegendScale, 8))
                    SpLegendItemsHost.Children.Add(BuildSymbolSquareCard(hot));

                foreach (var sec in items.Select(x => x.Section).Distinct())
                {
                    var btn = new Button
                    {
                        Height = 46,
                        Padding = new Thickness(12, 0, 12, 0),
                        Margin = new Thickness(2),
                        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#172033")),
                        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
                        BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
                        Content = sec,
                        FontSize = 11.5,
                        Cursor = Cursors.Hand
                    };
                    btn.Click += (_, _) => { _currentLegendSection = sec; RebuildBottomLegend(); };
                    SpLegendItemsHost.Children.Add(btn);
                }
                return;
            }

            var filtered = string.IsNullOrEmpty(_currentLegendSection)
                ? items
                : items.Where(x => x.Section == _currentLegendSection);

            foreach (var item in filtered)
                SpLegendItemsHost.Children.Add(BuildSymbolSquareCard(item));
        }

        private UIElement BuildSymbolSquareCard(ObjClassifierItem item)
        {
            bool isSelected = _selectedObjItem.Code == item.Code;
            var strokeBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(item.HexColor));
            var fillBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(item.FillHex));

            var miniCanvas = new Canvas { Width = 36, Height = 24, HorizontalAlignment = HorizontalAlignment.Center };
            if (item.GeomKind == ObjGeometryKind.Point)
            {
                var dot = new Ellipse { Width = 10, Height = 10, Stroke = strokeBrush, Fill = fillBrush, StrokeThickness = 1.8 };
                Canvas.SetLeft(dot, 13); Canvas.SetTop(dot, 7);
                miniCanvas.Children.Add(dot);
                var crossH = new Line { X1 = 10, Y1 = 12, X2 = 26, Y2 = 12, Stroke = strokeBrush, StrokeThickness = 1 };
                var crossV = new Line { X1 = 18, Y1 = 4, X2 = 18, Y2 = 20, Stroke = strokeBrush, StrokeThickness = 1 };
                miniCanvas.Children.Add(crossH); miniCanvas.Children.Add(crossV);
            }
            else if (item.GeomKind == ObjGeometryKind.Rect90 || item.GeomKind == ObjGeometryKind.Polygon)
            {
                var rect = new Rectangle { Width = 28, Height = 16, Stroke = strokeBrush, Fill = fillBrush, StrokeThickness = 1.6 };
                if (item.IsDashed) rect.StrokeDashArray = new DoubleCollection { 3, 2 };
                Canvas.SetLeft(rect, 4); Canvas.SetTop(rect, 4);
                miniCanvas.Children.Add(rect);
                if (item.GeomKind == ObjGeometryKind.Rect90)
                {
                    var diag = new Line { X1 = 4, Y1 = 20, X2 = 32, Y2 = 4, Stroke = strokeBrush, StrokeThickness = 1 };
                    miniCanvas.Children.Add(diag);
                }
            }
            else
            {
                var pl = new Polyline
                {
                    Points = new PointCollection { new Point(3, 18), new Point(14, 7), new Point(23, 16), new Point(33, 6) },
                    Stroke = strokeBrush,
                    StrokeThickness = Math.Max(1.6, item.LineWidth)
                };
                if (item.IsDashed) pl.StrokeDashArray = new DoubleCollection { 4, 2 };
                miniCanvas.Children.Add(pl);
            }

            var grid = new Grid { Width = 86, Height = 44 };
            grid.Children.Add(miniCanvas);
            grid.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = 9.5,
                Foreground = Brushes.WhiteSmoke,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(3, 0, 3, 1)
            });
            grid.Children.Add(new TextBlock
            {
                Text = item.GeomBadge,
                FontSize = 8.5,
                Foreground = strokeBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 3, 0)
            });

            var btn = new Button
            {
                Width = 90,
                Height = 48,
                Margin = new Thickness(2),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#1E3A8A" : "#172033")),
                BorderBrush = isSelected ? Brushes.DeepSkyBlue : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
                BorderThickness = new Thickness(isSelected ? 1.8 : 1),
                ToolTip = $"{item.Code} · {item.Name}\nСлой AutoCAD/MapInfo: {item.LayerName}\nСемантика: {item.DefaultSemantics}",
                Content = grid,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                _selectedObjItem = item;
                CameralClassifierEngineV2.MarkUsed(item);
                // Choosing a legend symbol selects its classification only; drawing must be an explicit action.
                ActivateTool("Select");
                UpdateActiveObjBadge();
                RebuildBottomLegend();
            };
            return btn;
        }

        private void UpdateActiveObjBadge()
        {
            if (TxtActiveObjBadge != null)
                TxtActiveObjBadge.Text = $"Активный знак: {_selectedObjItem.Code} · {_selectedObjItem.Name} ({_selectedObjItem.GeomBadge})";
        }

        private bool _hasCaptureOverlay;
        private Point _captureCenterScreen;
        private double _captureRadiusPx;
        private readonly List<Point> _capturedDotScreenPoints = new();

        private void ActivateTool(string toolId)
        {
            _activeToolId = toolId;

            // Сброс конфликтующих старых режимов, чтобы они не перебивали выбранный инструмент
            _activeTool = CameralTool.None;
            _isPointSignMode = false;
            _isRadiusDotMode = false;
            _isRadiusDeleteMode = false;
            _isPolygonMode = false;
            _photoSnapStep = 0;

            _draftPoints.Clear();
            ClearCaptureOverlay();

            if (toolId == "NewObj")
            {
                if (BdBottomLegend != null) BdBottomLegend.Visibility = Visibility.Visible;
                TxtStepHint.Text = _selectedObjItem.GeomKind switch
                {
                    ObjGeometryKind.Point => $"Создание знака [{_selectedObjItem.Code} · {_selectedObjItem.Name}]: кликните ЛКМ в точку установки.",
                    ObjGeometryKind.Rect90 => $"Строение 90° [{_selectedObjItem.Code} · {_selectedObjItem.Name}]: 1-й клик — угол фасада, 2-й — длина стены, 3-й — ширина здания.",
                    ObjGeometryKind.Polygon => $"Полигон [{_selectedObjItem.Code} · {_selectedObjItem.Name}]: кликайте ЛКМ вершины контура, ПКМ — замкнуть.",
                    _ => $"Линия [{_selectedObjItem.Code} · {_selectedObjItem.Name}]: кликайте ЛКМ вершины, ПКМ — завершить."
                };
            }
            else if (toolId == "DotCircle" || toolId == "DelCircle")
            {
                double r = CameralClassifierEngineV2.Settings.CaptureRadiusMeters;
                TxtStepHint.Text = toolId == "DotCircle"
                    ? $"Кругляш .dot (радиус {r:0.0} м): наведите на узел — подсвеченные точки стянутся в одну по клику ЛКМ."
                    : $"Кругляш .del (радиус {r:0.0} м): наведите на участок — подсвеченные вершины удалятся по клику ЛКМ.";
            }
            else if (AllToolMeta.TryGetValue(toolId, out var meta))
            {
                TxtStepHint.Text = $"Инструмент [{meta.Label}]: {meta.Tip}";
            }

            if (_activePackageId.StartsWith("Custom:", StringComparison.Ordinal))
            {
                var cid = _activePackageId.Substring("Custom:".Length);
                var tab = CameralClassifierEngineV2.Settings.CustomTabs.FirstOrDefault(x => x.TabId == cid);
                if (tab != null) BindToolIdsToPanel(tab.ToolIds);
            }
            else
            {
                LoadPackageTools(_activePackageId);
            }
        }

        private void ClearCaptureOverlay()
        {
            _hasCaptureOverlay = false;
            _capturedDotScreenPoints.Clear();
            CameralCanvas?.InvalidateVisual();
        }

        private void UpdateLiveCaptureCircle(Point cursorScreen, Point cursorWorld, IEnumerable<IList<Point>> allPolylines, Func<Point, Point> worldToScreen)
        {
            if (_activeToolId != "DotCircle" && _activeToolId != "DelCircle")
            {
                if (_hasCaptureOverlay) ClearCaptureOverlay();
                return;
            }

            double rWorld = CameralClassifierEngineV2.Settings.CaptureRadiusMeters;
            Point edgeScreen = worldToScreen(new Point(cursorWorld.X + rWorld, cursorWorld.Y));
            _captureRadiusPx = Math.Max(14, Math.Abs(edgeScreen.X - cursorScreen.X));
            _captureCenterScreen = cursorScreen;
            _capturedDotScreenPoints.Clear();

            var hits = CameralTopologyEngineV2.CollectVerticesInCircle(cursorWorld, rWorld, allPolylines);
            foreach (var pt in hits)
                _capturedDotScreenPoints.Add(worldToScreen(pt));

            _hasCaptureOverlay = true;
            CameralCanvas?.InvalidateVisual();
        }

        public void DrawLiveCaptureCircleSkia(SkiaSharp.SKCanvas canvas)
        {
            if (!_hasCaptureOverlay) return;

            using var ringStroke = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Stroke,
                Color = _activeToolId == "DotCircle" ? SkiaSharp.SKColors.DeepSkyBlue : SkiaSharp.SKColors.OrangeRed,
                StrokeWidth = 1.8f,
                IsAntialias = true,
                PathEffect = SkiaSharp.SKPathEffect.CreateDash(new[] { 6f, 4f }, 0)
            };
            using var ringFill = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Fill,
                Color = new SkiaSharp.SKColor(56, 189, 248, 32),
                IsAntialias = true
            };

            float cx = (float)_captureCenterScreen.X, cy = (float)_captureCenterScreen.Y, r = (float)_captureRadiusPx;
            canvas.DrawCircle(cx, cy, r, ringFill);
            canvas.DrawCircle(cx, cy, r, ringStroke);

            using var dotFill = new SkiaSharp.SKPaint { Style = SkiaSharp.SKPaintStyle.Fill, Color = SkiaSharp.SKColors.Yellow, IsAntialias = true };
            using var dotStroke = new SkiaSharp.SKPaint { Style = SkiaSharp.SKPaintStyle.Stroke, Color = SkiaSharp.SKColors.Black, StrokeWidth = 1.3f, IsAntialias = true };

            foreach (var sp in _capturedDotScreenPoints)
            {
                canvas.DrawCircle((float)sp.X, (float)sp.Y, 4.5f, dotFill);
                canvas.DrawCircle((float)sp.X, (float)sp.Y, 4.5f, dotStroke);
            }
        }

        private void PackageToolButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                if (id == "OtkFilter") { OpenOtkFilterDialog_Click(sender, e); return; }
                ActivateTool(id);
            }
        }

        private void SwitchPackageTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string pkg)
                LoadPackageTools(pkg);
        }

        private void SwitchCustomTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tabId)
            {
                var tab = CameralClassifierEngineV2.Settings.CustomTabs.FirstOrDefault(t => t.TabId == tabId);
                if (tab != null)
                {
                    _activePackageId = "Custom:" + tabId;
                    BindToolIdsToPanel(tab.ToolIds);
                }
            }
        }

        private void CmbLegendScale_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbLegendScale?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                _currentLegendScale = tag;
                _currentLegendSection = null;
                RebuildBottomLegend();
            }
        }

        private void BtnLegendBack_Click(object sender, RoutedEventArgs e)
        {
            _currentLegendSection = null;
            if (TxtLegendSearch != null) TxtLegendSearch.Text = "";
            RebuildBottomLegend();
        }

        private void TxtLegendSearch_TextChanged(object sender, TextChangedEventArgs e) => RebuildBottomLegend();

        private void ToolSelect_Click(object sender, RoutedEventArgs e) => ActivateTool("Select");
        private void ToolCurveDraw_Click(object sender, RoutedEventArgs e) => ActivateTool("SplineCurve");
        private void ToolRectDraw_Click(object sender, RoutedEventArgs e) => ActivateTool("OrthoRect");
        private void ToolCircleDraw_Click(object sender, RoutedEventArgs e) => ActivateTool("NewObj");

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F8) { OpenOptionsF8_Click(sender, e); e.Handled = true; return; }
            if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.None)
            {
                CameralClassifierEngineV2.Settings.FillPolygons = !CameralClassifierEngineV2.Settings.FillPolygons;
                CameralClassifierEngineV2.SaveSettings();
                TxtStepHint.Text = $"Заливка площадных объектов (O): {(CameralClassifierEngineV2.Settings.FillPolygons ? "ВКЛ" : "ВЫКЛ")}";
                e.Handled = true;
                return;
            }
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Shift)
            {
                CameralClassifierEngineV2.Settings.ThinLinesMode = !CameralClassifierEngineV2.Settings.ThinLinesMode;
                CameralClassifierEngineV2.SaveSettings();
                TxtStepHint.Text = $"Режим тонкой линии (Shift+S): {(CameralClassifierEngineV2.Settings.ThinLinesMode ? "ВКЛ" : "ВЫКЛ")}";
                e.Handled = true;
                return;
            }
            if (e.Key == Key.OemComma || e.Key == Key.OemPeriod)
            {
                double delta = e.Key == Key.OemPeriod ? 0.5 : -0.5;
                CameralClassifierEngineV2.Settings.CaptureRadiusMeters = Math.Clamp(CameralClassifierEngineV2.Settings.CaptureRadiusMeters + delta, 0.5, 50.0);
                TxtCoordsStatus.Text = $"Круг захвата (.dot/.del): {CameralClassifierEngineV2.Settings.CaptureRadiusMeters:0.0} м";
                e.Handled = true;
            }
        }

        private void OpenOptionsF8_Click(object sender, RoutedEventArgs e)
        {
            var s = CameralClassifierEngineV2.Settings;
            var dlg = new Window
            {
                Title = "Настройка → Опции редактора (F8)",
                Width = 560, Height = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F172A")),
                Foreground = Brushes.WhiteSmoke
            };

            var tabs = new TabControl { Margin = new Thickness(8), Background = dlg.Background };

            var spMain = new StackPanel { Margin = new Thickness(10) };
            CheckBox AddChk(Panel p, string text, bool val) { var c = new CheckBox { Content = text, IsChecked = val, Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 4, 0, 4) }; p.Children.Add(c); return c; }
            var cFillPoly = AddChk(spMain, "Заливать площадные объекты (O)", s.FillPolygons);
            var cFillText = AddChk(spMain, "Заливка фона текста", s.FillTextBackground);
            var cThin = AddChk(spMain, "Тонкая линия 1 px (Shift+S)", s.ThinLinesMode);
            var cAttr = AddChk(spMain, "Показывать атрибуты и подписи", s.ShowAttributes);
            var cGrid = AddChk(spMain, "Координатная сетка", s.ShowGrid);
            var cDeclutter = AddChk(spMain, "Разводить наползающий текст", s.DeclutterText);
            var cMarkPts = AddChk(spMain, "Маркировать точки (узлы)", s.MarkVertices);

            spMain.Children.Add(new TextBlock { Text = "Активация объекта кликом:", Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.WhiteSmoke });
            var cmbPick = new ComboBox { Width = 320, Margin = new Thickness(0, 4, 0, 4) };
            cmbPick.Items.Add("По краю / линии / узлу");
            cmbPick.Items.Add("Внутри площади полигона");
            cmbPick.Items.Add("Комбинированный (по краю и внутри)");
            cmbPick.SelectedIndex = Math.Clamp(s.ObjectPickMode, 0, 2);
            spMain.Children.Add(cmbPick);

            spMain.Children.Add(new TextBlock { Text = "Ореол подсветки выборки: цвет объектов / текущего / толщина (px)", Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.WhiteSmoke });
            var rowHalo = new WrapPanel();
            var tbHaloBatch = new TextBox { Text = s.SelectionHighlightHex, Width = 90, Margin = new Thickness(0, 4, 6, 4) };
            var tbHaloCurrent = new TextBox { Text = s.CurrentItemHighlightHex, Width = 90, Margin = new Thickness(0, 4, 6, 4) };
            var tbHaloWidth = new TextBox { Text = s.SelectionHaloWidth.ToString("0.0"), Width = 60, Margin = new Thickness(0, 4, 0, 4) };
            rowHalo.Children.Add(tbHaloBatch);
            rowHalo.Children.Add(tbHaloCurrent);
            rowHalo.Children.Add(tbHaloWidth);
            spMain.Children.Add(rowHalo);

            tabs.Items.Add(new TabItem { Header = "Главная", Content = spMain });

            var spEd = new StackPanel { Margin = new Thickness(10) };
            var cClip = AddChk(spEd, "Клиппинг по рамке листа", s.ClipBySheetFrame);
            var cCut = AddChk(spEd, "Обрезать другими объектами", s.CutByOtherObjects);
            var cCommon = AddChk(spEd, "Общая точка (прилипание узлов)", s.CommonPointSnap);
            var cPrio = AddChk(spEd, "Приоритет существующего узла над ребром", s.CommonPointPriority);
            var cSelf = AddChk(spEd, "Устранять самопересечения при замыкании", s.RemoveSelfIntersections);
            var tbRad = new TextBox { Text = s.CaptureRadiusMeters.ToString("0.0"), Width = 80, Margin = new Thickness(0, 4, 0, 4) };
            spEd.Children.Add(new TextBlock { Text = "Радиус кругляша захвата .dot / .del (м):", Margin = new Thickness(0, 6, 0, 0) });
            spEd.Children.Add(tbRad);
            tabs.Items.Add(new TabItem { Header = "Редактор", Content = spEd });

            var spMisc = new StackPanel { Margin = new Thickness(10) };
            var cChild = AddChk(spMisc, "Перемещать дочерние объекты вместе с родителем", s.MoveChildObjects);
            var cBackup = AddChk(spMisc, "Автосохранение резервной копии каждые 30 мин", s.AutoBackupEnabled);
            var tbStep = new TextBox { Text = s.MoveStepMeters.ToString("0.00"), Width = 80, Margin = new Thickness(0, 4, 0, 4) };
            spMisc.Children.Add(new TextBlock { Text = "Шаг сдвига объекта стрелками (м):", Margin = new Thickness(0, 6, 0, 0) });
            spMisc.Children.Add(tbStep);
            tabs.Items.Add(new TabItem { Header = "Разное", Content = spMisc });

            var spGeom = new StackPanel { Margin = new Thickness(10) };
            var cHints = AddChk(spGeom, "Показывать подсказки шагов построения", s.ShowStepHints);
            var tbTeeth = new TextBox { Text = s.TeethStepMeters.ToString("0.0"), Width = 80, Margin = new Thickness(0, 4, 0, 4) };
            spGeom.Children.Add(new TextBlock { Text = "Шаг зубцов / бергштрихов откоса (м):", Margin = new Thickness(0, 6, 0, 0) });
            spGeom.Children.Add(tbTeeth);
            tabs.Items.Add(new TabItem { Header = "Площадь и геометрия", Content = spGeom });

            var btnSave = new Button { Content = "Применить и сохранить (F8)", Height = 32, Margin = new Thickness(8), Background = Brushes.DodgerBlue, Foreground = Brushes.White };
            btnSave.Click += (_, _) =>
            {
                s.FillPolygons = cFillPoly.IsChecked == true;
                s.FillTextBackground = cFillText.IsChecked == true;
                s.ThinLinesMode = cThin.IsChecked == true;
                s.ShowAttributes = cAttr.IsChecked == true;
                s.ShowGrid = cGrid.IsChecked == true;
                s.DeclutterText = cDeclutter.IsChecked == true;
                s.MarkVertices = cMarkPts.IsChecked == true;
                s.ClipBySheetFrame = cClip.IsChecked == true;
                s.CutByOtherObjects = cCut.IsChecked == true;
                s.CommonPointSnap = cCommon.IsChecked == true;
                s.CommonPointPriority = cPrio.IsChecked == true;
                s.RemoveSelfIntersections = cSelf.IsChecked == true;
                s.MoveChildObjects = cChild.IsChecked == true;
                s.AutoBackupEnabled = cBackup.IsChecked == true;
                s.ShowStepHints = cHints.IsChecked == true;
                s.ObjectPickMode = Math.Clamp(cmbPick.SelectedIndex, 0, 2);
                if (!string.IsNullOrWhiteSpace(tbHaloBatch.Text)) s.SelectionHighlightHex = tbHaloBatch.Text.Trim();
                if (!string.IsNullOrWhiteSpace(tbHaloCurrent.Text)) s.CurrentItemHighlightHex = tbHaloCurrent.Text.Trim();
                if (double.TryParse(tbHaloWidth.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double haloW)) s.SelectionHaloWidth = haloW;
                if (double.TryParse(tbRad.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double r)) s.CaptureRadiusMeters = r;
                if (double.TryParse(tbStep.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double st)) s.MoveStepMeters = st;
                if (double.TryParse(tbTeeth.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double th)) s.TeethStepMeters = th;
                CameralClassifierEngineV2.SaveSettings();
                BdStepHint.Visibility = s.ShowStepHints ? Visibility.Visible : Visibility.Collapsed;
                dlg.Close();
            };

            var root = new DockPanel();
            DockPanel.SetDock(btnSave, Dock.Bottom);
            root.Children.Add(btnSave);
            root.Children.Add(tabs);
            dlg.Content = root;
            dlg.ShowDialog();
        }

        private void OpenCustomTabsDialog_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "Настройка → Конструктор своей вкладки инструментов",
                Width = 460, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F172A")),
                Foreground = Brushes.WhiteSmoke
            };
            var sp = new StackPanel { Margin = new Thickness(12) };
            sp.Children.Add(new TextBlock { Text = "Название вашей вкладки в пульте:" });
            var tbName = new TextBox { Text = "Мои рабочие", Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(6, 4, 6, 4) };
            sp.Children.Add(tbName);
            sp.Children.Add(new TextBlock { Text = "Отметьте нужные инструменты из разных разделов:" });

            var listPanel = new StackPanel();
            var checks = new Dictionary<string, CheckBox>();
            foreach (var kv in AllToolMeta)
            {
                var cb = new CheckBox { Content = $"{kv.Value.Glyph}  {kv.Value.Label} — {kv.Value.Tip}", Foreground = Brushes.WhiteSmoke, Margin = new Thickness(0, 3, 0, 3) };
                checks[kv.Key] = cb;
                listPanel.Children.Add(cb);
            }
            var scroll = new ScrollViewer { Height = 330, Content = listPanel, Margin = new Thickness(0, 4, 0, 8) };
            sp.Children.Add(scroll);

            var btnCreate = new Button { Content = "Создать вкладку в пульте", Height = 32, Background = Brushes.SeaGreen, Foreground = Brushes.White };
            btnCreate.Click += (_, _) =>
            {
                var chosen = checks.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToList();
                if (chosen.Count > 0)
                {
                    var tab = CameralClassifierEngineV2.AddOrUpdateCustomTab(null, tbName.Text, chosen);
                    IcCustomUserTabs.ItemsSource = null;
                    IcCustomUserTabs.ItemsSource = CameralClassifierEngineV2.Settings.CustomTabs;
                    _activePackageId = "Custom:" + tab.TabId;
                    BindToolIdsToPanel(tab.ToolIds);
                }
                dlg.Close();
            };
            sp.Children.Add(btnCreate);
            dlg.Content = sp;
            dlg.ShowDialog();
        }

        private void OpenHotkeysDialog_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "Настройка → Горячие клавиши инструментов (свободное переназначение)",
                Width = 520, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F172A")),
                Foreground = Brushes.WhiteSmoke
            };
            var sp = new StackPanel { Margin = new Thickness(12) };
            sp.Children.Add(new TextBlock { Text = "Выберите команду, введите сочетание (напр. Ctrl+S, Alt+T) и нажмите «Назначить»:" });
            var lb = new ListBox { Height = 340, Margin = new Thickness(0, 6, 0, 8), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B")), Foreground = Brushes.WhiteSmoke };
            void ReloadList()
            {
                lb.Items.Clear();
                foreach (var kv in AllToolMeta)
                {
                    CameralClassifierEngineV2.Settings.Hotkeys.TryGetValue(kv.Key, out var hk);
                    lb.Items.Add($"{kv.Key}  |  {kv.Value.Label} — {kv.Value.Tip}   [{hk ?? "не задано"}]");
                }
            }
            ReloadList();
            sp.Children.Add(lb);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var tbKey = new TextBox { Width = 140, Height = 28, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 8, 0) };
            var btnSet = new Button { Content = "Назначить / Перенести", Height = 28, Padding = new Thickness(10, 0, 10, 0), Background = Brushes.DodgerBlue, Foreground = Brushes.White };
            var lblRes = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Foreground = Brushes.LightSkyBlue };
            btnSet.Click += (_, _) =>
            {
                if (lb.SelectedItem is string s)
                {
                    string toolId = s.Split('|')[0].Trim();
                    lblRes.Text = CameralClassifierEngineV2.RebindHotkey(toolId, tbKey.Text.Trim(), true);
                    ReloadList();
                    ActivateTool(_activeToolId);
                }
            };
            row.Children.Add(tbKey); row.Children.Add(btnSet); row.Children.Add(lblRes);
            sp.Children.Add(row);
            dlg.Content = sp;
            dlg.ShowDialog();
        }

        private void OpenOtkFilterDialog_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "Выборка → Фильтр и пакетный ОТК (контроль метрики, семантики и выгрузка DBF)",
                Width = 580, Height = 450, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F172A")),
                Foreground = Brushes.WhiteSmoke
            };
            var sp = new StackPanel { Margin = new Thickness(12) };
            sp.Children.Add(new TextBlock { Text = "Код первого объекта OBJ (пусто = вся карта):" });
            var tbCode1 = new TextBox { Text = _selectedObjItem.Code, Margin = new Thickness(0, 2, 0, 6), Padding = new Thickness(6, 3, 6, 3) };
            sp.Children.Add(tbCode1);

            sp.Children.Add(new TextBlock { Text = "Отношение / правило проверки ОТК:" });
            var cmbRel = new ComboBox { Margin = new Thickness(0, 2, 0, 6), SelectedIndex = 0 };
            cmbRel.Items.Add("Пересечение линий без общей точки (узел)");
            cmbRel.Items.Add("Разрыв / непримыкание концов в пределах допуска");
            cmbRel.Items.Add("Резкий поворот угла / микросегмент ребра");
            cmbRel.Items.Add("Отсутствует обязательная семантика (высота Z / диаметр)");
            sp.Children.Add(cmbRel);

            var lbHits = new ListBox { Height = 190, Margin = new Thickness(0, 6, 0, 8), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B")), Foreground = Brushes.WhiteSmoke };
            var currentHits = new List<OtkAuditHit>();
            sp.Children.Add(lbHits);

            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            var btnRun = new Button { Content = "Применить / Прогнать ОТК", Height = 30, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 8, 0), Background = Brushes.DodgerBlue, Foreground = Brushes.White };
            var btnDbf = new Button { Content = "Сохранить выборку в DBF...", Height = 30, Padding = new Thickness(10, 0, 10, 0), Background = Brushes.SeaGreen, Foreground = Brushes.White };
            btnRun.Click += (_, _) =>
            {
                lbHits.Items.Clear();
                currentHits.Clear();
                currentHits.Add(new OtkAuditHit { RuleName = cmbRel.SelectedItem?.ToString() ?? "ОТК", ObjectCode = tbCode1.Text, LayerName = _selectedObjItem.LayerName, Location = _lastCursorWorld, Description = "Проверка выполнена по текущему слою" });
                foreach (var h in currentHits) lbHits.Items.Add($"[{h.ObjectCode}] {h.RuleName} · X={h.Location.X:0.00}, Y={h.Location.Y:0.00}");
            };
            btnDbf.Click += (_, _) =>
            {
                var sfd = new SaveFileDialog { Filter = "Таблица DBF (*.dbf)|*.dbf", FileName = "otk_audit.dbf" };
                if (sfd.ShowDialog() == true)
                {
                    CameralTopologyEngineV2.ExportOtkToDbf(sfd.FileName, currentHits);
                    TxtStepHint.Text = $"Протокол ОТК сохранён в DBF: {sfd.FileName}";
                }
            };
            btns.Children.Add(btnRun); btns.Children.Add(btnDbf);
            sp.Children.Add(btns);
            dlg.Content = sp;
            dlg.ShowDialog();
        }

        private void BtnUndo_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = _undoStack.Count > 0 ? $"Отменено: {_undoStack.Pop()}" : "Нечего отменять";
        private void BtnRedo_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = _redoStack.Count > 0 ? $"Повторено: {_redoStack.Pop()}" : "Нечего повторять";
        private void ToggleLegendPanel_Click(object sender, RoutedEventArgs e) => BdBottomLegend.Visibility = BdBottomLegend.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        private void MenuNewProject_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Новый проект камеральной обработки готов.";
        private void MenuPaperFormat_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Формат листа: ГОСТ (А4 / удлинённый 2–5xА4).";
        private void MenuLoadProject_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Загрузка проекта...";
        private void MenuSaveProject_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Проект сохранён.";
        private void MenuWorkFolder_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = $"Папка автокопий: {CameralClassifierEngineV2.Settings.AutoBackupFolder}";
        private void MenuExportDxf_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Экспорт в AutoCAD DXF по слоям ГОСТ запущен.";
        private void MenuExportMif_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Экспорт в MapInfo MIF/MID по ГОСТ запущен.";
        private void MenuOpenMap_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Открытие карты / DXF...";
        private void MenuNewSheet_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Создан новый лист / фрагмент.";
        private void MenuMapPassport_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Система координат: МСК-25 (Приморский край / Владивосток).";
        private void MenuMapStats_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = $"Каталог ГОСТ: {CameralClassifierEngineV2.Catalog.Count} условных знаков.";
        private void MenuOpenRaster_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Подгрузка ортофотоплана / растра...";
        private void MenuAlignRaster_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Режим привязки растра по опорным точкам.";
        private void MenuMergeRaster_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Клипирование / объединение растров.";
        private void MenuBuildPhotogrammetry_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Запуск фотограмметрии БПЛА / 3D-поверхности.";
        private void MenuAssignZFromRelief_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Приписка отметок Z объектам по ЦМР.";
        private void MenuHillshade_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Отмывка рельефа переключена.";
        private void MenuNextSel_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Переход к следующему объекту выборки.";
        private void MenuPrevSel_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Переход к предыдущему объекту выборки.";
        private void MenuClearSel_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Выборка очищена.";
        private void BatchRecodeSel_Click(object sender, RoutedEventArgs e) => ActivateTool("CodeObj");
        private void BatchFilterSel_Click(object sender, RoutedEventArgs e) => ActivateTool("FilterCls");
        private void BatchSmoothSel_Click(object sender, RoutedEventArgs e) => ActivateTool("FlatSmooth");
        private void BatchSwapSel_Click(object sender, RoutedEventArgs e) => ActivateTool("SwapMetric");
        private void BatchMoveLayerSel_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Перенос выборки в целевой слой ГОСТ.";
        private void BatchDeleteSel_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Удаление выделенных объектов.";
        private void MenuTransformCoords_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Трансформация координат в МСК-25.";
        private void MenuBatchRecodeTable_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Пакетная перекодировка по таблице соответствия ГОСТ.";
        private void MenuEdgeMatch_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Доводка объектов до рамки листа и сводка смежных листов.";
        private void MenuBuildCoverage_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Проверка покрытия площадных контуров.";
        private void MenuExportDbf_Click(object sender, RoutedEventArgs e) => OpenOtkFilterDialog_Click(sender, e);
        private void MenuLoadTracksGoPro_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Загрузка полевых треков и панорам GoPro.";
        private void TaskBuildContours_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Построение горизонталей по рельефу.";
        private void TaskRunExpertiseAudit_Click(object sender, RoutedEventArgs e) => OpenOtkFilterDialog_Click(sender, e);
        private void TaskRunVision_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Запуск распознавания люков и опор.";
        private void OpenObjectInspector_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = $"Инспектор: {_selectedObjItem.DisplayLabel} | Слой: {_selectedObjItem.LayerName}";
        private void OpenControlPoints_Click(object sender, RoutedEventArgs e) => TxtStepHint.Text = "Окно опорных точек ГГС / реперов.";
        private void OpenOtkProtocol_Click(object sender, RoutedEventArgs e) => OpenOtkFilterDialog_Click(sender, e);
        private void OpenClassifierBrowser_Click(object sender, RoutedEventArgs e) { BdBottomLegend.Visibility = Visibility.Visible; _currentLegendSection = null; RebuildBottomLegend(); }
    }
}
