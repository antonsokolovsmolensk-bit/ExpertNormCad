using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    public enum BlackBoxSeverity
    {
        Info,
        Step,
        Warning,
        Error,
        Metric
    }

    public sealed class BlackBoxEntry
    {
        public DateTime Timestamp { get; set; }
        public BlackBoxSeverity Severity { get; set; }
        public string Module { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public double? DurationMs { get; set; }
        public double MemoryMb { get; set; }
        public Dictionary<string, string> Metrics { get; } = new();
    }

    public static class SessionBlackBoxLogger
    {
        private static readonly ConcurrentQueue<BlackBoxEntry> _entries = new();
        private static readonly object _fileLock = new();
        private static readonly DateTime _sessionStart = DateTime.Now;
        private static readonly string _logDir = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "SessionLogs");
        private static readonly string _liveLogPath = Path.Combine(
            _logDir, $"blackbox_{DateTime.Now:yyyyMMdd_HHmmss}.log");

        private const int MaxEntriesInMemory = 50000;
        private static bool _initialized;

        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                Directory.CreateDirectory(_logDir);
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    if (e.ExceptionObject is Exception ex)
                        LogError("AppDomain", "Критическое необработанное исключение", ex);
                };
            }
            catch
            {
                // логгер не должен ломать запуск приложения
            }

            string buildStamp = "unknown";
            string informationalVersion = "unknown";
            string buildNumber = "0";
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                informationalVersion = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion ?? assembly.GetName().Version?.ToString(3) ?? "unknown";
                int marker = informationalVersion.IndexOf("+feature.", StringComparison.OrdinalIgnoreCase);
                int markerLength = 9;
                if (marker < 0)
                {
                    marker = informationalVersion.IndexOf("+build.", StringComparison.OrdinalIgnoreCase);
                    markerLength = 7;
                }
                if (marker >= 0)
                {
                    string suffix = informationalVersion.Substring(marker + markerLength);
                    string digits = new string(suffix.TakeWhile(char.IsDigit).ToArray());
                    if (digits.Length > 0) buildNumber = digits;
                }
                buildStamp = informationalVersion;
            }
            catch { }

            Log("Система", "Запуск сессии ExpertNormCAD", new Dictionary<string, string>
            {
                ["ОС"] = Environment.OSVersion.ToString(),
                ["Ядер_ЦП"] = Environment.ProcessorCount.ToString(),
                ["Сборка"] = buildStamp,
                ["Версия_InformationalVersion"] = informationalVersion,
                ["Номер_контрольной_сборки"] = buildNumber,
                ["Парсер_ИГИ"] = "v3 (таблицы выработок + проза E/φ/c/Rc + R0)",
                ["Папка"] = AppDomain.CurrentDomain.BaseDirectory
            });
        }

        public static void Log(string module, string message, Dictionary<string, string>? metrics = null)
            => AddEntry(BlackBoxSeverity.Info, module, message, null, metrics);

        public static void LogStep(string module, string message, double? durationMs = null, Dictionary<string, string>? metrics = null)
            => AddEntry(BlackBoxSeverity.Step, module, message, durationMs, metrics);

        public static void LogWarning(string module, string message, Dictionary<string, string>? metrics = null)
            => AddEntry(BlackBoxSeverity.Warning, module, message, null, metrics);

        public static void LogError(string module, string message, Exception? ex = null, Dictionary<string, string>? metrics = null)
        {
            var m = metrics != null ? new Dictionary<string, string>(metrics) : new Dictionary<string, string>();
            if (ex != null)
            {
                m["Тип_ошибки"] = ex.GetType().Name;
                m["Текст_исключения"] = ex.Message;
                if (!string.IsNullOrWhiteSpace(ex.StackTrace))
                {
                    // Keep the complete stack trace for diagnostics; flatten line breaks for the single-line log format.
                    m["Полный_стек"] = ex.ToString()
                        .Replace("\r", " ")
                        .Replace("\n", " | ")
                        .Trim();
                }
            }
            AddEntry(BlackBoxSeverity.Error, module, message, null, m);
        }

        public static IDisposable TrackOperation(string module, string operationName, Dictionary<string, string>? startMetrics = null)
            => new OperationScope(module, operationName, startMetrics);

        private sealed class OperationScope : IDisposable
        {
            private readonly string _module;
            private readonly string _name;
            private readonly Stopwatch _sw;
            private readonly long _memBefore;

            public OperationScope(string module, string name, Dictionary<string, string>? startMetrics)
            {
                _module = module;
                _name = name;
                _memBefore = GC.GetTotalMemory(false);
                _sw = Stopwatch.StartNew();
                AddEntry(BlackBoxSeverity.Step, _module, $"СТАРТ: {_name}", null, startMetrics);
            }

            public void Dispose()
            {
                _sw.Stop();
                long memAfter = GC.GetTotalMemory(false);
                double deltaMb = (memAfter - _memBefore) / (1024.0 * 1024.0);
                AddEntry(BlackBoxSeverity.Metric, _module, $"ГОТОВО: {_name}", _sw.Elapsed.TotalMilliseconds,
                    new Dictionary<string, string>
                    {
                        ["Дельта_ОЗУ_МБ"] = deltaMb.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)
                    });
            }
        }

        private static void AddEntry(
            BlackBoxSeverity severity,
            string module,
            string message,
            double? durationMs,
            Dictionary<string, string>? metrics)
        {
            double memMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            var entry = new BlackBoxEntry
            {
                Timestamp = DateTime.Now,
                Severity = severity,
                Module = module,
                Message = message,
                DurationMs = durationMs,
                MemoryMb = memMb
            };

            if (metrics != null)
            {
                foreach (var kv in metrics)
                    entry.Metrics[kv.Key] = kv.Value;
            }

            _entries.Enqueue(entry);
            while (_entries.Count > MaxEntriesInMemory)
                _entries.TryDequeue(out _);

            try
            {
                string line = FormatSingleLine(entry);
                lock (_fileLock)
                {
                    File.AppendAllText(_liveLogPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // запись на диск не должна тормозить интерфейс
            }
        }

        private static string FormatSingleLine(BlackBoxEntry e)
        {
            string dur = e.DurationMs.HasValue ? $" [{e.DurationMs.Value:F0} мс]" : "";
            string extra = e.Metrics.Count > 0
                ? " | " + string.Join(", ", e.Metrics.Select(kv => $"{kv.Key}={kv.Value}"))
                : "";
            return $"{e.Timestamp:HH:mm:ss.fff} [{e.Severity}] [{e.Module}] ({e.MemoryMb:F0} МБ){dur} {e.Message}{extra}";
        }

        public static string ExportFullLogToFile(
            string targetFilePath,
            Dictionary<string, string>? currentProjectState = null)
        {
            string dir = Path.GetDirectoryName(targetFilePath) ?? _logDir;
            Directory.CreateDirectory(dir);
            string tempMd = ExportMarkdownForAI(dir, currentProjectState, fullDump: true);
            if (!string.Equals(tempMd, targetFilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(tempMd))
            {
                File.Copy(tempMd, targetFilePath, overwrite: true);
                try { File.Delete(tempMd); } catch { }
            }
            return targetFilePath;
        }

        private static string GetBuildIdentity()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                string version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion ?? assembly.GetName().Version?.ToString(3) ?? "unknown";
                int marker = version.IndexOf("+feature.", StringComparison.OrdinalIgnoreCase);
                int markerLength = 9;
                string label = "контрольная сборка";
                if (marker < 0)
                {
                    marker = version.IndexOf("+build.", StringComparison.OrdinalIgnoreCase);
                    markerLength = 7;
                    label = "сборка";
                }
                if (marker >= 0)
                    return $"v{version[..marker]} · {label} №{version.Substring(marker + markerLength).TakeWhile(char.IsDigit).Aggregate("", (a, b) => a + b)}";
                return $"v{version}";
            }
            catch { return "версия неизвестна"; }
        }

        public static string ExportMarkdownForAI(
            string outputFolder,
            Dictionary<string, string>? currentProjectState = null,
            bool fullDump = true)
        {
            Directory.CreateDirectory(outputFolder);
            string fileName = $"DiagLog_ExpertNormCAD_{DateTime.Now:yyyyMMdd_HHmmss}.md";
            string fullPath = Path.Combine(outputFolder, fileName);

            var list = _entries.ToList();
            var diskLines = new List<string>();
            try
            {
                lock (_fileLock)
                {
                    if (File.Exists(_liveLogPath))
                        diskLines = File.ReadAllLines(_liveLogPath, Encoding.UTF8).ToList();
                }
            }
            catch { }

            var sb = new StringBuilder();
            string buildIdentity = GetBuildIdentity();
            sb.AppendLine($"# ПОЛНЫЙ ДИАГНОСТИЧЕСКИЙ ОТЧЁТ «ЧЁРНЫЙ ЯЩИК» (ExpertNormCAD) — {buildIdentity}");
            sb.AppendLine($"- **Сборка приложения:** {buildIdentity}");
            sb.AppendLine($"- **Время старта сессии:** {_sessionStart:dd.MM.yyyy HH:mm:ss}");
            sb.AppendLine($"- **Время выгрузки:** {DateTime.Now:dd.MM.yyyy HH:mm:ss} (длительность работы: {(DateTime.Now - _sessionStart).TotalMinutes:F1} мин.)");
            sb.AppendLine($"- **Пиковое потребление ОЗУ:** {(list.Count > 0 ? list.Max(x => x.MemoryMb) : 0):F0} МБ");
            sb.AppendLine($"- **Всего записей в сессии:** {Math.Max(list.Count, diskLines.Count)}");
            sb.AppendLine();

            var resourceSamples = list.Where(x => x.Module == "Ресурсы компьютера" &&
                x.Metrics.ContainsKey("ЦП_вся_система")).ToList();
            if (resourceSamples.Count > 0)
            {
                double PeakMetric(string key)
                {
                    return resourceSamples
                        .Select(x => x.Metrics.TryGetValue(key, out string? value) &&
                                     double.TryParse(value.TrimEnd('%'), NumberStyles.Any,
                                         CultureInfo.InvariantCulture, out double parsed) ? parsed : double.NaN)
                        .Where(x => !double.IsNaN(x))
                        .DefaultIfEmpty(0)
                        .Max();
                }
                double MinMetric(string key)
                {
                    return resourceSamples
                        .Select(x => x.Metrics.TryGetValue(key, out string? value) &&
                                     double.TryParse(value, NumberStyles.Any,
                                         CultureInfo.InvariantCulture, out double parsed) ? parsed : double.NaN)
                        .Where(x => !double.IsNaN(x))
                        .DefaultIfEmpty(double.NaN)
                        .Min();
                }

                sb.AppendLine("## 0. МОНИТОРИНГ РЕСУРСОВ КОМПЬЮТЕРА");
                sb.AppendLine($"- **Замеров:** {resourceSamples.Count} (интервал около 3 секунд)");
                sb.AppendLine($"- **Пиковая загрузка ЦП всей системы:** {PeakMetric("ЦП_вся_система"):F1}%");
                sb.AppendLine($"- **Пиковая загрузка ExpertNormCAD от общей мощности всех ядер:** {PeakMetric("ЦП_процесс_процент_от_всех_ядер"):F1}%");
                double minFreeRam = MinMetric("ОЗУ_системы_свободно_ГБ");
                if (!double.IsNaN(minFreeRam))
                    sb.AppendLine($"- **Минимум свободной физической ОЗУ:** {minFreeRam:F2} ГБ");
                sb.AppendLine($"- **Пиковая память процесса (рабочий набор):** {resourceSamples.Max(x => x.MemoryMb):F0} МБ");
                sb.AppendLine();
            }

            if (currentProjectState != null && currentProjectState.Count > 0)
            {
                sb.AppendLine("## 1. ТЕКУЩЕЕ СОСТОЯНИЕ ПРОЕКТА И СЦЕНЫ");
                foreach (var kv in currentProjectState)
                    sb.AppendLine($"- **{kv.Key}:** {kv.Value}");
                sb.AppendLine();
            }

            var errors = list.Where(x => x.Severity == BlackBoxSeverity.Error).ToList();
            var warnings = list.Where(x => x.Severity == BlackBoxSeverity.Warning).ToList();
            var slowOps = list.Where(x => x.DurationMs.HasValue && x.DurationMs.Value >= 800.0)
                .OrderByDescending(x => x.DurationMs)
                .Take(30)
                .ToList();

            if (errors.Count > 0)
            {
                sb.AppendLine($"## 2. КРИТИЧЕСКИЕ СБОИ И ИСКЛЮЧЕНИЯ ({errors.Count})");
                foreach (var err in errors)
                    sb.AppendLine($"- 🔴 `{FormatSingleLine(err)}`");
                sb.AppendLine();
            }

            if (warnings.Count > 0)
            {
                sb.AppendLine($"## 3. ПРЕДУПРЕЖДЕНИЯ И АНОМАЛИИ ({warnings.Count})");
                foreach (var w in warnings)
                    sb.AppendLine($"- ⚠️ `{FormatSingleLine(w)}`");
                sb.AppendLine();
            }

            if (slowOps.Count > 0)
            {
                sb.AppendLine("## 4. САМЫЕ ТЯЖЁЛЫЕ / ДОЛГИЕ ОПЕРАЦИИ (> 0.8 сек.)");
                foreach (var op in slowOps)
                    sb.AppendLine($"- ⏱ `{FormatSingleLine(op)}`");
                sb.AppendLine();
            }

            if (diskLines.Count >= list.Count && diskLines.Count > 0)
            {
                var linesToWrite = fullDump ? diskLines : diskLines.TakeLast(250).ToList();
                sb.AppendLine($"## 5. ПОЛНАЯ ХРОНИКА СЕССИИ ОТ ЗАПУСКА ({linesToWrite.Count} записей)");
                foreach (var line in linesToWrite)
                    sb.AppendLine($"- `{line}`");
            }
            else
            {
                var itemsToWrite = fullDump ? list : list.TakeLast(250).ToList();
                sb.AppendLine($"## 5. ПОЛНАЯ ХРОНИКА СЕССИИ ОТ ЗАПУСКА ({itemsToWrite.Count} записей)");
                foreach (var item in itemsToWrite)
                    sb.AppendLine($"- `{FormatSingleLine(item)}`");
            }

            File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
            return fullPath;
        }
    }
}

