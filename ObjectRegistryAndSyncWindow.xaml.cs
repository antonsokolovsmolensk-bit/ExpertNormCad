using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ExpertNormCAD
{
    public partial class ObjectRegistryAndSyncWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly Action<CompanyObjectCard?>? _onObjectOpenedOrUpdated;
        private List<ObjectUpdateItem> _currentUpdates = new();
        private int _updatesRequestId;

        public ObjectRegistryAndSyncWindow(UnifiedProjectModel project, Action<CompanyObjectCard?>? onObjectOpenedOrUpdated = null)
        {
            InitializeComponent();
            _project = project;
            _onObjectOpenedOrUpdated = onObjectOpenedOrUpdated;

            ProjectAndSyncEngine.LoadObjectsRegistry();
            LstObjects.ItemsSource = ProjectAndSyncEngine.ObjectsRegistry;
            if (ProjectAndSyncEngine.ActiveObject != null)
                LstObjects.SelectedItem = ProjectAndSyncEngine.ActiveObject;
            else if (ProjectAndSyncEngine.ObjectsRegistry.Count > 0)
                LstObjects.SelectedIndex = 0;

            Loaded += async (_, _) => await LoadWellRevisionsAsync();
        }

        private async void LstObjects_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstObjects.SelectedItem is CompanyObjectCard card)
            {
                TbObjCode.Text = card.Code;
                TbObjName.Text = card.Name;
                TbServerFolder.Text = card.ServerFolderPath;
                await RefreshUpdatesForCardAsync(card);
            }
        }

        private async Task RefreshUpdatesForCardAsync(CompanyObjectCard card)
        {
            int requestId = ++_updatesRequestId;
            try
            {
                var updates = await Task.Run(() => ProjectAndSyncEngine.CheckForObjectUpdates(card, _project));
                if (requestId != _updatesRequestId || !ReferenceEquals(LstObjects.SelectedItem, card)) return;
                _currentUpdates = updates;
                LstUpdates.ItemsSource = _currentUpdates;
            }
            catch (Exception ex)
            {
                if (requestId != _updatesRequestId) return;
                _currentUpdates = new List<ObjectUpdateItem>();
                LstUpdates.ItemsSource = _currentUpdates;
                TbSeaPath.Text = "Ошибка проверки обновлений: " + ex.Message;
            }
        }

        private async Task LoadWellRevisionsAsync()
        {
            try
            {
                await Task.Run(() => ProjectAndSyncEngine.MatchWellsWithGoproVideos(_project));
                GridWells.ItemsSource = ProjectAndSyncEngine.WellRevisions.ToList();
            }
            catch (Exception ex)
            {
                GridWells.ItemsSource = new List<WellRevisionRecord>();
                TbSeaPath.Text = "Ревизия колодцев не загружена: " + ex.Message;
            }
        }

        private void BtnNewObject_Click(object sender, RoutedEventArgs e)
        {
            var card = new CompanyObjectCard
            {
                Code = $"ОБ-{ProjectAndSyncEngine.ObjectsRegistry.Count + 1:D2}",
                Name = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Новый объект ИГДИ" : _project.ProjectName,
                ServerFolderPath = AppSettingsManager.Current.FieldMediaRootFolder
            };
            ProjectAndSyncEngine.ObjectsRegistry.Add(card);
            ProjectAndSyncEngine.SaveObjectsRegistry();
            LstObjects.Items.Refresh();
            LstObjects.SelectedItem = card;
        }

        private async void BtnSaveObjectCard_Click(object sender, RoutedEventArgs e)
        {
            if (LstObjects.SelectedItem is not CompanyObjectCard card) return;
            card.Code = TbObjCode.Text.Trim();
            card.Name = TbObjName.Text.Trim();
            card.ServerFolderPath = TbServerFolder.Text.Trim();
            ProjectAndSyncEngine.SaveObjectsRegistry();
            LstObjects.Items.Refresh();
            await RefreshUpdatesForCardAsync(card);
        }

        private void BtnBrowseServerFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите рабочую папку объекта на сервере или ПК" };
            if (dlg.ShowDialog() == true)
                TbServerFolder.Text = dlg.FolderName;
        }

        private async void BtnOpenObject_Click(object sender, RoutedEventArgs e)
        {
            if (LstObjects.SelectedItem is not CompanyObjectCard card) return;
            ProjectAndSyncEngine.ActiveObject = card;
            _project.ObjectId = card.ObjectId;
            _project.ProjectName = $"[{card.Code}] {card.Name}";
            _onObjectOpenedOrUpdated?.Invoke(card);
            await RefreshUpdatesForCardAsync(card);
            MessageBox.Show($"Активный объект переключён: [{card.Code}] {card.Name}.\nВсе вкладки (Сети, Дороги, ЖБК, ПИР, Камералка) привязаны к этому объекту.", "Реестр объектов");
        }

        private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (LstObjects.SelectedItem is CompanyObjectCard card)
                await RefreshUpdatesForCardAsync(card);
        }

        private void BtnApplyUpdates_Click(object sender, RoutedEventArgs e)
        {
            var selected = _currentUpdates.Where(u => u.IsSelected && File.Exists(u.FullPath)).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Нет выбранных обновлений для загрузки.", "Центр обновлений");
                return;
            }

            var dxfs = selected.Where(u => u.FullPath.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) || u.FullPath.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)).Select(u => u.FullPath).ToList();
            if (dxfs.Count > 0)
                Parsers.UniversalFileImporter.ImportFiles(dxfs, _project, null);

            foreach (var vid in selected.Where(u => u.FullPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || u.FullPath.EndsWith(".360", StringComparison.OrdinalIgnoreCase)))
            {
                if (!FieldMediaEngine.LoadedWellVideos.Any(v => v.FilePath.Equals(vid.FullPath, StringComparison.OrdinalIgnoreCase)))
                    FieldMediaEngine.LoadedWellVideos.Add(new FieldMediaItem { FilePath = vid.FullPath, FileName = Path.GetFileName(vid.FullPath), MediaType = "ВидеоКолодца" });
            }

            if (LstObjects.SelectedItem is CompanyObjectCard card)
            {
                card.LastSyncedUtc = DateTime.UtcNow;
                ProjectAndSyncEngine.SaveObjectsRegistry();
            }

            ProjectAndSyncEngine.MatchWellsWithGoproVideos(_project);
            GridWells.Items.Refresh();
            _onObjectOpenedOrUpdated?.Invoke(ProjectAndSyncEngine.ActiveObject);
            MessageBox.Show($"Принято и загружено обновлений: {selected.Count} шт.", "Центр обновлений");
        }
        private void BtnOpenUpdateFolder_Click(object sender, RoutedEventArgs e)
        {
            if (LstUpdates.SelectedItem is ObjectUpdateItem item && !string.IsNullOrWhiteSpace(item.FullPath))
            {
                string? dir = Path.GetDirectoryName(item.FullPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }

        private void BtnPlayWellVideo_Click(object sender, RoutedEventArgs e)
        {
            if (GridWells.SelectedItem is not WellRevisionRecord rec)
            {
                MessageBox.Show("Выберите колодец в таблице ревизии.", "Ревизия колодцев");
                return;
            }
            if (string.IsNullOrWhiteSpace(rec.LinkedVideoPath) || !File.Exists(rec.LinkedVideoPath))
            {
                MessageBox.Show($"К колодцу {rec.WellId} пока не привязано видео GoPro.", "Ревизия колодцев");
                return;
            }
            Process.Start(new ProcessStartInfo(rec.LinkedVideoPath) { UseShellExecute = true });
        }

        // ================= СЕРВЕР SEAFILE (через VPN Pritunl) =================

        private string? _seaToken;
        private string _seaRepoId = string.Empty;
        private string _seaPath = "/";

        private async void BtnSeaConnect_Click(object sender, RoutedEventArgs e)
        {
            var cfg = AppSettingsManager.Current;
            if (string.IsNullOrWhiteSpace(cfg.ServerUrl) || string.IsNullOrWhiteSpace(cfg.ServerLogin))
            {
                MessageBox.Show("Укажите адрес сервера и логин в ⚙️ Настройках.", "Сервер Seafile");
                return;
            }

            string? pwd = PromptText("Сервер Seafile", $"Пароль для {cfg.ServerLogin}:", true);
            if (string.IsNullOrEmpty(pwd)) return;

            TbSeaPath.Text = "Подключение...";
            var res = await SeafileClient.LoginAsync(cfg.ServerUrl, cfg.ServerLogin, pwd);
            if (res.TwoFactorRequired)
            {
                string? otp = PromptText("Двухфакторный вход", "Код из Google Authenticator (6 цифр):", false);
                if (string.IsNullOrWhiteSpace(otp)) { TbSeaPath.Text = "/"; return; }
                res = await SeafileClient.LoginAsync(cfg.ServerUrl, cfg.ServerLogin, pwd, otp);
            }

            if (!res.Success || string.IsNullOrWhiteSpace(res.Token))
            {
                TbSeaPath.Text = "/";
                MessageBox.Show(res.Message, "Сервер Seafile — вход не выполнен");
                return;
            }

            _seaToken = res.Token;
            var (ok, msg, repos) = await SeafileClient.GetReposAsync(cfg.ServerUrl, _seaToken);
            if (!ok)
            {
                TbSeaPath.Text = "/";
                MessageBox.Show(msg, "Сервер Seafile");
                return;
            }

            CmbSeaLibs.ItemsSource = repos;
            CmbSeaLibs.DisplayMemberPath = "Name";
            TbSeaPath.Text = $"/  (библиотек: {repos.Count})";
            if (repos.Count > 0) CmbSeaLibs.SelectedIndex = 0;
        }

        private void CmbSeaLibs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbSeaLibs.SelectedItem is SeafileRepo repo)
            {
                _seaRepoId = repo.Id;
                _seaPath = "/";
                _ = LoadSeaDirAsync();
            }
        }

        private async Task LoadSeaDirAsync()
        {
            if (string.IsNullOrWhiteSpace(_seaToken) || string.IsNullOrWhiteSpace(_seaRepoId)) return;
            TbSeaPath.Text = _seaPath;

            var (ok, msg, entries) = await SeafileClient.ListDirAsync(
                AppSettingsManager.Current.ServerUrl, _seaToken, _seaRepoId, _seaPath);
            if (!ok)
            {
                MessageBox.Show(msg, "Сервер Seafile");
                return;
            }

            var view = new List<SeafileEntry>();
            if (_seaPath != "/") view.Add(new SeafileEntry { Type = "dir", Name = ".." });
            view.AddRange(entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name));
            LstSeaFiles.ItemsSource = view;
        }

        private void BtnSeaRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadSeaDirAsync();

        private void BtnSeaUp_Click(object sender, RoutedEventArgs e)
        {
            _seaPath = ParentPath(_seaPath);
            _ = LoadSeaDirAsync();
        }

        private void LstSeaFiles_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (LstSeaFiles.SelectedItem is not SeafileEntry entry) return;
            if (entry.IsDirectory)
            {
                _seaPath = entry.Name == ".." ? ParentPath(_seaPath) : CombinePath(_seaPath, entry.Name);
                _ = LoadSeaDirAsync();
            }
            else
            {
                _ = DownloadServerFilesAsync(new List<SeafileEntry> { entry });
            }
        }

        private async void BtnSeaDownload_Click(object sender, RoutedEventArgs e)
        {
            var selected = LstSeaFiles.SelectedItems.Cast<SeafileEntry>().Where(x => !x.IsDirectory).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show("Выберите файлы в списке сервера (папки скачивать нельзя).", "Сервер Seafile");
                return;
            }
            await DownloadServerFilesAsync(selected);
        }

        private async Task DownloadServerFilesAsync(List<SeafileEntry> files)
        {
            if (string.IsNullOrWhiteSpace(_seaToken)) return;

            string target;
            if (LstObjects.SelectedItem is CompanyObjectCard card &&
                !string.IsNullOrWhiteSpace(card.ServerFolderPath) && Directory.Exists(card.ServerFolderPath))
                target = card.ServerFolderPath;
            else
                target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ExpertNormCAD_Сервер");

            Directory.CreateDirectory(target);
            int okCount = 0;
            string lastError = string.Empty;

            foreach (var f in files)
            {
                string remote = CombinePath(_seaPath, f.Name);
                var (ok, msg, data) = await SeafileClient.DownloadFileAsync(
                    AppSettingsManager.Current.ServerUrl, _seaToken, _seaRepoId, remote);
                if (ok && data != null)
                {
                    await File.WriteAllBytesAsync(Path.Combine(target, f.Name), data);
                    okCount++;
                }
                else
                {
                    lastError = msg;
                }
            }

            string tail = okCount < files.Count && lastError.Length > 0 ? $"\nОшибка: {lastError}" : string.Empty;
            MessageBox.Show($"Скачано файлов: {okCount} из {files.Count}.\nПапка: {target}{tail}", "Сервер Seafile");
        }

        private static string CombinePath(string dir, string name)
        {
            string d = string.IsNullOrWhiteSpace(dir) ? "/" : dir.TrimEnd('/');
            return d.Length == 0 ? "/" + name : d + "/" + name;
        }

        private static string ParentPath(string path)
        {
            string p = (path ?? "/").TrimEnd('/');
            int idx = p.LastIndexOf('/');
            return idx <= 0 ? "/" : p[..idx];
        }

        /// <summary>Модальный ввод строки: пароль или одноразовый код.</summary>
        private string? PromptText(string title, string label, bool mask)
        {
            var dlg = new Window
            {
                Title = title,
                Width = 400,
                Height = 170,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(14) };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });

            var tb = new TextBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
            var pb = new PasswordBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
            sp.Children.Add(mask ? pb : tb);

            var btn = new Button
            {
                Content = "ОК",
                Padding = new Thickness(16, 5, 16, 5),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            btn.Click += (_, _) => dlg.DialogResult = true;
            sp.Children.Add(btn);

            dlg.Content = sp;
            dlg.Loaded += (_, _) => { if (mask) pb.Focus(); else tb.Focus(); };

            if (dlg.ShowDialog() != true) return null;
            return mask ? pb.Password : tb.Text.Trim();
        }

        private void BtnOpenTasksDispatch_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = $"📋 Задачи и отправка исполнителям — {_project.ProjectName}",
                Width = 1060,
                Height = 580,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(12) };

            var grid = new DataGrid
            {
                ItemsSource = _project.TaskAssignments,
                AutoGenerateColumns = false,
                CanUserAddRows = true,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 44, 59))
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "Раздел", Binding = new System.Windows.Data.Binding("SectionCode"), Width = 150 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Задача", Binding = new System.Windows.Data.Binding("TaskTitle"), Width = 280 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Исполнитель", Binding = new System.Windows.Data.Binding("AssigneeName"), Width = 200 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Телефон / E-mail", Binding = new System.Windows.Data.Binding("AssigneeEmail"), Width = 150 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Статус", Binding = new System.Windows.Data.Binding("Status"), Width = 130 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Примечание", Binding = new System.Windows.Data.Binding("MissingDataNote"), Width = 180 });

            var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            Button MakeBtn(string text, System.Windows.Media.Brush bg) => new()
            {
                Content = text,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 4),
                Background = bg,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold
            };

            var btnMax = MakeBtn("💬 Отправить в MAX (текст в буфер)", System.Windows.Media.Brushes.RoyalBlue);
            btnMax.Click += (_, _) =>
            {
                if (grid.SelectedItem is not ProjectTaskAssignment t) return;
                TaskDispatchEngine.SendViaMax(_project, t);
                t.Status = "Отправлено в MAX";
                grid.Items.Refresh();
            };

            var btnWa = MakeBtn("📱 Отправить в WhatsApp", System.Windows.Media.Brushes.SeaGreen);
            btnWa.Click += (_, _) =>
            {
                if (grid.SelectedItem is not ProjectTaskAssignment t) return;
                TaskDispatchEngine.SendViaWhatsApp(_project, t);
                t.Status = "Отправлено в WhatsApp";
                grid.Items.Refresh();
            };

            var btnMail = MakeBtn("✉️ Отправить по E-mail", System.Windows.Media.Brushes.SteelBlue);
            btnMail.Click += (_, _) =>
            {
                if (grid.SelectedItem is not ProjectTaskAssignment t) return;
                TaskDispatchEngine.SendViaEmail(_project, t);
                t.Status = "Отправлено по почте";
                grid.Items.Refresh();
            };

            var btnDocx = MakeBtn("📄 Письмо на бланке ООО «Интеркарто» (.docx)", System.Windows.Media.Brushes.DarkSlateBlue);
            btnDocx.Click += (_, _) =>
            {
                if (grid.SelectedItem is not ProjectTaskAssignment t) return;
                var save = new SaveFileDialog
                {
                    Title = "Сохранить официальное задание (.docx)",
                    Filter = "Документ Word (*.docx)|*.docx",
                    FileName = $"Задание_{t.SectionCode}_{DateTime.Now:yyyyMMdd}.docx"
                };
                if (save.ShowDialog() == true)
                {
                    TaskDispatchEngine.GenerateOfficialTaskDocx(save.FileName, _project, t);
                    Process.Start(new ProcessStartInfo(save.FileName) { UseShellExecute = true });
                }
            };

            bar.Children.Add(btnMax);
            bar.Children.Add(btnWa);
            bar.Children.Add(btnMail);
            bar.Children.Add(btnDocx);

            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(grid);
            dlg.Content = root;
            dlg.ShowDialog();
        }
    }
}
