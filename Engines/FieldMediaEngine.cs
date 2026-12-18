using ExpertNormCAD.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    public sealed class FieldMediaItem
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string MediaType { get; set; } = "GoPro"; // "БПЛА", "GoPro" или "ВидеоКолодца"
        public string SurveySessionId { get; set; } = string.Empty;
        public string SurveyTitle { get; set; } = string.Empty;
        public double Lat { get; set; }
        public double Lon { get; set; }
        // Старые записи каталога содержали только кадры с GPS, поэтому true — безопасное значение по умолчанию.
        public bool HasCoordinates { get; set; } = true;
        public double MskX { get; set; }
        public double MskY { get; set; }
        public double AltitudeM { get; set; }
        public double HeadingDeg { get; set; }
        public DateTime CapturedAt { get; set; }
    }

    public sealed class SurveySessionRecord
    {
        public string SessionId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public DateTime SurveyTime { get; set; }
        public string FolderPath { get; set; } = string.Empty;
        public List<string> DxfFiles { get; set; } = new();
        public List<string> TabletFiles { get; set; } = new(); // DWG/DXF/MIF/TAB для пространственного индекса планшетов
        public List<string> VideoFiles { get; set; } = new();
        // Исходные журналы и GNSS-данные полёта (DJI TXT, GeoScan UBX/JPS/TPS, RINEX OBS/NAV и др.).
        public List<string> FlightDataFiles { get; set; } = new();
        public bool FlightFilesIndexed { get; set; }
        // Версионируем обнаружение исходных CAD-съёмок отдельно от полётных файлов.
        // Старые JSON-записи без этого флага однократно перечитываются, чтобы добавить DWG.
        public bool CadFilesIndexed { get; set; }
        public int DronePhotosCount { get; set; }
        public int GroundPhotosCount { get; set; }
        public double CenterE { get; set; }
        public double CenterN { get; set; }
    }

    public static class FieldMediaEngine
    {
        public static HashSet<string> ExcludedMediaFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsMediaFolderEnabled(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
            return !ExcludedMediaFolders.Contains(dir);
        }

        // Коллекции заменяются целиком после фонового сканирования: UI/отрисовка
        // продолжает читать предыдущий неизменяемый снимок, а не список в процессе Clear/Add.
        public static List<FieldMediaItem> LoadedMedia { get; private set; } = new();
        // Фото без GPS доступны для ручной расстановки по треку, но не рисуются как точки (0,0).
        public static List<FieldMediaItem> LoadedUnlocatedMedia { get; private set; } = new();
        public static IEnumerable<FieldMediaItem> AllLoadedMedia => LoadedMedia.Concat(LoadedUnlocatedMedia);

        /// <summary>Путь к текущему выбранному/открытому кадру (подсвечивается красным на плане).</summary>
        public static string? ActiveSelectedMediaPath { get; set; }

        /// <summary>Дата выезда активного кадра (все кадры этого дня подсвечиваются на плане).</summary>
        public static DateTime? ActiveSelectedSurveyDate { get; set; }

        public static void SetActiveMediaSelection(string? filePath, DateTime? capturedAtUtc)
        {
            ActiveSelectedMediaPath = filePath;
            ActiveSelectedSurveyDate = (capturedAtUtc.HasValue && capturedAtUtc.Value > DateTime.MinValue)
                ? capturedAtUtc.Value.ToLocalTime().Date
                : null;
        }
        public static List<FieldMediaItem> LoadedWellVideos { get; private set; } = new();
        public static List<SurveySessionRecord> DatabaseSessions { get; private set; } = new();
        public static (double ShiftE, double ShiftN) GpsOffsetMsk25
        {
            get => (GeoAndRasterEngine.MskParams.FieldMediaShiftE, GeoAndRasterEngine.MskParams.FieldMediaShiftN);
            set
            {
                GeoAndRasterEngine.MskParams.FieldMediaShiftE = value.ShiftE;
                GeoAndRasterEngine.MskParams.FieldMediaShiftN = value.ShiftN;
                GeoAndRasterEngine.SaveMskParams(GeoAndRasterEngine.MskParams);
            }
        }

        /// <summary>Сдвиг всей загруженной съёмки объекта (исходные файлы не меняются).</summary>
        public static void ApplyLocalObjectMediaShift(double dE, double dN, UnifiedProjectModel project)
        {
            var cur = GpsOffsetMsk25;
            GpsOffsetMsk25 = (cur.ShiftE + dE, cur.ShiftN + dN);

            // Панорамы 360° хранят абсолютные MskE/MskN и рисуются без GpsOffsetMsk25 —
            // двигаем их вместе с остальной съёмкой. DXF/DWG не затрагиваются никогда.
            foreach (var p in GroundMediaEngine.Panoramas)
            {
                p.MskE += dE;
                p.MskN += dN;
            }

            GroundMediaEngine.RefreshMsk25AndStationing(project);
        }

        public static string GetUnifiedDatabaseRoot()
        {
            string root = AppSettingsManager.Current.FieldMediaRootFolder;
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ExpertNormCAD_ЕдинаяБазаСъемок");
                AppSettingsManager.Current.FieldMediaRootFolder = root;
                AppSettingsManager.Save();
            }
            Directory.CreateDirectory(root);
            return root;
        }

        /// <summary>
        /// Быстрое инкрементальное сканирование дисков (проверяет только свежие папки, игнорируя кэш и мелкие файлы < 300 КБ),
        /// индексирует фото БПЛА/GoPro, видео GoPro (.mp4/.360) и полевые DXF, затем фильтрует строго по границам открытого объекта.
        /// </summary>
        public static volatile bool CancelScanRequested;

        private static FileSystemWatcher? _mediaRootWatcher;
        private static System.Threading.Timer? _watcherDebounceTimer;
        private static string _lastWatcherFolder = string.Empty;

        /// <summary>
        /// Фоновое слежение за корневой папкой съёмок: при появлении новых файлов
        /// (.360, .insp, .insv, .jpg, .mp4) через 3 секунды запускается доиндексация.
        /// </summary>
        public static void EnsureBackgroundMediaWatcher(UnifiedProjectModel project, Action? onUpdated = null)
        {
            string root = GetUnifiedDatabaseRoot();
            if (_mediaRootWatcher != null &&
                string.Equals(_mediaRootWatcher.Path, root, StringComparison.OrdinalIgnoreCase))
                return;

            _mediaRootWatcher?.Dispose();

            try
            {
                _mediaRootWatcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true
                };
            }
            catch
            {
                _mediaRootWatcher = null;
                return;
            }

            void OnFsEvent(object _, FileSystemEventArgs e)
            {
                string ext = Path.GetExtension(e.FullPath).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".insp" or ".mp4" or ".360" or ".insv" or ".gpx" or ".csv" or ".dxf"))
                    return;

                _lastWatcherFolder = Path.GetDirectoryName(e.FullPath) ?? root;
                _watcherDebounceTimer?.Dispose();
                _watcherDebounceTimer = new System.Threading.Timer(_ =>
                {
                    try
                    {
                        // Ждём до 15 сек, пока прекратится активная запись/копирование файлов в папке
                        WaitUntilFolderWriteStabilizes(_lastWatcherFolder, 15000);
                        if (CancelScanRequested) return;
                        int count = AutoScanAllDrivesAndMatchProject(project, forceFullRescan: false);
                        if (count > 0) onUpdated?.Invoke();
                    }
                    catch { }
                }, null, 3500, System.Threading.Timeout.Infinite);
            }

            _mediaRootWatcher.Created += OnFsEvent;
            _mediaRootWatcher.Renamed += OnFsEvent;
        }

        private static void WaitUntilFolderWriteStabilizes(string folder, int maxWaitMs)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long prevBytes = -1;
            int prevCount = -1;

            while (sw.ElapsedMilliseconds < maxWaitMs && !CancelScanRequested)
            {
                var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly).ToList();
                long curBytes = 0;
                foreach (var f in files)
                {
                    try { curBytes += new FileInfo(f).Length; } catch { }
                }

                if (files.Count == prevCount && curBytes == prevBytes && files.Count > 0)
                    return;

                prevCount = files.Count;
                prevBytes = curBytes;
                System.Threading.Thread.Sleep(1200);
            }
        }

        /// <summary>1 — сканирование уже идёт (защита от наложения проходов друг на друга).</summary>
        private static int _mediaScanInProgress;
        private static readonly object _prefetchedIndexSync = new();
        private static (List<SurveySessionRecord> Sessions, List<FieldMediaItem> Media, DateTime LastScanUtc)? _prefetchedIndex;

        private static (List<SurveySessionRecord> Sessions, List<FieldMediaItem> Media, DateTime LastScanUtc) TakeUnifiedIndexForScan()
        {
            lock (_prefetchedIndexSync)
            {
                if (_prefetchedIndex.HasValue)
                {
                    var cached = _prefetchedIndex.Value;
                    _prefetchedIndex = null;
                    return cached;
                }
            }

            return LoadUnifiedIndex();
        }

        public static int AutoScanAllDrivesAndMatchProject(
            UnifiedProjectModel project,
            bool forceFullRescan = false,
            IProgress<(int Done, int Total, string FileName)>? progress = null,
            bool preserveCancellation = false)
        {
            // Если проход уже идёт — не запускаем второй: отдаём то, что уже загружено из индекса.
            // Иначе два сканирования конкурируют за диски и загрузка «уже имеющегося» стопорится.
            if (System.Threading.Interlocked.CompareExchange(ref _mediaScanInProgress, 1, 0) != 0)
                return LoadedMedia.Count + LoadedUnlocatedMedia.Count + LoadedWellVideos.Count;

            try
            {
            if (!preserveCancellation)
                CancelScanRequested = false;
            if (CancelScanRequested)
                return LoadedMedia.Count + LoadedWellVideos.Count;

            var (sessions, catalog, lastScanUtc) = TakeUnifiedIndexForScan();
            // Однократная очистка старого глобального каталога: no-GPS файлы не должны
            // оставаться в общем индексе. Они доступны только при ручном открытии папки
            // в отдельном модуле GroundMedia/GoPro.
            int removedNoGps = catalog.RemoveAll(item =>
                item == null || !item.HasCoordinates ||
                !double.IsFinite(item.Lat) || !double.IsFinite(item.Lon) ||
                Math.Abs(item.Lat) < 0.1 || Math.Abs(item.Lon) < 0.1);
            if (removedNoGps > 0)
            {
                try
                {
                    SaveUnifiedIndex(sessions, catalog, lastScanUtc);
                    SessionBlackBoxLogger.Log("Медиа", $"Из общего GPS-индекса удалено старых записей без координат: {removedNoGps}.");
                }
                catch { }
            }
            DateTime scanStartUtc = DateTime.UtcNow;

            // Записываем фактический корень и состояние обоих файлов индекса:
            // это позволяет отличить потерю каталога от запуска другой portable-копии с другим app_settings.json.
            try
            {
                string indexRoot = GetUnifiedDatabaseRoot();
                string sessionsPath = Path.Combine(indexRoot, "unified_surveys_sessions.json");
                string mediaPath = Path.Combine(indexRoot, "field_media_catalog.json");
                long sessionsBytes = File.Exists(sessionsPath) ? new FileInfo(sessionsPath).Length : 0;
                long mediaBytes = File.Exists(mediaPath) ? new FileInfo(mediaPath).Length : 0;
                SessionBlackBoxLogger.Log("Медиа",
                    $"Корень единой базы: {indexRoot}; sessions={sessions.Count} ({sessionsBytes:N0} байт); " +
                    $"media={catalog.Count} ({mediaBytes:N0} байт); lastScanUtc={lastScanUtc:O}.");
            }
            catch { }

            // Предыдущая метка сканирования: промежуточные сохранения не должны её обнулять,
            // иначе каждый запуск снова пересканирует все папки и файлы с нуля
            DateTime prevScanUtc = lastScanUtc;

            if (forceFullRescan)
            {
                sessions.Clear();
                catalog.Clear();
                lastScanUtc = DateTime.MinValue;
            }

            var scanWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                    $"Поиск съёмок: полный обход = {forceFullRescan}, диски проверяются.");
            }
            catch { }

            var foundFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Порядок обхода: сначала сам компьютер (системный диск и локальные диски),
            // затем внешние/съёмные диски. Сетевые диски (сервер) пока исключены.
            var drivesToScan = DriveInfo.GetDrives()
                .Where(d => d.IsReady &&
                            (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                .OrderBy(d => d.DriveType == DriveType.Removable ? 1 : 0)   // локальные -> внешние
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            try
            {
                string order = string.Join(" → ", drivesToScan.Select(d =>
                    $"{d.Name} ({(d.DriveType == DriveType.Removable ? "внешний" : "локальный")})"));
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                    $"Очередь дисков: {order} | сетевые (сервер) исключены");
            }
            catch { }

            foreach (var drive in drivesToScan)
            {
                if (CancelScanRequested) break;

                string root = drive.RootDirectory.FullName;
                if (root.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                {
                    // На системном диске C:\ проверяем только рабочие папки пользователя (без гигабайтов системного мусора)
                    string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    foreach (var sub in new[] { "Desktop", "Documents", "Downloads", "Pictures" })
                    {
                        string p = Path.Combine(userProfile, sub);
                        if (Directory.Exists(p)) CollectSurveyFoldersSafe(p, foundFolders, 0, lastScanUtc);
                    }
                }
                else
                {
                    // Локальные диски (D:\, E:\…) и внешние USB-диски сканируем полностью — после системного
                    CollectSurveyFoldersSafe(root, foundFolders, 0, lastScanUtc);
                }
            }

            // Явно настроенные корни всегда проверяются напрямую. На системном диске C:\\
            // общий обход ограничен пользовательскими папками, поэтому корень планшетов
            // или базы съёмок вне профиля пользователя иначе мог бы никогда не попасть в индекс.
            var configuredRoots = new[]
            {
                AppSettingsManager.Current.AdminTabletsRootFolder,
                AppSettingsManager.Current.FieldMediaRootFolder
            }.Concat(project.LoadedFolderPaths ?? new List<string>())
             .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
             .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var configuredRoot in configuredRoots)
            {
                if (CancelScanRequested) break;
                string normalizedConfiguredRoot;
                try { normalizedConfiguredRoot = Path.GetFullPath(configuredRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
                catch { normalizedConfiguredRoot = configuredRoot; }
                bool rootAlreadyIndexed = sessions.Any(session =>
                {
                    try
                    {
                        string folder = Path.GetFullPath(session.FolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        return folder.Equals(normalizedConfiguredRoot, StringComparison.OrdinalIgnoreCase) ||
                               folder.StartsWith(normalizedConfiguredRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                               folder.StartsWith(normalizedConfiguredRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    }
                    catch { return false; }
                });
                // Новоназначенный корень сканируем полностью один раз, даже если его
                // содержимое старше глобальной отметки lastScanUtc.
                CollectSurveyFoldersSafe(configuredRoot, foundFolders, 0,
                    rootAlreadyIndexed ? lastScanUtc : DateTime.MinValue);
            }

            // Миграция уже известных сессий к новому инвентарю flight-файлов:
            // старые папки могли не изменяться после прошлого сканирования, поэтому
            // добавляем их в очередь один раз независимо от lastScanUtc.
            foreach (var session in sessions.Where(s => !s.FlightFilesIndexed && Directory.Exists(s.FolderPath)))
                foundFolders.Add(session.FolderPath);

            try
            {
                string sourceNote = foundFolders.Count > 0
                    ? "новые папки найдены обходом дисков"
                    : (catalog.Count > 0 || sessions.Count > 0
                        ? $"обход новых папок не дал, но в индексе уже есть материалы: сессий {sessions.Count}, каталог {catalog.Count}"
                        : "ни обход, ни индекс не дали папок со съёмками");
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                    $"Папки со съёмками: {foundFolders.Count} за {scanWatch.Elapsed.TotalSeconds:F1} с ({sourceNote}).");
            }
            catch { }

            if (foundFolders.Count > 0)
            {
                var allMediaFiles = new List<string>();
                int dirIndex = 0;
                foreach (var dir in foundFolders)
                {
                    if (CancelScanRequested)
                    {
                        try { ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа", "Поиск съёмок отменён пользователем."); } catch { }
                        break;
                    }

                    dirIndex++;
                    if (dirIndex % 10 == 0)
                    {
                        try
                        {
                            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                                $"Обработано папок: {dirIndex} из {foundFolders.Count}, файлов медиа: {allMediaFiles.Count}");
                        }
                        catch { }
                    }

                    var dirInfo = new DirectoryInfo(dir);

                    // ГЛАВНОЕ УСКОРЕНИЕ: папка уже есть в индексе и с тех пор не менялась —
                    // не перечисляем её файлы вовсе (раньше это стоило минуты на 174k файлов)
                    var knownSession = sessions.FirstOrDefault(s =>
                        s.FolderPath.Equals(dir, StringComparison.OrdinalIgnoreCase));

                    if (!forceFullRescan && knownSession != null &&
                        knownSession.SurveyTime == dirInfo.LastWriteTime &&
                        knownSession.FlightFilesIndexed && knownSession.CadFilesIndexed)
                        continue;

                    // Один проход по папке вместо трёх: длина берётся из записи каталога (без лишних stat-вызовов)
                    List<string> dxfs = new();
                    List<string> tabletFiles = new();
                    List<string> videos = new();
                    List<string> jpgs = new();
                    List<string> flightDataFiles = new();

                    foreach (var fi in dirInfo.EnumerateFiles("*.*", SearchOption.TopDirectoryOnly))
                    {
                        string ext = fi.Extension.ToLowerInvariant();
                        if (ext is ".dxf" or ".dwg")
                        {
                            // Исходные материалы съёмок должны попадать в пространственный
                            // архивный поиск и для DXF, и для DWG.
                            dxfs.Add(fi.FullName);
                            tabletFiles.Add(fi.FullName);
                            continue;
                        }
                        if (ext is ".mif" or ".tab") { tabletFiles.Add(fi.FullName); continue; }
                        if ((ext is ".mp4" or ".360" or ".insv") && fi.Length > 5_000_000) { videos.Add(fi.FullName); continue; }
                        if ((ext is ".jpg" or ".jpeg" or ".insp") && fi.Length > 250_000) { jpgs.Add(fi.FullName); continue; }
                        if (LooksLikeFlightDataFile(fi.FullName)) flightDataFiles.Add(fi.FullName);
                    }

                    allMediaFiles.AddRange(jpgs);
                    allMediaFiles.AddRange(videos);

                    string sId = $"{dirInfo.LastWriteTime:yyyy-MM-dd_HH-mm}_{dirInfo.Name}";
                    sessions.RemoveAll(s => s.FolderPath.Equals(dir, StringComparison.OrdinalIgnoreCase));
                    sessions.Add(new SurveySessionRecord
                    {
                        SessionId = sId,
                        Title = dirInfo.Name,
                        SurveyTime = dirInfo.LastWriteTime,
                        FolderPath = dir,
                        DxfFiles = dxfs,
                        TabletFiles = tabletFiles,
                        VideoFiles = videos,
                        FlightDataFiles = flightDataFiles,
                        FlightFilesIndexed = true,
                        CadFilesIndexed = true,
                        DronePhotosCount = jpgs.Count(IsLikelyUavPath),
                        GroundPhotosCount = jpgs.Count(f => !IsLikelyUavPath(f))
                    });
                }

                // Ускорение: без принудительной переиндексации повторно не разбираем уже известные файлы.
                // ВАЖНО: записи о них остаются в catalog (см. слияние ниже), поэтому список съёмок не пустеет.
                if (!forceFullRescan && catalog.Count > 0)
                {
                    var knownPaths = new HashSet<string>(catalog.Select(c => c.FilePath), StringComparer.OrdinalIgnoreCase);
                    allMediaFiles = allMediaFiles.Where(f => !knownPaths.Contains(f)).ToList();
                }

                var bag = new ConcurrentBag<FieldMediaItem>();
                int done = 0;
                object saveLock = new();

                Parallel.ForEach(allMediaFiles, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) }, (file, state) =>
                {
                    if (CancelScanRequested) { state.Stop(); return; }

                    int cur = System.Threading.Interlocked.Increment(ref done);
                    if (cur % 25 == 0 || cur == allMediaFiles.Count)
                        progress?.Report((cur, allMediaFiles.Count, Path.GetFileName(file)));

                    string extLow = Path.GetExtension(file).ToLowerInvariant();
                    bool isVid = extLow is ".mp4" or ".360" or ".insv";
                    var item = isVid ? ReadVideoGpsMetadata(file) : ReadExifGeoMetadata(file);
                    // Если GPS не лежит в простом ISO-6709 заголовке/хвосте,
                    // пробуем штатный GPMF parser: GoPro MP4 с GPS-телеметрией должен
                    // подтвердить свою папку/сессию даже без отдельного GPS JPEG.
                    if (isVid && item == null)
                        item = ReadGpmfVideoGpsMetadata(file);
                    // Глобальный индекс хранит только материалы с собственными GPS-координатами.
                    // Кадры без GPS пользователь открывает отдельной папкой в GroundMedia/GoPro,
                    // где они могут получить координаты от GPX/CSV/GPMF-трека по времени.
                    if (item != null && item.HasCoordinates &&
                        double.IsFinite(item.MskX) && double.IsFinite(item.MskY) &&
                        Math.Abs(item.MskX) > 1000 && Math.Abs(item.MskY) > 1000)
                    {
                        try
                        {
                            var exifCaptureTime = PhotogrammetryEngine.ReadExifCaptureTime(file);
                            if (exifCaptureTime != default) item.CapturedAt = exifCaptureTime;
                        }
                        catch { }
                        if (item.CapturedAt == default)
                        {
                            try { item.CapturedAt = File.GetLastWriteTime(file); }
                            catch { item.CapturedAt = Directory.GetLastWriteTime(Path.GetDirectoryName(file) ?? file); }
                        }
                        bag.Add(item);
                    }

                    // Сохраняем промежуточный прогресс каждые 1000 файлов, чтобы ничего не терялось
                    if (cur % 1000 == 0)
                    {
                        lock (saveLock)
                        {
                            var tempCat = catalog.Concat(bag).GroupBy(x => x.FilePath).Select(g => g.First()).ToList();
                            SaveUnifiedIndex(sessions, tempCat, prevScanUtc);
                        }
                    }
                });

                // Слияние по пути файла: уже известные материалы НЕ выбрасываем
                // (иначе при пропуске повторного разбора список съёмок становится пустым)
                var merged = catalog.Concat(bag)
                    .GroupBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderByDescending(x => x.CapturedAt)
                    .ToList();
                catalog = merged;
                sessions = sessions.OrderByDescending(s => s.SurveyTime).ToList();
                // При отмене сохраняем частичный результат, но оставляем прежнюю метку сканирования:
                // следующий запуск продолжит поиск пропущенных/изменённых папок, а не сбросит весь индекс.
                SaveUnifiedIndex(sessions, catalog, CancelScanRequested ? prevScanUtc : scanStartUtc);
            }

            if (CancelScanRequested)
            {
                DatabaseSessions = sessions.OrderByDescending(s => s.SurveyTime).ToList();
                try { SessionBlackBoxLogger.Log("Медиа",
                    $"Поиск остановлен пользователем. Частичный индекс сохранён; GPS-записей в каталоге {catalog.Count}."); } catch { }
                return LoadedMedia.Count + LoadedWellVideos.Count;
            }

            return PublishIndexForProject(project, sessions, catalog);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _mediaScanInProgress, 0);
            }
}

        /// <summary>
        /// Мгновенно поднимает уже сохранённый индекс для открытого объекта без обхода дисков.
        /// Используется до фонового инкрементального обновления, чтобы материалы не ждали сканирования.
        /// </summary>
        public static int LoadCachedIndexForProject(UnifiedProjectModel project)
        {
            if (project == null) return 0;
            var index = LoadUnifiedIndex();
            int loaded = PublishIndexForProject(project, index.Sessions, index.Media);
            lock (_prefetchedIndexSync)
                _prefetchedIndex = index;
            return loaded;
        }

        private static int PublishIndexForProject(
            UnifiedProjectModel project,
            List<SurveySessionRecord> sessions,
            List<FieldMediaItem> catalog)
        {
            DatabaseSessions = sessions.OrderByDescending(s => s.SurveyTime).ToList();

            foreach (var item in catalog)
            {
                if (Math.Abs(item.Lat) > 0.1 && Math.Abs(item.Lon) > 0.1)
                {
                    var msk = GeoAndRasterEngine.Wgs84ToMsk25(item.Lat, item.Lon);
                    item.MskX = msk.CadX;
                    item.MskY = msk.CadY;
                }
            }

            // Группируем GPS-координаты один раз по папкам, а не сканируем весь каталог
            // заново для каждой сессии (каталог может содержать сотни тысяч кадров).
            var gpsPointsByFolder = catalog
                .Where(item => item.HasCoordinates &&
                    double.IsFinite(item.MskX) && double.IsFinite(item.MskY) &&
                    Math.Abs(item.MskX) > 1000 && Math.Abs(item.MskY) > 1000)
                .GroupBy(item => (Path.GetDirectoryName(item.FilePath) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(item => (E: item.MskX, N: item.MskY)).ToList(),
                    StringComparer.OrdinalIgnoreCase);

            bool sessionCentersChanged = false;
            foreach (var session in sessions)
            {
                string folderKey = (session.FolderPath ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(folderKey) ||
                    !gpsPointsByFolder.TryGetValue(folderKey, out var sessionPoints) ||
                    sessionPoints.Count == 0)
                    continue;

                var eastings = sessionPoints.Select(p => p.E).OrderBy(e => e).ToList();
                var northings = sessionPoints.Select(p => p.N).OrderBy(n => n).ToList();
                double centerE = eastings[eastings.Count / 2];
                double centerN = northings[northings.Count / 2];
                if (Math.Abs(session.CenterE - centerE) > 0.01 ||
                    Math.Abs(session.CenterN - centerN) > 0.01)
                    sessionCentersChanged = true;
                session.CenterE = centerE;
                session.CenterN = centerN;
            }

            // Обновляем публичный список после восстановления центров, чтобы автоподхват
            // GoPro/полётных сессий видел рассчитанные координаты уже в этом же проходе.
            DatabaseSessions = sessions.OrderByDescending(s => s.SurveyTime).ToList();

            // Однократно мигрируем старые записи с нулевым/устаревшим центром.
            // Не переписываем большой field_media_catalog.json при каждом открытии проекта.
            if (sessionCentersChanged)
            {
                try
                {
                    string sessionsPath = Path.Combine(GetUnifiedDatabaseRoot(), "unified_surveys_sessions.json");
                    File.WriteAllText(sessionsPath, JsonSerializer.Serialize(sessions,
                        new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { }
            }

            // Восстанавливаем координаты, расставленные пользователем по треку или группой (track_snapped_coords.json)
            var (se, sn) = GpsOffsetMsk25;
            foreach (var dirGroup in catalog.GroupBy(c => Path.GetDirectoryName(c.FilePath) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(dirGroup.Key)) continue;
                string snapJson = Path.Combine(dirGroup.Key, "track_snapped_coords.json");
                if (!File.Exists(snapJson)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(snapJson));
                    var byName = new Dictionary<string, (double MskE, double MskN, double Lat, double Lon, double Heading)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        string fn = el.TryGetProperty("FileName", out var pFn) ? (pFn.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(fn)) continue;
                        double me = el.TryGetProperty("MskE", out var pE) ? pE.GetDouble() : 0;
                        double mn = el.TryGetProperty("MskN", out var pN) ? pN.GetDouble() : 0;
                        double lat = el.TryGetProperty("Lat", out var pLat) && pLat.ValueKind == JsonValueKind.Number ? pLat.GetDouble() : 0;
                        double lon = el.TryGetProperty("Lon", out var pLon) && pLon.ValueKind == JsonValueKind.Number ? pLon.GetDouble() : 0;
                        double hd = el.TryGetProperty("HeadingDeg", out var pH) ? pH.GetDouble() : 0;
                        if (Math.Abs(me) > 1000 && Math.Abs(mn) > 1000)
                            byName[fn] = (me, mn, lat, lon, hd);
                    }

                    foreach (var item in dirGroup)
                    {
                        if (byName.TryGetValue(item.FileName, out var snapped))
                        {
                            item.MskX = snapped.MskE - se;
                            item.MskY = snapped.MskN - sn;
                            // Restore geographic coordinates as well as local MSK coordinates.
                            // Older sidecars may not contain Lat/Lon; derive them from the saved MSK position.
                            if (Math.Abs(snapped.Lat) > 0.000001 && Math.Abs(snapped.Lon) > 0.000001)
                            {
                                item.Lat = snapped.Lat;
                                item.Lon = snapped.Lon;
                            }
                            else
                            {
                                var wgs = GeoAndRasterEngine.Msk25ToWgs84(snapped.MskE, snapped.MskN);
                                item.Lat = wgs.Lat;
                                item.Lon = wgs.Lon;
                            }
                            item.HasCoordinates = true;
                            item.HeadingDeg = snapped.Heading;
                        }
                    }
                }
                catch { }
            }


            // Не очищаем опубликованные коллекции в начале фоновой операции.
            // Новый набор будет собран локально и опубликован одной заменой в конце.
            var nextLoadedMedia = new List<FieldMediaItem>();
            var nextLoadedWellVideos = new List<FieldMediaItem>();
            var nextLoadedUnlocatedMedia = new List<FieldMediaItem>();
            // One consistent 300 m object buffer is used for GPS media and related document discovery.
            var (hasArea, minE, maxE, minN, maxN) = GetProjectSearchWindow(project, 100.0);

            var candidateItems = new List<FieldMediaItem>();

            // Идентификаторы объекта берём из названия проекта, исходных файлов и выбранных папок.
            // Это используется только для отбора материалов текущего объекта, а не для изменения индекса.
            static string NormalizeObjectKey(string value) =>
                new string((value ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

            var objectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddObjectKeys(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                string whole = NormalizeObjectKey(Path.GetFileNameWithoutExtension(value));
                if (whole.Length >= 7 && whole.Any(char.IsLetter))
                    objectKeys.Add(whole);

                foreach (string token in Regex.Split(Path.GetFileNameWithoutExtension(value).ToLowerInvariant(), @"[^\p{L}\p{N}]+"))
                {
                    string key = NormalizeObjectKey(token);
                    if (key.Length < 6) continue;
                    if (key is "проект" or "рабочая" or "документы" or "документация" or "комплект" or "чертежи" or "топосъемка" or "топосъёмка")
                        continue;
                    int letters = key.Count(char.IsLetter);
                    int digits = key.Count(char.IsDigit);
                    if (letters >= 6 || (digits >= 4 && key.Length >= 6))
                        objectKeys.Add(key);
                }
            }

            AddObjectKeys(project.ProjectName);
            // Не использовать имена произвольных PDF/DOC/XLS/DWG из списка источников
            // как ключи поиска полевых съёмок: совпадения вроде фамилий/названий посторонних
            // документов подтягивали чужие папки. Для поиска по имени подходят только имя
            // самого проекта и папки, которые пользователь явно открыл.
            foreach (var folder in project.LoadedFolderPaths)
                AddObjectKeys(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));

            bool FolderMatchesProject(string folder)
            {
                if (string.IsNullOrWhiteSpace(folder) || objectKeys.Count == 0) return false;
                string normalizedFolder = NormalizeObjectKey(folder);
                return objectKeys.Any(key => normalizedFolder.Contains(key, StringComparison.OrdinalIgnoreCase));
            }

            // Строгая привязка: только GPS-координаты внутри прямоугольника объекта,
            // расширенного ровно на 300 м с каждой стороны. Имя папки/сессии не заменяет координаты.
            var matchedSessionFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (hasArea)
            {
                foreach (var item in catalog)
                {
                    if (item == null || !item.HasCoordinates ||
                        !double.IsFinite(item.MskX) || !double.IsFinite(item.MskY))
                        continue;
                    double e = item.MskX + GpsOffsetMsk25.ShiftE;
                    double n = item.MskY + GpsOffsetMsk25.ShiftN;
                    if (e < minE || e > maxE || n < minN || n > maxN) continue;
                    // Применяется прямоугольник min/max +300 м без дополнительного polygon clipping.
                    string dir = Path.GetDirectoryName(item.FilePath) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(dir)) matchedSessionFolders.Add(dir);
                    candidateItems.Add(item);
                }
            }
            if (!hasArea)
            {
                try { SessionBlackBoxLogger.Log("Медиа", "Загрузка отменена: у проекта не определена корректная пространственная область."); }
                catch { }
            }
            else if (candidateItems.Count == 0)
            {
                try { SessionBlackBoxLogger.Log("Медиа", $"В пределах границ объекта (+300 м) GPS-материалы не найдены; в индексе {catalog.Count}. Глобальный каталог не подставлялся."); }
                catch { }
            }

            try
            {
                string typeBreakdown = string.Join("; ", candidateItems
                    .GroupBy(x => string.IsNullOrWhiteSpace(x.MediaType) ? "неизвестно" : x.MediaType,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(g => $"{g.Key}: {g.Count()} (GPS {g.Count(x => x.HasCoordinates)}, без GPS {g.Count(x => !x.HasCoordinates)})"));
                SessionBlackBoxLogger.Log("Медиа",
                    $"Загрузка съёмок: в индексе {catalog.Count}, к показу {candidateItems.Count}, " +
                    $"без GPS {candidateItems.Count(x => !x.HasCoordinates)}, типы [{typeBreakdown}], " +
                    $"окно проекта {(hasArea ? "есть" : "нет")}, сдвиг ΔE={GpsOffsetMsk25.ShiftE:F2}, ΔN={GpsOffsetMsk25.ShiftN:F2}");
            }
            catch { }

            // Автосдвиг по дорогам отключён: он «подтягивал» координаты к ближайшей оси
            // и давал ложные сдвиги на десятки метров. Привязка — только вручную (🎯).

            foreach (var item in candidateItems)
            {
                if (item.MediaType == "ВидеоКолодца") nextLoadedWellVideos.Add(item);
                else if (item.HasCoordinates) nextLoadedMedia.Add(item);
                else nextLoadedUnlocatedMedia.Add(item);
            }

            // Публикуем завершённый снимок без промежуточного состояния Clear/Add.
            LoadedMedia = nextLoadedMedia;
            LoadedWellVideos = nextLoadedWellVideos;
            LoadedUnlocatedMedia = nextLoadedUnlocatedMedia;
            return LoadedMedia.Count + LoadedWellVideos.Count;
        }

        /// <summary>
        /// Автоматически вычисляет и сохраняет системный сдвиг (10..140 м) между бытовым GPS (WGS-84)
        /// и местной МСК-25 по дорогам, проездам и осям на загруженном чертеже.
        /// </summary>
        public static void AutoAlignGpsToProjectGeometry(UnifiedProjectModel project, IReadOnlyList<FieldMediaItem> media)
        {
            var roadPoints = project.CadEntities
                .Where(e => e.Points.Count >= 2 &&
                            (e.NetworkType == "Автомобильная дорога" ||
                             e.LayerName.Contains("дор", StringComparison.OrdinalIgnoreCase) ||
                             e.LayerName.Contains("проез", StringComparison.OrdinalIgnoreCase) ||
                             e.LayerName.Contains("ось", StringComparison.OrdinalIgnoreCase)))
                .SelectMany(e => e.Points)
                .ToList();

            if (roadPoints.Count < 5 || media.Count < 3) return;

            var dEs = new List<double>(media.Count);
            var dNs = new List<double>(media.Count);
            const double maxSearchDistSq = 140.0 * 140.0;

            foreach (var m in media)
            {
                double bestD2 = maxSearchDistSq;
                double bestDe = 0, bestDn = 0;
                bool found = false;

                for (int i = 0; i < roadPoints.Count; i++)
                {
                    double de = roadPoints[i].X - m.MskX;
                    double dn = roadPoints[i].Y - m.MskY;
                    double d2 = de * de + dn * dn;
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        bestDe = de;
                        bestDn = dn;
                        found = true;
                    }
                }

                if (found)
                {
                    dEs.Add(bestDe);
                    dNs.Add(bestDn);
                }
            }

            if (dEs.Count >= 3)
            {
                dEs.Sort();
                dNs.Sort();
                double medE = dEs[dEs.Count / 2];
                double medN = dNs[dNs.Count / 2];
                double shiftMag = Math.Sqrt(medE * medE + medN * medN);

                if (shiftMag >= 10.0 && shiftMag <= 140.0)
                {
                    GpsOffsetMsk25 = (Math.Round(medE, 2), Math.Round(medN, 2));
                }
            }
        }

        /// <summary>
        /// Сбрасывает накопленный сдвиг фотосъёмки и возвращает чистые координаты МСК-25.
        /// </summary>
        public static void ResetGpsOffsetToZero()
        {
            GpsOffsetMsk25 = (0.0, 0.0);
        }

        /// <summary>
        /// Все DXF дежурных планшетов из единого индекса съёмок. Работает без папки в настройках
        /// и без жёстких путей: если индекс не в памяти — поднимает unified_surveys_sessions.json.
        /// </summary>
        public static List<string> GetIndexedAdminTabletDxfs()
        {
            if (DatabaseSessions.Count == 0)
            {
                try
                {
                    var (sessions, _, _) = LoadUnifiedIndex();
                    if (sessions.Count > 0)
                    {
                        // Атомарная замена списка сессий — не модифицируем коллекцию,
                        // которую в это время могут читать окна и отрисовка.
                        DatabaseSessions = sessions.ToList();
                    }
                }
                catch { }
            }

            string configuredRoot = AppSettingsManager.Current.AdminTabletsRootFolder ?? string.Empty;
            string normalizedRoot = string.Empty;
            try
            {
                if (!string.IsNullOrWhiteSpace(configuredRoot))
                    normalizedRoot = Path.GetFullPath(configuredRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch { normalizedRoot = string.Empty; }

            bool IsInsideAdminRoot(string path)
            {
                if (string.IsNullOrWhiteSpace(normalizedRoot)) return false;
                try
                {
                    string full = Path.GetFullPath(path);
                    return full.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                           full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                           full.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            }

            bool IsNamedTabletFolder(string path)
            {
                string pathLow = (path ?? string.Empty).ToLowerInvariant();
                return pathLow.Contains("планшет") || pathLow.Contains("tablet") ||
                       pathLow.Contains("дежур") || pathLow.Contains("мск-влад") ||
                       pathLow.Contains("msk-vlad") || pathLow.Contains("топооснов");
            }

            return DatabaseSessions
                .Where(s => IsInsideAdminRoot(s.FolderPath) || IsNamedTabletFolder(s.FolderPath))
                .SelectMany(GetIndexedTabletFilesForSession)
                // Do not unpack the global archive bank here. This method has no project
                // search window; passing Double.MinValue/MaxValue made every archived DXF
                // look eligible and injected unrelated sheets into every opened project.
                // Archive entries must be extracted only by the project-bounded archive path.
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static IEnumerable<string> GetIndexedTabletFilesForSession(SurveySessionRecord session)
        {
            var saved = (session.TabletFiles ?? new List<string>())
                .Where(File.Exists)
                .ToList();
            if (saved.Count > 0) return saved;

            // Совместимость со старыми индексами, где хранились только DXF:
            // проверяем уже найденные папки сессий, не запускаем новый обход дисков.
            if (Directory.Exists(session.FolderPath))
            {
                try
                {
                    return Directory.EnumerateFiles(session.FolderPath, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".dwg" or ".dxf" or ".mif" or ".tab")
                        .ToList();
                }
                catch { }
            }

            return session.DxfFiles ?? new List<string>();
        }

        /// <summary>
        /// Подхват архивных полевых DXF/DWG по району объекта из единой базы съёмок.
        /// Возвращает количество добавленных файлов.
        /// </summary>
        public static int LoadArchivedDxfNearProject(UnifiedProjectModel project, double bufferMeters = 300.0)
        {
            if (project == null) return 0;

            try
            {
                return LoadMatchingDxfSurveysFromDatabase(project, bufferMeters);
            }
            catch
            {
                return 0;
            }
        }

        public static int LoadMatchingDxfSurveysFromDatabase(UnifiedProjectModel project, double marginMeters = 180.0)
        {
            var (hasArea, minE, maxE, minN, maxN) = GetProjectSearchWindow(project, marginMeters);
            if (!hasArea) return 0; // Защита: не грузим DXF со всего края, пока не открыт объект

            static string NormalizeSourcePath(string path)
            {
                try { return Path.GetFullPath(path); }
                catch { return path ?? string.Empty; }
            }
            var existingPaths = new HashSet<string>(
                project.SourceFiles.Select(source => NormalizeSourcePath(source.FilePath)),
                StringComparer.OrdinalIgnoreCase);
            var candidateDxfs = DatabaseSessions
                .OrderByDescending(s => s.SurveyTime)
                .SelectMany(s => s.DxfFiles)
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Собираем все подходящие файлы и импортируем ОДНИМ проходом:
            // раньше каждый DXF разбирался отдельно, и перестройка слоёв на каждый файл давала подвисание.
            var toLoad = new List<string>();
            foreach (var dxfPath in candidateDxfs)
            {
                if (CancelScanRequested) break;
                string normalizedPath = NormalizeSourcePath(dxfPath);
                if (existingPaths.Contains(normalizedPath)) continue;
                if (!IsDxfInsideWindow(dxfPath, minE, maxE, minN, maxN)) continue;

                toLoad.Add(dxfPath);
                existingPaths.Add(normalizedPath);
            }

            if (CancelScanRequested || toLoad.Count == 0) return 0;

            // Ограничиваем пачку, чтобы фоновая загрузка не блокировала работу
            const int maxBatch = 80;
            if (toLoad.Count > maxBatch)
                toLoad = toLoad.Take(maxBatch).ToList();

            Parsers.UniversalFileImporter.ImportFiles(toLoad, project, null);
            return toLoad.Count;
        }

        /// <summary>
        /// Возвращает документы, относящиеся к открытому объекту: документы уже загруженных
        /// источников плюс документы из пространственно/именем подтверждённых полевых сессий.
        /// Глобальный обход дисков не выполняется.
        /// </summary>
        public static List<string> GetIndexedProjectDocumentFiles(UnifiedProjectModel project)
        {
            // Эта панель предназначена только для журналов и исходных GNSS/flight-файлов
            // подтверждённых полевых сессий. Произвольные PDF/DOC/XLS из комплекта проекта
            // не являются GPS-данными и не должны попадать сюда по совпадению имени.
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (project == null) return result.ToList();

            static bool IsFlightDataExtension(string path)
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                return ext is ".gpx" or ".csv" or ".kml" or ".kmz" or ".txt" or ".ubx" or ".jps" or
                    ".tps" or ".obs" or ".nav" or ".pos" or ".dat" or ".log";
            }

            // Сохраняем только источники, уже явно классифицированные как полётные/GNSS.
            foreach (var source in project.SourceFiles)
            {
                bool flightSource =
                    source.DetectedDiscipline.Contains("Полёт", StringComparison.OrdinalIgnoreCase) ||
                    source.DetectedDiscipline.Contains("GNSS", StringComparison.OrdinalIgnoreCase);
                if (flightSource && IsFlightDataExtension(source.FilePath) && File.Exists(source.FilePath))
                    result.Add(source.FilePath);
            }

            var (hasArea, minE, maxE, minN, maxN) = GetProjectSearchWindow(project, 100.0);
            var mediaFolders = LoadedMedia
                .Concat(LoadedWellVideos)
                .Where(m => !string.IsNullOrWhiteSpace(m.FilePath))
                .Select(m => Path.GetDirectoryName(m.FilePath) ?? string.Empty)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var session in DatabaseSessions)
            {
                if (string.IsNullOrWhiteSpace(session.FolderPath) || !Directory.Exists(session.FolderPath))
                    continue;

                bool mediaMatch = mediaFolders.Contains(session.FolderPath);
                bool spatialMatch = hasArea &&
                    double.IsFinite(session.CenterE) && double.IsFinite(session.CenterN) &&
                    Math.Abs(session.CenterE) >= 1000 && Math.Abs(session.CenterN) >= 1000 &&
                    Math.Abs(session.CenterE) <= 20_000_000 && Math.Abs(session.CenterN) <= 20_000_000 &&
                    session.CenterE >= minE && session.CenterE <= maxE &&
                    session.CenterN >= minN && session.CenterN <= maxN;
                if (!mediaMatch && !spatialMatch) continue;

                foreach (string path in session.FlightDataFiles ?? new List<string>())
                    if (IsFlightDataExtension(path) && File.Exists(path))
                        result.Add(path);
            }

            return result.OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static bool IsCoordinateInsideProjectWindow(
            double mskE, double mskN, UnifiedProjectModel project, double marginMeters = 100.0)
        {
            if (project == null || !double.IsFinite(mskE) || !double.IsFinite(mskN)) return false;
            var (hasArea, minE, maxE, minN, maxN) = GetProjectSearchWindow(project, marginMeters);
            if (!hasArea) return false;
            var shift = GpsOffsetMsk25;
            double e = mskE + shift.ShiftE;
            double n = mskN + shift.ShiftN;
            return e >= minE && e <= maxE && n >= minN && n <= maxN;
        }

        private static (bool HasArea, double MinE, double MaxE, double MinN, double MaxN) GetProjectSearchWindow(UnifiedProjectModel project, double margin)
        {
            // Считаем прямоугольник потоково: на крупных проектах сотни тысяч CAD-сущностей
            // и миллионы вершин. ToList() для всех точек создавал гигабайты временной памяти
            // при каждом автоподхвате. Координаты и правило полного bbox при этом не меняются.
            double minE = double.MaxValue;
            double maxE = double.MinValue;
            double minN = double.MaxValue;
            double maxN = double.MinValue;
            int validPoints = 0;

            void IncludePoint(double x, double y)
            {
                if (!double.IsFinite(x) || !double.IsFinite(y) ||
                    Math.Abs(x) <= 100 || Math.Abs(y) <= 100 ||
                    Math.Abs(x) > 20_000_000 || Math.Abs(y) > 20_000_000)
                    return;

                if (x < minE) minE = x;
                if (x > maxE) maxE = x;
                if (y < minN) minN = y;
                if (y > maxN) maxN = y;
                validPoints++;
            }

            if (project.ProjectBoundaryPolygon.Count >= 3)
            {
                foreach (var point in project.ProjectBoundaryPolygon)
                    IncludePoint(point.X, point.Y);
            }
            else
            {
                foreach (var entity in project.CadEntities)
                {
                    if (!entity.IsVisible) continue;
                    // Administrative tablet sheets are context layers, not the survey footprint.
                    // Including their large frames here expands the GPS search window by kilometres
                    // and can pull tens of thousands of unrelated photos into the active project.
                    if (entity.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (var point in entity.Points)
                        IncludePoint(point.X, point.Y);
                }
            }

            if (validPoints == 0) return (false, 0, 0, 0, 0);

            // Полный прямоугольник объекта без процентильного отсечения.
            return (true, minE - margin, maxE + margin, minN - margin, maxN + margin);
        }

        private static bool IsDxfInsideWindow(string dxfPath, double minE, double maxE, double minN, double maxN)
        {
            try
            {
                double sourceMinX, sourceMinY, sourceMaxX, sourceMaxY;

                // DWG — бинарный формат: используем полный геометрический bbox CAD-reader.
                if (Path.GetExtension(dxfPath).Equals(".dwg", StringComparison.OrdinalIgnoreCase))
                {
                    var bounds = AdminTabletsEngine.ExtractQuickBoundingBox(dxfPath);
                    if (!bounds.HasValue) return false;
                    sourceMinX = bounds.Value.MinX;
                    sourceMinY = bounds.Value.MinY;
                    sourceMaxX = bounds.Value.MaxX;
                    sourceMaxY = bounds.Value.MaxY;
                }
                else
                {
                    // DXF: считаем полный bbox координатных пар, а не принимаем файл
                    // по одной случайной вершине из первых 60 координат. Большой исходник,
                    // центр которого находится в другом районе (например, в километрах от
                    // объекта), не должен целиком попадать на рабочую карту из-за одной точки.
                    sourceMinX = double.MaxValue;
                    sourceMinY = double.MaxValue;
                    sourceMaxX = double.MinValue;
                    sourceMaxY = double.MinValue;
                    string lastCode = string.Empty;
                    double? lastX = null;
                    int checkedCoords = 0;

                    foreach (var line in File.ReadLines(dxfPath).Take(1_000_000))
                    {
                        string trimmed = line.Trim();
                        if (lastCode == "10" || lastCode == "11")
                        {
                            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out double x))
                                lastX = x;
                            lastCode = string.Empty;
                        }
                        else if ((lastCode == "20" || lastCode == "21") && lastX.HasValue)
                        {
                            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out double y))
                            {
                                double x = lastX.Value;
                                if (Math.Abs(x) > 1000 && Math.Abs(y) > 1000 &&
                                    double.IsFinite(x) && double.IsFinite(y))
                                {
                                    sourceMinX = Math.Min(sourceMinX, x);
                                    sourceMaxX = Math.Max(sourceMaxX, x);
                                    sourceMinY = Math.Min(sourceMinY, y);
                                    sourceMaxY = Math.Max(sourceMaxY, y);
                                    checkedCoords++;
                                }
                            }
                            lastX = null;
                            lastCode = string.Empty;
                        }
                        else
                        {
                            lastCode = trimmed;
                        }
                    }

                    if (checkedCoords < 2) return false;
                }

                if (!double.IsFinite(sourceMinX) || !double.IsFinite(sourceMinY) ||
                    !double.IsFinite(sourceMaxX) || !double.IsFinite(sourceMaxY) ||
                    sourceMaxX < sourceMinX || sourceMaxY < sourceMinY)
                    return false;

                // Ключевой критерий — положение центра исходного съёмочного файла.
                // Пересечение bbox или одиночная вершина внутри окна не означает,
                // что весь многокилометровый исходник относится к текущему объекту.
                double centerX = (sourceMinX + sourceMaxX) * 0.5;
                double centerY = (sourceMinY + sourceMaxY) * 0.5;
                return centerX >= minE && centerX <= maxE &&
                       centerY >= minN && centerY <= maxN;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsLikelyUavPath(string path)
        {
            string low = (path ?? string.Empty).ToLowerInvariant();
            var tokens = Regex.Split(low, @"[^\p{L}\p{N}]+");
            return low.Contains("dji") || low.Contains("autel") ||
                   low.Contains("geoscan") || low.Contains("геоскан") ||
                   low.Contains("бпла") || low.Contains("uav") || low.Contains("drone") ||
                   low.Contains("полет") || low.Contains("полёт") ||
                   tokens.Contains("бла");
        }

        private static bool LooksLikeFlightDataFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string name = Path.GetFileName(path);
            string low = path.ToLowerInvariant();
            if (ext is ".ubx" or ".jps" or ".tps" or ".obs" or ".nav" or ".pos" or ".dat")
                return true;
            if (ext is ".txt" or ".log" or ".csv" or ".gpx" or ".kml" or ".kmz")
            {
                return name.Contains("DJIFlightRecord", StringComparison.OrdinalIgnoreCase) ||
                       low.Contains("geoscan") || low.Contains("геоскан") ||
                       low.Contains("бпла") || low.Contains("uav") || low.Contains("drone") ||
                       low.Contains("flight") || low.Contains("полет") || low.Contains("полёт") ||
                       low.Contains("gnss") || low.Contains("gps") || low.Contains("трек") ||
                       low.Contains("маршрут") || low.Contains("rover") || low.Contains("base");
            }
            return false;
        }

        private static void CollectSurveyFoldersSafe(string root, HashSet<string> result, int depth, DateTime modifiedAfterUtc)
        {
            if (depth > 14 || CancelScanRequested) return;
            string name = Path.GetFileName(root).ToLowerInvariant();
            if (name == "windows" || name == "program files" || name == "program files (x86)" ||
                name == "programdata" || name == "appdata" || name == "$recycle.bin" ||
                name == "system volume information" || name == "node_modules" || name == ".git" ||
                name == "expertnormcad_готовыеортофото" ||
                name.Contains("cache") || name.Contains("temp") || name.Contains("steam") ||
                name.Contains("wargaming") || name.Contains("lesta") || name.Contains("telegram"))
                return;

            try
            {
                var dirInfo = new DirectoryInfo(root);
                if (modifiedAfterUtc == DateTime.MinValue || dirInfo.LastWriteTimeUtc >= modifiedAfterUtc)
                {
                    bool hasValidSurveyFile = Directory.EnumerateFiles(root, "*.*", SearchOption.TopDirectoryOnly)
                        .Any(f => (f.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith("ortho_msk25_", StringComparison.OrdinalIgnoreCase)) ||
                                  f.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) ||
                                  ((f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".insp", StringComparison.OrdinalIgnoreCase)) && new FileInfo(f).Length > 250_000) ||
                                  ((f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".360", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".insv", StringComparison.OrdinalIgnoreCase)) && new FileInfo(f).Length > 5_000_000) ||
                                  f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                  f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
                                  f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ||
                                  f.EndsWith(".mif", StringComparison.OrdinalIgnoreCase) ||
                                  f.EndsWith(".tab", StringComparison.OrdinalIgnoreCase) ||
                                  LooksLikeFlightDataFile(f));

                    if (hasValidSurveyFile)
                    {
                        result.Add(root);
                        // Архивы индексируются только по кнопке «🔄 Индекс», а не во время автопоиска съёмок
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(root))
                    CollectSurveyFoldersSafe(sub, result, depth + 1, modifiedAfterUtc);
            }
            catch { }
        }



        private static FieldMediaItem? ReadGpmfVideoGpsMetadata(string videoPath)
        {
            try
            {
                var track = GroundMediaEngine.ExtractGpmfTrackFromMp4(videoPath);
                var points = track?.Samples
                    .Where(s => s != null && double.IsFinite(s.Lat) && double.IsFinite(s.Lon) &&
                                Math.Abs(s.Lat) > 0.1 && Math.Abs(s.Lon) > 0.1)
                    .ToList();
                if (points == null || points.Count == 0) return null;

                double lat = points.Select(p => p.Lat).OrderBy(v => v).ElementAt(points.Count / 2);
                double lon = points.Select(p => p.Lon).OrderBy(v => v).ElementAt(points.Count / 2);
                double alt = points.Select(p => p.AltitudeM).OrderBy(v => v).ElementAt(points.Count / 2);
                double heading = points.Select(p => p.HeadingDeg).OrderBy(v => v).ElementAt(points.Count / 2);
                var msk = GeoAndRasterEngine.Wgs84ToMsk25(lat, lon);
                bool isInsta = track!.DeviceKind.Contains("Insta360", StringComparison.OrdinalIgnoreCase);
                return new FieldMediaItem
                {
                    FilePath = videoPath,
                    FileName = Path.GetFileName(videoPath),
                    MediaType = isInsta ? "Insta360" : "GoPro",
                    SurveyTitle = Path.GetFileName(Path.GetDirectoryName(videoPath) ?? string.Empty),
                    Lat = lat,
                    Lon = lon,
                    HasCoordinates = true,
                    MskX = msk.CadX,
                    MskY = msk.CadY,
                    AltitudeM = alt,
                    HeadingDeg = heading,
                    CapturedAt = points[0].TimestampUtc.ToLocalTime()
                };
            }
            catch { return null; }
        }

        private static FieldMediaItem? ReadVideoGpsMetadata(string videoPath)
        {
            try
            {
                using var fs = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                long[] offsets = { 0, Math.Max(0, fs.Length - 2_000_000) };
                byte[] buf = new byte[(int)Math.Min(2_000_000, fs.Length)];

                foreach (long off in offsets)
                {
                    fs.Seek(off, SeekOrigin.Begin);
                    int read = fs.Read(buf, 0, buf.Length);
                    string ascii = Encoding.Latin1.GetString(buf, 0, read);
                    var m = Regex.Match(ascii, @"([+-]\d{2}\.\d{4,})([+-]\d{3}\.\d{4,})");
                    if (m.Success && m.Groups.Count >= 3 &&
                                double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double lat) &&
                        double.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double lon) &&

                        Math.Abs(lat) > 1.0 && Math.Abs(lon) > 1.0)
                    {
                        string ext = Path.GetExtension(videoPath).ToLowerInvariant();
                        bool is360Video = ext is ".360" or ".insv" ||
                                          Path.GetFileName(videoPath).StartsWith("GS", StringComparison.OrdinalIgnoreCase) ||
                                          Path.GetFileName(videoPath).StartsWith("VID_", StringComparison.OrdinalIgnoreCase);

                        var msk = GeoAndRasterEngine.Wgs84ToMsk25(lat, lon);
                        return new FieldMediaItem
                        {
                            FilePath = videoPath,
                            FileName = Path.GetFileName(videoPath),
                            MediaType = is360Video ? "Insta360" : "ВидеоКолодца",
                            SurveyTitle = Path.GetFileName(Path.GetDirectoryName(videoPath) ?? string.Empty),
                            Lat = lat,
                            Lon = lon,
                            MskX = msk.CadX,
                            MskY = msk.CadY
                        };
                    }
                }
            }
            catch { }
            return null;
        }

        private static (List<SurveySessionRecord> Sessions, List<FieldMediaItem> Media, DateTime LastScanUtc) LoadUnifiedIndex()
        {
            string root = GetUnifiedDatabaseRoot();
            string sessionsFile = Path.Combine(root, "unified_surveys_sessions.json");
            string mediaFile = Path.Combine(root, "field_media_catalog.json");
            string stampFile = Path.Combine(root, "last_scan_utc.txt");
            var sessions = new List<SurveySessionRecord>();
            var media = new List<FieldMediaItem>();
            DateTime stamp = DateTime.MinValue;
            try { if (File.Exists(sessionsFile)) sessions = JsonSerializer.Deserialize<List<SurveySessionRecord>>(File.ReadAllText(sessionsFile)) ?? new(); } catch { }
            try { if (File.Exists(mediaFile)) media = JsonSerializer.Deserialize<List<FieldMediaItem>>(File.ReadAllText(mediaFile)) ?? new(); } catch { }
            try { if (File.Exists(stampFile) && DateTime.TryParse(File.ReadAllText(stampFile), null, DateTimeStyles.RoundtripKind, out var dt)) stamp = dt; } catch { }
            return (sessions, media, stamp);
        }

        private static void SaveUnifiedIndex(List<SurveySessionRecord> sessions, List<FieldMediaItem> media, DateTime scanUtc)

        {
            string root = GetUnifiedDatabaseRoot();
            try { File.WriteAllText(Path.Combine(root, "unified_surveys_sessions.json"), JsonSerializer.Serialize(sessions, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            try { File.WriteAllText(Path.Combine(root, "field_media_catalog.json"), JsonSerializer.Serialize(media)); } catch { }
            try { File.WriteAllText(Path.Combine(root, "last_scan_utc.txt"), scanUtc.ToString("O")); } catch { }
        }
        private static FieldMediaItem? ReadExifGeoMetadata(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buf = new byte[Math.Min(262144, fs.Length)];
                int read = fs.Read(buf, 0, buf.Length);
                if (read < 64) return null;

                double lat = 0, lon = 0, alt = 0, heading = 0;
                string make = string.Empty;

                for (int i = 0; i < read - 12; i++)
                {
                    if (buf[i] == 0xFF && buf[i + 1] == 0xE1 &&
                        buf[i + 4] == 'E' && buf[i + 5] == 'x' && buf[i + 6] == 'i' && buf[i + 7] == 'f')
                    {
                        int tiffStart = i + 10;
                        bool littleEndian = buf[tiffStart] == 'I' && buf[tiffStart + 1] == 'I';
                        (lat, lon, alt, heading, make) = ParseTiffGps(buf, read, tiffStart, littleEndian);
                        break;
                    }
                }

                if (Math.Abs(lat) < 0.1 || Math.Abs(lon) < 0.1)
                {
                    string headText = Encoding.Latin1.GetString(buf, 0, read);
                    var mLat = Regex.Match(headText, @"GpsLatitude\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);
                    var mLon = Regex.Match(headText, @"GpsLongi?tude\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);
                    var mAlt = Regex.Match(headText, @"AbsoluteAltitude\s*=\s*""([+-]?\d+(?:\.\d+)?)""", RegexOptions.IgnoreCase);

                    if (mLat.Success && mLon.Success &&
                        double.TryParse(mLat.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xLat) &&
                        double.TryParse(mLon.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xLon))
                    {
                        lat = xLat;
                        lon = xLon;
                        if (mAlt.Success && double.TryParse(mAlt.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xAlt))
                            alt = xAlt;
                        if (string.IsNullOrEmpty(make) && headText.Contains("drone-dji", StringComparison.OrdinalIgnoreCase))
                            make = "DJI";
                    }
                }

                // Резервный поиск GPS в хвосте файла (Insta360 .insp / .insv хранит метаданные в трейлере в конце файла)
                if ((Math.Abs(lat) < 0.1 || Math.Abs(lon) < 0.1) && fs.Length > 262144)
                {
                    int tailLen = (int)Math.Min(524288, fs.Length);
                    byte[] tail = new byte[tailLen];
                    fs.Seek(-tailLen, SeekOrigin.End);
                    int tRead = fs.Read(tail, 0, tailLen);
                    string tailText = Encoding.Latin1.GetString(tail, 0, tRead);

                    // Вариант 1: ISO 6709 (+43.1155+131.8855)
                    var mIso = Regex.Match(tailText, @"([+-]\d{2}\.\d{4,})([+-]\d{3}\.\d{4,})");
                    if (mIso.Success &&
                        double.TryParse(mIso.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double tLat) &&
                        double.TryParse(mIso.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double tLon) &&
                        Math.Abs(tLat) > 1.0 && Math.Abs(tLon) > 1.0)
                    {
                        lat = tLat;
                        lon = tLon;
                    }
                    else
                    {
                        // Вариант 2: JSON/XML поля в трейлере Insta360 ("latitude":43.1155,"longitude":131.8855)
                        var mJLat = Regex.Match(tailText, @"""?(?:gps_)?lat(?:itude)?""?\s*[:=]\s*([+-]?\d{2}\.\d{4,})", RegexOptions.IgnoreCase);
                        var mJLon = Regex.Match(tailText, @"""?(?:gps_)?lon(?:gitude)?""?\s*[:=]\s*([+-]?\d{3}\.\d{4,})", RegexOptions.IgnoreCase);
                        if (mJLat.Success && mJLon.Success &&
                            double.TryParse(mJLat.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double jLat) &&
                            double.TryParse(mJLon.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double jLon) &&
                            Math.Abs(jLat) > 1.0 && Math.Abs(jLon) > 1.0)
                        {
                            lat = jLat;
                            lon = jLon;
                        }
                    }
                }

                string headText2 = Encoding.Latin1.GetString(buf, 0, read);
                string fName = Path.GetFileName(filePath);

                bool isPano360 = filePath.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) ||
                                 fName.StartsWith("GS__", StringComparison.OrdinalIgnoreCase) ||
                                 fName.Contains("360", StringComparison.OrdinalIgnoreCase) ||
                                 headText2.Contains("equirectangular", StringComparison.OrdinalIgnoreCase) ||
                                 headText2.Contains("Insta360", StringComparison.OrdinalIgnoreCase);

                bool isDrone = !isPano360 && (
                               make.Contains("DJI", StringComparison.OrdinalIgnoreCase) ||
                               make.Contains("Autel", StringComparison.OrdinalIgnoreCase) ||
                               make.Contains("Geoscan", StringComparison.OrdinalIgnoreCase) ||
                               make.Contains("Геоскан", StringComparison.OrdinalIgnoreCase) ||
                               IsLikelyUavPath(filePath) ||
                               alt > 160.0);

                bool hasCoordinates = Math.Abs(lat) > 0.1 && Math.Abs(lon) > 0.1;
                var msk = hasCoordinates
                    ? GeoAndRasterEngine.Wgs84ToMsk25(lat, lon)
                    : (CadX: 0.0, CadY: 0.0);

                return new FieldMediaItem
                {
                    FilePath = filePath,
                    FileName = fName,
                    MediaType = isPano360 ? "Insta360" : (isDrone ? "БПЛА" : "GoPro"),
                    SurveyTitle = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty),
                    Lat = hasCoordinates ? lat : 0,
                    Lon = hasCoordinates ? lon : 0,
                    HasCoordinates = hasCoordinates,
                    MskX = msk.CadX,
                    MskY = msk.CadY,
                    AltitudeM = alt,
                    HeadingDeg = heading
                };
            }
            catch { }
            return null;
        }
        private static (double Lat, double Lon, double Alt, double Heading, string Make) ParseTiffGps(byte[] buf, int len, int tiffStart, bool le)
        {
            ushort ReadU16(int off) => (off + 2 > len) ? (ushort)0 : (le ? (ushort)(buf[off] | (buf[off + 1] << 8)) : (ushort)((buf[off] << 8) | buf[off + 1]));
            uint ReadU32(int off) => (off + 4 > len) ? 0u : (le ? (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24)) : (uint)((buf[off] << 24) | (buf[off + 1] << 16) | (buf[off + 2] << 8) | buf[off + 3]));
            double ReadRat(int off) { uint n = ReadU32(off), d = ReadU32(off + 4); return d == 0 ? 0 : (double)n / d; }
            int ifd0 = tiffStart + (int)ReadU32(tiffStart + 4);
            int gpsIfd = 0;
            string make = string.Empty;
            int count0 = ReadU16(ifd0);
            for (int i = 0; i < count0; i++)
            {
                int entry = ifd0 + 2 + i * 12;
                if (entry + 12 > len) break;
                ushort tag = ReadU16(entry);
                if (tag == 0x8825) gpsIfd = tiffStart + (int)ReadU32(entry + 8);
                else if (tag == 0x010F)
                {
                    int strOff = tiffStart + (int)ReadU32(entry + 8);
                    int strLen = Math.Min(32, (int)ReadU32(entry + 4));
                    if (strOff > 0 && strOff + strLen <= len)
                        make = Encoding.ASCII.GetString(buf, strOff, strLen).Trim('\0', ' ');
                }
            }
            if (gpsIfd <= tiffStart || gpsIfd + 2 > len) return (0, 0, 0, 0, make);
            double lat = 0, lon = 0, alt = 0, heading = 0;
            char latRef = 'N', lonRef = 'E';
            int gCount = ReadU16(gpsIfd);
            for (int i = 0; i < gCount; i++)
            {
                int entry = gpsIfd + 2 + i * 12;
                if (entry + 12 > len) break;
                ushort tag = ReadU16(entry);
                int valOff = tiffStart + (int)ReadU32(entry + 8);
                if (tag == 1) latRef = (char)buf[entry + 8];
                else if (tag == 2 && valOff + 24 <= len) lat = ReadRat(valOff) + ReadRat(valOff + 8) / 60.0 + ReadRat(valOff + 16) / 3600.0;
                else if (tag == 3) lonRef = (char)buf[entry + 8];
                else if (tag == 4 && valOff + 24 <= len) lon = ReadRat(valOff) + ReadRat(valOff + 8) / 60.0 + ReadRat(valOff + 16) / 3600.0;
                else if (tag == 6 && valOff + 8 <= len) alt = ReadRat(valOff);
                else if (tag == 17 && valOff + 8 <= len) heading = ReadRat(valOff);
            }
            if (latRef == 'S') lat = -lat;
            if (lonRef == 'W') lon = -lon;
            return (lat, lon, alt, heading, make);
        }

        /// <summary>
        /// Крупный маркер видеосъёмки / ревизии колодца с белой обводкой и пиктограммой камеры.
        /// </summary>
        public static void DrawWellVideoMarker(
            SkiaSharp.SKCanvas canvas,
            float sx, float sy,
            string? label,
            bool isActive,
            double zoom)
        {
            float r = isActive ? 13.5f : 11.5f;

            using var haloPaint = new SkiaSharp.SKPaint
            {
                Color = isActive ? new SkiaSharp.SKColor(239, 68, 68, 120) : new SkiaSharp.SKColor(245, 158, 11, 85),
                Style = SkiaSharp.SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawCircle(sx, sy, r + 5.5f, haloPaint);

            using var fillPaint = new SkiaSharp.SKPaint
            {
                Color = isActive ? new SkiaSharp.SKColor(220, 38, 38, 255) : new SkiaSharp.SKColor(217, 119, 6, 255),
                Style = SkiaSharp.SKPaintStyle.Fill,
                IsAntialias = true
            };
            using var whiteStroke = new SkiaSharp.SKPaint
            {
                Color = SkiaSharp.SKColors.White,
                StrokeWidth = 2.4f,
                Style = SkiaSharp.SKPaintStyle.Stroke,
                IsAntialias = true
            };
            canvas.DrawCircle(sx, sy, r, fillPaint);
            canvas.DrawCircle(sx, sy, r, whiteStroke);

            using var camPaint = new SkiaSharp.SKPaint
            {
                Color = SkiaSharp.SKColors.White,
                Style = SkiaSharp.SKPaintStyle.Fill,
                IsAntialias = true
            };
            var bodyRect = new SkiaSharp.SKRect(sx - 5.5f, sy - 3.5f, sx + 1.8f, sy + 3.5f);
            canvas.DrawRoundRect(bodyRect, 1.4f, 1.4f, camPaint);

            using var lensPath = new SkiaSharp.SKPath();
            lensPath.MoveTo(sx + 2.0f, sy - 1.5f);
            lensPath.LineTo(sx + 6.0f, sy - 3.6f);
            lensPath.LineTo(sx + 6.0f, sy + 3.6f);
            lensPath.LineTo(sx + 2.0f, sy + 1.5f);
            lensPath.Close();
            canvas.DrawPath(lensPath, camPaint);

            if (zoom > 0.35 && !string.IsNullOrWhiteSpace(label))
            {
                string shortName = System.IO.Path.GetFileNameWithoutExtension(label);
                using var font = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 11f);
                float tw = font.MeasureText(shortName);
                var tagRect = new SkiaSharp.SKRect(sx + r + 4f, sy - 8f, sx + r + 12f + tw, sy + 8f);
                using var tagBg = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(15, 23, 42, 215), Style = SkiaSharp.SKPaintStyle.Fill };
                using var tagTxt = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.Gold, IsAntialias = true };
                canvas.DrawRoundRect(tagRect, 4f, 4f, tagBg);
                canvas.DrawText(shortName, sx + r + 8f, sy + 4f, SkiaSharp.SKTextAlign.Left, font, tagTxt);
            }
        }

    }
}
