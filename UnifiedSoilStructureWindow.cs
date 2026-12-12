using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class UnifiedSoilStructureWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly List<SoilProfileLayer> _soils;
        private readonly List<UnifiedStructureElement> _elements;
        private readonly DataGrid _gridSoils;
        private readonly DataGrid _gridElements;
        private readonly DataGrid _gridResults;
        private readonly TextBlock _txtSummary;
        private readonly ProgressBar _femProgress;
        private readonly Button _btnCancelFem;
        private CancellationTokenSource? _femCts;
        private bool _isFemBusy;

        public UnifiedSoilStructureWindow(UnifiedProjectModel project)
        {
            _project = project;
            Title = $"🏗 Единый расчёт: Конструкции ↔ Грунт — {_project.ProjectName}";
            Width = 1280;
            Height = 760;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.FromRgb(20, 24, 31));
            Foreground = Brushes.White;

            _soils = ProjectVolumeDataExtractor.ExtractSoilProfileFromProject(_project);
            _elements = ProjectVolumeDataExtractor.ExtractStructuresFromProject(_project);

            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.25, GridUnitType.Star) });

            var topBar = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            _txtSummary = new TextBlock
            {
                Text = "Загрузите тома ИГИ / РО5 / РО3 кнопкой «📂 Загрузить тома» или заполните таблицы.",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.LightSkyBlue,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };

            var btnLoad = MakeBtn("📂 Загрузить тома ИГИ / РО", Brushes.SteelBlue);
            btnLoad.Click += (_, _) => LoadVolumesFromDisk();

            var btnNets = MakeBtn("🛣 Дорога и Сети (ТКР)", Brushes.DarkCyan);
            btnNets.Click += (_, _) => ImportAndVerifyEngineeringNetworks();

            var btnHydro = MakeBtn("🌊 Гидрология / Размыв", Brushes.Teal);
            btnHydro.Click += (_, _) => OpenHydrologyDialog();

            var btnFem3D = MakeBtn("🧬 Встроенный 3D-МКЭ (Изополя)", Brushes.DarkMagenta);
            btnFem3D.Click += (_, _) => RunBuiltInFem3D(btnFem3D);

            _femProgress = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Width = 95,
                Height = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 6, 4),
                Foreground = Brushes.MediumOrchid,
                Background = new SolidColorBrush(Color.FromRgb(30, 36, 48))
            };
            _btnCancelFem = MakeBtn("⏹ Отмена", Brushes.DimGray);
            _btnCancelFem.IsEnabled = false;
            _btnCancelFem.Click += (_, _) => _femCts?.Cancel();

            var btnCalc = MakeBtn("🧮 Выполнить полный расчёт", Brushes.SeaGreen);
            btnCalc.Click += (_, _) => RecalculateAll();

            var btnBench = MakeBtn("🧪 Верификация", Brushes.Olive);
            btnBench.Click += (_, _) => RunFemBenchmark();

            var btnDocx = MakeBtn("📄 Записка Word (.docx)", Brushes.DarkSlateBlue);
            btnDocx.Click += (_, _) => ExportWordNote();

            var btnLira = MakeBtn("📤 Экспорт ЛИРА-САПР (.txt)", Brushes.RoyalBlue);
            btnLira.Click += (_, _) => ExportLira();

            var btnRebuttal = MakeBtn("🛡 Ответ экспертизе (.docx)", Brushes.DarkRed);
            btnRebuttal.Click += (_, _) => OpenExpertiseRebuttalWindow();

            var buttonsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            buttonsWrap.Children.Add(btnLoad);
            buttonsWrap.Children.Add(btnNets);
            buttonsWrap.Children.Add(btnHydro);
            buttonsWrap.Children.Add(btnFem3D);
            buttonsWrap.Children.Add(_femProgress);
            buttonsWrap.Children.Add(_btnCancelFem);
            buttonsWrap.Children.Add(btnCalc);
            buttonsWrap.Children.Add(btnBench);
            buttonsWrap.Children.Add(btnDocx);
            buttonsWrap.Children.Add(btnLira);
            buttonsWrap.Children.Add(btnRebuttal);

            topBar.Children.Add(_txtSummary);
            topBar.Children.Add(buttonsWrap);
            Grid.SetRow(topBar, 0);
            root.Children.Add(topBar);

            var midGrid = new Grid();
            midGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            midGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            midGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });

            _gridSoils = CreateDarkGrid(_soils, true);
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "Скважина", Binding = new Binding("BoreholeId"), Width = 72 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "ИГЭ", Binding = new Binding("IgeCode"), Width = 58 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "Грунт", Binding = new Binding("Name"), Width = 150 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "Z_верх", Binding = new Binding("TopDepthM"), Width = 58 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "Z_низ", Binding = new Binding("BottomDepthM"), Width = 58 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "γ, т/м³", Binding = new Binding("GammaDesign_TPerM3"), Width = 55 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "φ, °", Binding = new Binding("PhiDesign_Deg"), Width = 45 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "c, т/м²", Binding = new Binding("CohesionDesign_TPerM2"), Width = 55 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "E, МПа", Binding = new Binding("ModulusE_MPa"), Width = 55 });
            _gridSoils.Columns.Add(new DataGridTextColumn { Header = "Rc, МПа", Binding = new Binding("RockRc_MPa"), Width = 60 });
            Grid.SetColumn(_gridSoils, 0);
            midGrid.Children.Add(_gridSoils);

            _gridElements = CreateDarkGrid(_elements, true);
            _gridElements.Columns.Add(new DataGridCheckBoxColumn { Header = "Вкл", Binding = new Binding("IsIncluded"), Width = 40 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "Шифр", Binding = new Binding("Code"), Width = 65 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "Скважина", Binding = new Binding("BoreholeId"), Width = 72 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "Сооружение / Элемент", Binding = new Binding("Name"), Width = 185 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "B / Ø, м", Binding = new Binding("WidthM"), Width = 60 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "L / Hсв, м", Binding = new Binding("LengthM"), Width = 65 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "H / глуб, м", Binding = new Binding("BaseDepthM"), Width = 68 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "N, т", Binding = new Binding("VerticalLoad_Ton"), Width = 65 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "M, т·м", Binding = new Binding("Moment_TonM"), Width = 60 });
            _gridElements.Columns.Add(new DataGridTextColumn { Header = "Q, т", Binding = new Binding("HorizontalLoad_Ton"), Width = 55 });
            Grid.SetColumn(_gridElements, 2);
            midGrid.Children.Add(_gridElements);

            Grid.SetRow(midGrid, 1);
            root.Children.Add(midGrid);

            var resHeader = new TextBlock
            {
                Text = "ЕДИНАЯ СВОДНАЯ ВЕДОМОСТЬ ПРОВЕРОК «КОНСТРУКЦИИ ↔ ГРУНТ» (СП 22 / СП 24 / СП 35 / СП 63)",
                Foreground = Brushes.Gold,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 10, 0, 6)
            };
            Grid.SetRow(resHeader, 2);
            root.Children.Add(resHeader);

            _gridResults = CreateDarkGrid(null, false);
            _gridResults.LoadingRow += (_, args) =>
            {
                if (args.Row.Item is UnifiedInteractionResult r)
                {
                    args.Row.Foreground = r.UtilizationK > 1.0
                        ? new SolidColorBrush(Color.FromRgb(252, 165, 165))
                        : (r.UtilizationK >= 0.85
                            ? new SolidColorBrush(Color.FromRgb(253, 186, 116))
                            : new SolidColorBrush(Color.FromRgb(134, 239, 172)));
                }
            };
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Статус", Binding = new Binding("Status"), Width = 140 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "K_исп", Binding = new Binding("UtilizationK") { StringFormat = "{0:F3}" }, Width = 62 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Скв.", Binding = new Binding("BoreholeId"), Width = 65 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Направление", Binding = new Binding("Direction"), Width = 150 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Элемент", Binding = new Binding("ElementName"), Width = 180 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Проверка", Binding = new Binding("CheckTitle"), Width = 220 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Факт", Binding = new Binding("ActingValue"), Width = 70 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Предел", Binding = new Binding("LimitValue"), Width = 70 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Ед.", Binding = new Binding("Unit"), Width = 50 });
            _gridResults.Columns.Add(new DataGridTextColumn { Header = "Параметры расчёта", Binding = new Binding("FormulaDetails"), Width = 260 });

            Grid.SetRow(_gridResults, 3);
            root.Children.Add(_gridResults);

            Content = root;
            Loaded += (_, _) =>
            {
                if (_soils.Count > 0 && _elements.Count > 0)
                    RecalculateAll();
            };
        }

        private void ImportAndVerifyEngineeringNetworks()
        {
            var (auditRows, generatedStructures) = EngineeringNetworksAuditEngine.RunFullNetworksAndRoadAudit(_project);

            foreach (var st in generatedStructures)
            {
                if (!_elements.Any(e => e.Code == st.Code))
                    _elements.Add(st);
            }
            _gridElements.Items.Refresh();

            if (_soils.Count > 0)
                RecalculateAll();

            var reportText = string.Join("\n\n", auditRows.Where(r => !r.Status.StartsWith("🟢")).Select(r =>
                $"{r.Status} [{r.SectionCode}] {r.CheckTitle}\n" +
                $"  Норматив: {r.NormativeRef}\n" +
                $"  Детали:   {r.Details}"));

            MessageBox.Show(reportText, "🛣 Аудит дороги, ливневки и сетей (ТКР.АД / ЛК / НВК / СС)");
        }

        private void OpenHydrologyDialog()
        {
            var dlg = new Window
            {
                Title = "🌊 Гидрология, водопропускные трубы и сверка уровней (СП 35.13330 / ОДМ 218.2.082)",
                Width = 680,
                Height = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(20, 24, 31)),
                Foreground = Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(12) };

            var outBox = new TextBox
            {
                Height = 175,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Margin = new Thickness(0, 8, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(14, 18, 26)),
                Foreground = Brushes.LightCyan,
                Padding = new Thickness(8),
                Text = "Заполните исходные данные на нужной вкладке и нажмите кнопку расчёта."
            };
            DockPanel.SetDock(outBox, Dock.Bottom);
            root.Children.Add(outBox);

            TextBox AddBox(Panel parent, string lbl, string val = "")
            {
                var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 8) };
                sp.Children.Add(new TextBlock { Text = lbl, Foreground = Brushes.LightSkyBlue, FontSize = 11 });
                var tb = new TextBox
                {
                    Text = val,
                    Width = 135,
                    Padding = new Thickness(5, 3, 5, 3),
                    Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)),
                    Foreground = Brushes.White
                };
                sp.Children.Add(tb);
                parent.Children.Add(sp);
                return tb;
            }

            bool TryParseField(TextBox tb, out double v) =>
                double.TryParse((tb.Text ?? string.Empty).Replace(',', '.').Trim(),
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out v);

            var tabs = new TabControl { Background = new SolidColorBrush(Color.FromRgb(24, 29, 38)) };

            var tabBridge = new TabItem { Header = "🌊 Мост и русло (СП 35)", Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)), Foreground = Brushes.White };
            var pBridge = new StackPanel { Margin = new Thickness(10) };
            var wBridge = new WrapPanel();

            var hData = ProjectVolumeDataExtractor.ExtractFullHydrologyFields(_project);
            var tbRuvv = AddBox(wBridge, "Отметка РУВВ, м:", hData.RuvvM);
            var tbBot = AddBox(wBridge, "Отметка дна русла, м:", hData.BedZ);
            var tbQ = AddBox(wBridge, "Расход Q, м³/с:", hData.FlowQ);
            var tbW = AddBox(wBridge, "Ширина русла/отв., м:", hData.WidthM);
            var tbSlope = AddBox(wBridge, "Уклон русла i:", hData.SlopeI);
            var tbDeck = AddBox(wBridge, "Низ пролёта, м:", hData.DeckBottomZ);
            var tbPierW = AddBox(wBridge, "Ширина опоры, м:", "1.20");
            var tbIce = AddBox(wBridge, "Толщина льда, м:", "0.60");
            pBridge.Children.Add(wBridge);

            var chkRiprap = new CheckBox
            {
                Content = "Русло укреплено каменной наброской (подавление размыва по ОДМ 218.2.082)",
                Foreground = Brushes.LightGreen,
                Margin = new Thickness(0, 2, 0, 8)
            };
            pBridge.Children.Add(chkRiprap);

            HydrologyResult? lastHydro = null;
            var rowBridgeBtns = new StackPanel { Orientation = Orientation.Horizontal };
            var btnCalcBridge = MakeBtn("🧮 Рассчитать русло", Brushes.SeaGreen);
            btnCalcBridge.Click += (_, _) =>
            {
                if (!TryParseField(tbRuvv, out double ruvv) || !TryParseField(tbBot, out double bot) ||
                    !TryParseField(tbQ, out double q) || !TryParseField(tbW, out double w) ||
                    !TryParseField(tbSlope, out double sl) || !TryParseField(tbDeck, out double deck) ||
                    ruvv <= bot || q <= 0 || w <= 0 || deck <= 0)
                {
                    MessageBox.Show("Укажите корректные РУВВ (> дна), расход Q > 0, ширину > 0 и отметку низа пролёта > 0.", "Проверка данных");
                    return;
                }
                TryParseField(tbPierW, out double pw);
                TryParseField(tbIce, out double ice);
                lastHydro = BridgeCalcEngine.CheckHydrologyAndPierLoads(
                    ruvv, bot, q, w, sl, deck, pw > 0 ? pw : 1.2, ice >= 0 ? ice : 0.6,
                    isChannelReinforcedWithRiprap: chkRiprap.IsChecked == true);
                outBox.Text = lastHydro.Report;
            };

            var btnApplyPier = MakeBtn("📥 Передать размыв и нагрузки в опору МКЭ", Brushes.RoyalBlue);
            btnApplyPier.Click += (_, _) =>
            {
                if (lastHydro == null) btnCalcBridge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (lastHydro == null) return;

                var targetPier = (_gridElements.SelectedItem as UnifiedStructureElement)
                                 ?? _elements.FirstOrDefault(e => e.Kind == StructureElementType.BoredPilePier);
                if (targetPier == null)
                {
                    MessageBox.Show("В таблице сооружений нет опоры на БНС.", "Гидрология");
                    return;
                }
                BridgeCalcEngine.ApplyHydrologyToPierElement(targetPier, lastHydro);
                _gridElements.Items.Refresh();
                RecalculateAll();
                dlg.Close();
            };
            rowBridgeBtns.Children.Add(btnCalcBridge);
            rowBridgeBtns.Children.Add(btnApplyPier);
            pBridge.Children.Add(rowBridgeBtns);
            tabBridge.Content = pBridge;

            var tabPipe = new TabItem { Header = "⭕ Круглая труба" };
            var pPipe = new StackPanel { Margin = new Thickness(10) };
            var wPipe = new WrapPanel();
            var tbPipeD = AddBox(wPipe, "Диаметр трубы D, м:", hData.PipeD);
            var tbPipeQ = AddBox(wPipe, "Расчётный расход Q, м³/с:", hData.PipeQ);
            var tbPipeI = AddBox(wPipe, "Уклон лотка i:", hData.PipeI);
            var tbPipeN = AddBox(wPipe, "Шероховатость n:", "0.022");
            var tbPipeKe = AddBox(wPipe, "Коэф. оголовка ke:", "0.50");
            pPipe.Children.Add(wPipe);

            var btnCalcPipe = MakeBtn("🧮 Рассчитать трубу", Brushes.SeaGreen);
            btnCalcPipe.Click += (_, _) =>
            {
                if (!TryParseField(tbPipeD, out double d) || !TryParseField(tbPipeQ, out double q) ||
                    !TryParseField(tbPipeI, out double i) || d <= 0 || q <= 0 || i <= 0)
                {
                    MessageBox.Show("Укажите диаметр D > 0, расход Q > 0 и уклон i > 0.", "Проверка данных");
                    return;
                }
                TryParseField(tbPipeN, out double n);
                TryParseField(tbPipeKe, out double ke);
                var res = BridgeCalcEngine.CheckCircularCulvert(d, q, i, n > 0 ? n : 0.022, ke >= 0 ? ke : 0.5);
                outBox.Text = res.Report;
            };
            pPipe.Children.Add(btnCalcPipe);
            tabPipe.Content = pPipe;

            var tabVerify = new TabItem { Header = "⚖️ Сверка ИГМИ / РО" };
            var pVerify = new StackPanel { Margin = new Thickness(10) };
            var wVerify = new WrapPanel();
            var tbIgmiH = AddBox(wVerify, "РУВВ по ИГМИ (ось), м:", hData.RuvvM);
            var tbZin = AddBox(wVerify, "Лоток входа z_вх, м:", hData.InletZ);
            var tbBackH = AddBox(wVerify, "Подпор на входе H, м:", hData.BackwaterH);
            var tbZout = AddBox(wVerify, "Лоток выхода z_вых, м:", hData.OutletZ);
            var tbTailH = AddBox(wVerify, "Глубина выхода h_нб, м:", hData.TailwaterH);
            pVerify.Children.Add(wVerify);

            var btnCompare = MakeBtn("⚖️ Сверить уровни воды", Brushes.DarkOrange);
            btnCompare.Click += (_, _) =>
            {
                if (!TryParseField(tbIgmiH, out double hIgmi) || !TryParseField(tbZin, out double zin) ||
                    !TryParseField(tbBackH, out double bh) || !TryParseField(tbZout, out double zout) ||
                    !TryParseField(tbTailH, out double th))
                {
                    MessageBox.Show("Заполните все 5 отметок/глубин для сверки бьефов.", "Проверка данных");
                    return;
                }
                outBox.Text = BridgeCalcEngine.CompareIgmiAndHydrologyLevels(hIgmi, zin, bh, zout, th);
            };
            pVerify.Children.Add(btnCompare);
            tabVerify.Content = pVerify;

            tabs.Items.Add(tabBridge);
            tabs.Items.Add(tabPipe);
            tabs.Items.Add(tabVerify);

            root.Children.Add(tabs);
            dlg.Content = root;
            dlg.ShowDialog();
        }
        private void LoadVolumesFromDisk()
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выберите отчёты ИГИ, РО5, РО3 или таблицы нагрузок (PDF, DOCX, XLSX)",
                Multiselect = true,
                Filter = "Документы проекта|*.pdf;*.docx;*.xlsx;*.csv;*.txt|Все файлы|*.*"
            };
            if (dlg.ShowDialog() != true) return;

            var selectedNames = new HashSet<string>(
                dlg.FileNames.Select(System.IO.Path.GetFileName),
                StringComparer.OrdinalIgnoreCase);

            _project.SourceFiles.RemoveAll(f => selectedNames.Contains(f.FileName));
            _project.ReportSections.RemoveAll(s => selectedNames.Contains(s.SourceFile));

            Parsers.UniversalFileImporter.ImportFiles(dlg.FileNames, _project, null);
            ProjectVolumeDataExtractor.PopulateProjectTablesFromReports(_project);

            _soils.Clear();
            _soils.AddRange(ProjectVolumeDataExtractor.ExtractSoilProfileFromProject(_project));
            _gridSoils.Items.Refresh();
            _elements.Clear();
            _elements.AddRange(ProjectVolumeDataExtractor.ExtractStructuresFromProject(_project));
            _gridElements.Items.Refresh();

            if (_soils.Count > 0 && _elements.Count > 0)
                RecalculateAll();
            else
                _txtSummary.Text = $"Перечитано томов: {dlg.FileNames.Length} | Извлечено слоёв ИГЭ: {_soils.Count}, конструкций: {_elements.Count}.";
        }

        private async void RecalculateAll()
        {
            try
            {
                _txtSummary.Text = "⏳ Выполняется полный расчёт «Конструкции ↔ Грунт»...";
                var soilsSnap = _soils.ToList();
                var elemsSnap = _elements.ToList();
                var summary = await System.Threading.Tasks.Task.Run(() => UnifiedSoilStructureEngine.CalculateAll(soilsSnap, elemsSnap));
                _gridResults.ItemsSource = null;
                _gridResults.ItemsSource = summary.Rows;
                if (summary.Rows.Count == 0 && summary.Warnings.Count > 0)
                {
                    _txtSummary.Text = "⚠️ Расчёт не выполнен: " + string.Join(" | ", summary.Warnings.Take(3));
                }
                else
                {
                    ExpertNormCAD.Core.UiSound.PlayDone();
                _txtSummary.Text = $"✅ Расчёт выполнен ({DateTime.Now:HH:mm:ss}) | Проверено: {summary.Rows.Count} | 🔴 Превышение: {summary.CriticalCount} | " +
                                       $"🟠 На грани (K≥0.85): {summary.BorderlineCount} | C1={summary.AvgSubgradeC1_KnM3:N0} кН/м³, C2={summary.AvgSubgradeC2_KnM:N0} кН/м";
                    if (summary.Warnings.Count > 0)
                        _txtSummary.Text += " | ⚠ " + string.Join(" | ", summary.Warnings.Take(2));
                }
            }
            catch (Exception ex)
            {
                _txtSummary.Text = "⚠️ Ошибка расчёта: " + ex.Message;
                MessageBox.Show(ex.Message, "Ошибка расчёта");
            }
        }

        private async void RunBuiltInFem3D(Button btnFem3D)
        {
            if (_femCts != null) return;
            try
            {
                btnFem3D.IsEnabled = false;
                _btnCancelFem.IsEnabled = true;
                _femProgress.Value = 5;
                _femCts = new System.Threading.CancellationTokenSource();
                var ct = _femCts.Token;

                var soilsSnap = _soils.ToList();
                var elemsSnap = _elements.ToList();
                string title = _project.ProjectName;
                var prog = new Progress<int>(p => _femProgress.Value = p);

                var model = await System.Threading.Tasks.Task.Run(() =>
                {
                    var m = BuiltInFemSolver.BuildModelFromProject(title, soilsSnap, elemsSnap);
                    ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("3D-МКЭ",
                        $"Модель построена: узлов {m.Nodes.Count}, стержней {m.Bars.Count}, пластин {m.Plates.Count}. Запуск решения…");

                    BuiltInFemSolver.Solve(m, elemsSnap, prog, ct);

                    ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("3D-МКЭ",
                        $"Решение завершено за {m.SolveTimeMs:F0} мс, макс. перемещение {m.MaxDisplacementMm:F2} мм");
                    return m;
                }, ct);

                _femProgress.Value = 100;
                _txtSummary.Text = $"🧬 3D-МКЭ завершён ({model.SolveTimeMs:F0} мс): узлов {model.Nodes.Count}, стержней {model.Bars.Count}, пластин {model.Plates.Count} | Макс. перемещение: {model.MaxDisplacementMm:F2} мм | Макс. момент: {model.MaxMoment_TonM:F3} т·м";

                var femWin = new Window
                {
                    Title = $"3D-МКЭ Изополя перемещений и усилий — {title}",
                    Width = 1120,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    Background = new SolidColorBrush(Color.FromRgb(14, 18, 26))
                };

                var layout = new Grid();
                layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                SkiaSharp.SKImage? cachedFrame = null;
                int cachedW = 0, cachedH = 0;
                double yawDeg = 35.0, pitchDeg = 28.0, zoom = 1.0;

                var skEl = new SkiaSharp.Views.WPF.SKElement();
                var renderOptions = new BuiltInFemSolver.FemRenderOptions();

                void RefreshFrame()
                {
                    cachedFrame?.Dispose();
                    cachedFrame = null;
                    skEl.InvalidateVisual();
                }

                skEl.PaintSurface += (_, args) =>
                {
                    int w = args.Info.Width, h = args.Info.Height;
                    if (cachedFrame == null || cachedW != w || cachedH != h)
                    {
                        cachedFrame?.Dispose();
                        using var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(Math.Max(1, w), Math.Max(1, h)));
                        renderOptions.YawDeg = yawDeg;
                        renderOptions.PitchDeg = pitchDeg;
                        renderOptions.Zoom = zoom;
                        BuiltInFemSolver.RenderFemIsofields(surf.Canvas, w, h, model, renderOptions);
                        cachedFrame = surf.Snapshot();
                        cachedW = w;
                        cachedH = h;
                    }
                    args.Surface.Canvas.DrawImage(cachedFrame, 0, 0);
                };

                // Вращение сцены мышью и масштаб колесом — без пересчёта МКЭ.
                System.Windows.Point dragStart = default;
                bool dragging = false;
                skEl.MouseLeftButtonDown += (_, me) =>
                {
                    dragging = true;
                    dragStart = me.GetPosition(skEl);
                    skEl.CaptureMouse();
                };
                skEl.MouseLeftButtonUp += (_, _) =>
                {
                    dragging = false;
                    skEl.ReleaseMouseCapture();
                };
                skEl.MouseMove += (_, me) =>
                {
                    if (!dragging) return;
                    var pos = me.GetPosition(skEl);
                    yawDeg += (pos.X - dragStart.X) * 0.45;
                    pitchDeg = Math.Clamp(pitchDeg - (pos.Y - dragStart.Y) * 0.35, -80, 80);
                    dragStart = pos;
                    RefreshFrame();
                };
                skEl.MouseWheel += (_, me) =>
                {
                    zoom = Math.Clamp(zoom * (me.Delta > 0 ? 1.1 : 0.9), 0.35, 4.0);
                    RefreshFrame();
                };

                Grid.SetRow(skEl, 1);
                layout.Children.Add(skEl);

                var toolbar = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(20, 27, 38)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(10, 6, 10, 6)
                };
                var tbPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

                var cmbField = new ComboBox { Width = 170, Margin = new Thickness(0, 0, 10, 0) };
                cmbField.Items.Add("Осадка Z, мм");
                cmbField.Items.Add("Момент M, т·м/м");
                cmbField.SelectedIndex = 0;
                cmbField.SelectionChanged += (_, _) =>
                {
                    renderOptions.Field = cmbField.SelectedIndex == 1
                        ? BuiltInFemSolver.FemFieldKind.Moment
                        : BuiltInFemSolver.FemFieldKind.Settlement;
                    RefreshFrame();
                };
                tbPanel.Children.Add(cmbField);

                CheckBox MakeChk(string text, bool isChecked, Action<bool> onChanged)
                {
                    var cb = new CheckBox
                    {
                        Content = text,
                        IsChecked = isChecked,
                        Foreground = Brushes.White,
                        Margin = new Thickness(0, 0, 12, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    cb.Checked += (_, _) => { onChanged(true); RefreshFrame(); };
                    cb.Unchecked += (_, _) => { onChanged(false); RefreshFrame(); };
                    return cb;
                }

                tbPanel.Children.Add(MakeChk("Пластины", true, v => renderOptions.ShowPlates = v));
                tbPanel.Children.Add(MakeChk("Стержни", true, v => renderOptions.ShowBars = v));
                tbPanel.Children.Add(MakeChk("Деформации", true, v => renderOptions.ShowDeformed = v));
                tbPanel.Children.Add(MakeChk("Оси", true, v => renderOptions.ShowAxes = v));
                tbPanel.Children.Add(MakeChk("Легенда", true, v => renderOptions.ShowLegend = v));
                tbPanel.Children.Add(new TextBlock
                {
                    Text = "ЛКМ — поворот · колесо — масштаб",
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0)
                });
                toolbar.Child = tbPanel;
                Grid.SetRow(toolbar, 0);
                layout.Children.Add(toolbar);

                femWin.Closed += (_, _) => cachedFrame?.Dispose();

                string rcSummaryText = model.ConcreteChecks.Count > 0
                    ? string.Join("  |  ", model.ConcreteChecks.Select(c => $"{c.Title}: K_исп={c.UtilizationK:F3} ({c.Status})"))
                    : $"Стержней: {model.Bars.Count}, Пластин: {model.Plates.Count}, Макс. перемещение: {model.MaxDisplacementMm:F2} мм, Макс. момент: {model.MaxMoment_TonM:F3} т·м";

                var footerBorder = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(20, 27, 38)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Padding = new Thickness(12, 8, 12, 8)
                };
                footerBorder.Child = new TextBlock
                {
                    Text = "📋 Сводка проверок сечений ЖБК (СП 63.13330.2018): " + rcSummaryText,
                    Foreground = Brushes.LightCyan,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetRow(footerBorder, 2);
                layout.Children.Add(footerBorder);

                femWin.Content = layout;
                femWin.Show();
            }
            catch (OperationCanceledException)
            {
                _txtSummary.Text = "⏹ Расчёт 3D-МКЭ отменён пользователем.";
            }
            catch (Exception ex)
            {
                try
                {
                    ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("3D-МКЭ",
                        $"ОШИБКА: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                }
                catch { }

                _txtSummary.Text = "⚠️ Ошибка 3D-МКЭ: " + ex.Message;
                MessageBox.Show(ex.Message, "Ошибка 3D-МКЭ");
            }
            finally
            {
                _femCts?.Dispose();
                _femCts = null;
                btnFem3D.IsEnabled = true;
                _btnCancelFem.IsEnabled = false;
            }
        }

        private void RunFemBenchmark()
        {
            try
            {
                var report = BuiltInFemSolver.RunAnalyticalBenchmark();
                MessageBox.Show(report, "Верификация 3D-МКЭ");
                _txtSummary.Text = "Верификация выполнена: консольный стержень + плита Навье.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Ошибка верификации");
            }
        }

        private void OpenExpertiseRebuttalWindow()
        {
            var dlgOpen = new OpenFileDialog
            {
                Title = "Загрузите перечень замечаний экспертизы (Word, Excel, PDF или TXT)",
                Filter = "Документы с замечаниями|*.docx;*.xlsx;*.pdf;*.txt|Все файлы|*.*"
            };
            if (dlgOpen.ShowDialog() != true) return;

            UnifiedCalculationSummary? summary = null;
            try
            {
                if (_soils.Count > 0 && _elements.Count > 0)
                    summary = UnifiedSoilStructureEngine.CalculateAll(_soils, _elements);
            }
            catch { }

            var remarks = ExpertiseRebuttalEngine.AnalyzeExpertRemarksFile(dlgOpen.FileName, _project, summary);

            var win = new Window
            {
                Title = $"🛡 Анализ замечаний экспертизы и Паспорта узлов — {_project.ProjectName}",
                Width = 1160,
                Height = 680,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(20, 24, 31)),
                Foreground = Brushes.White
            };

            var dock = new DockPanel { Margin = new Thickness(12) };

            var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var infoTxt = new TextBlock
            {
                Text = $"Разобрано замечаний: {remarks.Count} | 🟢 Доказано расчётами/ПД: {remarks.Count(r => r.Verdict == RebuttalVerdict.DisagreeProven)} | " +
                       $"🟠 Принято к правке: {remarks.Count(r => r.Verdict == RebuttalVerdict.AgreeNeedsFix)}",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.LightSkyBlue,
                VerticalAlignment = VerticalAlignment.Center
            };

            var btnExport = MakeBtn("📄 Выгрузить ответы + Паспорта узлов (.docx)", Brushes.SeaGreen);
            btnExport.Click += (_, _) =>
            {
                var save = new SaveFileDialog
                {
                    Title = "Сохранить ответы на замечания и паспорта узлов (.docx)",
                    Filter = "Документ Word (*.docx)|*.docx",
                    FileName = $"Ответы_экспертизе_и_Паспорта_узлов_{DateTime.Now:yyyyMMdd}.docx"
                };
                if (save.ShowDialog() != true) return;
                ExpertiseRebuttalEngine.ExportRebuttalAndPassportsDocx(save.FileName, _project, remarks, summary);
                Process.Start(new ProcessStartInfo(save.FileName) { UseShellExecute = true });
            };
            DockPanel.SetDock(btnExport, Dock.Right);
            topBar.Children.Add(btnExport);
            topBar.Children.Add(infoTxt);
            DockPanel.SetDock(topBar, Dock.Top);
            dock.Children.Add(topBar);

            var grid = CreateDarkGrid(remarks, false);
            grid.LoadingRow += (_, args) =>
            {
                if (args.Row.Item is ExpertRemarkItem it)
                {
                    args.Row.Foreground = it.Verdict == RebuttalVerdict.DisagreeProven
                        ? new SolidColorBrush(Color.FromRgb(134, 239, 172))
                        : (it.Verdict == RebuttalVerdict.AgreeNeedsFix
                            ? new SolidColorBrush(Color.FromRgb(253, 186, 116))
                            : Brushes.White);
                }
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "№", Binding = new Binding("RemarkNumber"), Width = 55 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Вердикт программы", Binding = new Binding("VerdictLabel"), Width = 230 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Замечание эксперта", Binding = new Binding("ExpertText"), Width = 310 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Узел / Том ПД", Binding = new Binding("MatchedNodeOrVolume"), Width = 190 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Проект ответа и доказательная база", Binding = new Binding("ProposedResponseText"), Width = 340 });

            dock.Children.Add(grid);
            win.Content = dock;
            win.Show();
        }

        private void ExportWordNote()
        {
            try
            {
                var summary = UnifiedSoilStructureEngine.CalculateAll(_soils, _elements);
                var dlg = new SaveFileDialog
                {
                    Title = "Сохранить расчётную записку в Word (.docx)",
                    Filter = "Документ Word (*.docx)|*.docx",
                    FileName = $"Расчетная_записка_Конструкции_Грунт_{DateTime.Now:yyyyMMdd}.docx"
                };
                if (dlg.ShowDialog() != true) return;
                UnifiedSoilStructureEngine.ExportCalculationNoteToDocx(dlg.FileName, _project, _soils, summary);
                Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Экспорт в Word");
            }
        }

        private void ExportLira()
        {
            try
            {
                var summary = UnifiedSoilStructureEngine.CalculateAll(_soils, _elements);
                var dlg = new SaveFileDialog
                {
                    Title = "Сохранить единую схему для ЛИРА-САПР (.txt)",
                    Filter = "ЛИРА-САПР текстовый файл (*.txt)|*.txt",
                    FileName = $"LIRA_Unified_{DateTime.Now:yyyyMMdd}.txt"
                };
                if (dlg.ShowDialog() != true) return;
                UnifiedSoilStructureEngine.ExportUnifiedLiraTxt(dlg.FileName, _project.ProjectName, _soils, _elements, summary);
                MessageBox.Show($"Схема для ЛИРА-САПР сохранена:\n{dlg.FileName}", "Экспорт в ЛИРА-САПР");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Экспорт в ЛИРА-САПР");
            }
        }

        private static Button MakeBtn(string text, Brush bg) => new()
        {
            Content = text,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 4),
            FontSize = 11.5,
            Background = bg,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold
        };

        private static DataGrid CreateDarkGrid(object? itemsSource, bool canAddRows)
        {
            var headerStyle = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
            headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(30, 41, 59))));
            headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(147, 197, 253))));
            headerStyle.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.Bold));
            headerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 5, 6, 5)));
            headerStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(51, 65, 85))));
            headerStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));

            return new DataGrid
            {
                ItemsSource = itemsSource as System.Collections.IEnumerable,
                AutoGenerateColumns = false,
                CanUserAddRows = canAddRows,
                ColumnHeaderStyle = headerStyle,
                Background = new SolidColorBrush(Color.FromRgb(28, 34, 46)),
                Foreground = Brushes.White,
                RowBackground = new SolidColorBrush(Color.FromRgb(28, 34, 46)),
                AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(35, 42, 56)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
        }
    }
}
