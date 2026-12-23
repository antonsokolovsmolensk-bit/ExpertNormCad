using ExpertNormCAD.Engines;
using ExpertNormCAD.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ExpertNormCAD
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Keep the 500 ms child smoke path ahead of logging, licensing and UI initialization.
            if (e.Args.Length >= 2 &&
                string.Equals(e.Args[0], "--hce600-opencl-smoke", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = Hce600OpenClPreprocessor.RunSmokeChild(e.Args[1]);
                Shutdown(Environment.ExitCode);
                return;
            }

            // 1. Логгер инициализируется самым первым — до разбора MainWindow.xaml и статических полей
            try { SessionBlackBoxLogger.Initialize(); } catch { }
            SessionBlackBoxLogger.Log("Система", "Старт процесса App.OnStartup");

            // 2. Глобальный перехват всех необработанных исключений (UI, фоновые потоки, Task)
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            // 3. Завершаем зависшие невидимые дубли процесса от прошлого запуска
            KillHungHeadlessDuplicates();

            // 4. Headless-режим для проверки отчёта без интерфейса:
            //    ExpertNormCAD.exe --audit "D:\папка\комплекта"
            if (e.Args.Length >= 2 &&
                string.Equals(e.Args[0], "--audit", StringComparison.OrdinalIgnoreCase))
            {
                RunHeadlessAudit(e.Args[1]);
                StartupUri = null;
                Shutdown();
                return;
            }

            try
            {
                // StartupUri отключён: сначала проверяем лицензию, затем создаём главное окно.
                base.OnStartup(e);
                if (LicenseManager.IsLicenseSystemProvisioned && !LicenseManager.IsActivated)
                {
                    if (!LicenseManager.ShowActivationDialog())
                    {
                        Shutdown(2);
                        return;
                    }
                }

                var mainWindow = new MainWindow();
                MainWindow = mainWindow;
                mainWindow.Show();
            }
            catch (Exception ex)
            {
                WriteCrashReport("Сбой при запуске MainWindow", ex);
                try
                {
                    MessageBox.Show(
                        $"Критическая ошибка при открытии окна программы:\n\n{ex.Message}\n\n" +
                        "Подробный стек записан в папку SessionLogs\\crash_startup.txt",
                        "Сбой запуска ExpertNormCAD",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                catch { }
                Shutdown(1);
            }
        }

        /// <summary>Пакетная проверка папки комплекта без запуска окна (--audit).</summary>
        private static void RunHeadlessAudit(string folder)
        {
            string resultPath = Path.Combine(folder, "audit_cli_result.txt");
            try
            {
                var harvest = DossierHarvesterEngine.HarvestFolder(folder, null, CancellationToken.None);
                var audit = TechnicalAuditEngine.RunFullTechnicalAudit(harvest, CancellationToken.None);

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
                string docx = Path.Combine(folder, $"Сводный_отчет_Светофор_{stamp}.docx");
                string xlsx = Path.Combine(folder, $"Ведомость_исправлений_экспертиза_{stamp}.xlsx");
                string md = Path.Combine(folder, $"Пакет_ПД_для_ИИ_{stamp}.md");

                File.WriteAllText(md, harvest.MarkdownReport, Encoding.UTF8);
                TechnicalAuditEngine.ExportToDocx(docx, audit, harvest);
                TechnicalAuditEngine.ExportToExcel(xlsx, audit, harvest);

                File.WriteAllText(resultPath,
                    $"OK|volumes={harvest.ActiveVolumes.Count}|items={audit.Items.Count}|docx={docx}|xlsx={xlsx}|md={md}",
                    Encoding.UTF8);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(resultPath, "ERR|" + ex, Encoding.UTF8); } catch { }
                try { SessionBlackBoxLogger.LogError("Система", "Ошибка headless-аудита", ex); } catch { }
                Environment.ExitCode = 1;
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteCrashReport("UI DispatcherUnhandledException", e.Exception);
            try
            {
                MessageBox.Show(
                    $"Ошибка в интерфейсе программы:\n\n{e.Exception.Message}\n\n" +
                    "Детали сохранены в SessionLogs\\crash_startup.txt",
                    "ExpertNormCAD — Ошибка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch { }
            e.Handled = true;
        }

        private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
                WriteCrashReport("AppDomain UnhandledException", ex);
        }

        private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteCrashReport("TaskScheduler UnobservedTaskException", e.Exception);
            e.SetObserved();
        }

        private static void KillHungHeadlessDuplicates()
        {
            try
            {
                using var current = Process.GetCurrentProcess();
                foreach (var proc in Process.GetProcessesByName(current.ProcessName))
                {
                    using (proc)
                    {
                        if (proc.Id == current.Id) continue;

                        // Если у старого процесса нет главного окна и он работает дольше 15 секунд — он завис
                        if (proc.MainWindowHandle == IntPtr.Zero &&
                            (DateTime.Now - proc.StartTime).TotalSeconds > 15)
                        {
                            SessionBlackBoxLogger.Log("Система", $"Завершён зависший фоновый процесс PID={proc.Id}");
                            proc.Kill();
                        }
                    }
                }
            }
            catch { }
        }

        private static void WriteCrashReport(string context, Exception ex)
        {
            try
            {
                SessionBlackBoxLogger.LogError("Сбой", context, ex);

                string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs");
                Directory.CreateDirectory(logDir);
                string file = Path.Combine(logDir, "crash_startup.txt");

                var sb = new StringBuilder();
                sb.AppendLine($"=== {DateTime.Now:dd.MM.yyyy HH:mm:ss} | {context} ===");
                sb.AppendLine(ex.ToString());
                sb.AppendLine();

                File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
