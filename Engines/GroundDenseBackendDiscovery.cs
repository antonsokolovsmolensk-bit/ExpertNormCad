using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Runtime discovery for the standalone ground-photo dense reconstruction backends.
    /// Detection is capability-based: Ryzen/Intel CPU names are never treated as GPU evidence.
    /// </summary>
    public static class GroundDenseBackendDiscovery
    {
        public sealed record Detection(
            bool NvidiaCudaDeviceDetected,
            string NvidiaDeviceName,
            string OpenMvsBinDirectory,
            string Diagnostic);

        public static Detection Detect()
        {
            var gpu = DetectNvidiaCudaDevice();
            string openMvs = FindOpenMvsBinDirectory(AppSettingsManager.Current.OpenMvsBinDirectory);

            string diagnostic =
                (gpu.Found
                    ? "Обнаружена NVIDIA GPU: " + gpu.Name + ". COLMAP CUDA будет проверен запуском dense-этапа."
                    : "Совместимая NVIDIA GPU не обнаружена через nvidia-smi; выбран безопасный CPU маршрут.") +
                (string.IsNullOrWhiteSpace(openMvs)
                    ? " OpenMVS runtime не найден."
                    : " OpenMVS найден: " + openMvs);

            return new Detection(gpu.Found, gpu.Name, openMvs, diagnostic);
        }

        public static string FindOpenMvsBinDirectory(string? configuredDirectory)
        {
            var candidates = new List<string>();
            AddCandidate(candidates, configuredDirectory);

            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            AddCandidate(candidates, Path.Combine(baseDirectory, "OpenMVS", "bin"));
            AddCandidate(candidates, Path.Combine(baseDirectory, "Tools", "OpenMVS", "bin"));
            AddCandidate(candidates, Path.Combine(baseDirectory, "tools", "openmvs", "bin"));
            AddCandidate(candidates, @"C:\Tools\OpenMVS\bin");
            AddCandidate(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenMVS", "bin"));
            AddCandidate(candidates, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenMVS", "bin"));

            string? path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(path))
            {
                foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                    AddCandidate(candidates, entry.Trim().Trim('"'));
            }

            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string interfaceExe = Path.Combine(candidate, "InterfaceCOLMAP.exe");
                string densifyExe = Path.Combine(candidate, "DensifyPointCloud.exe");
                if (!File.Exists(interfaceExe) || !File.Exists(densifyExe))
                    continue;

                // Existence alone is insufficient: a CUDA-enabled binary may fail to load
                // on a CPU-only laptop because a required runtime DLL is missing.
                if (CanLaunchCli(interfaceExe, candidate) && CanLaunchCli(densifyExe, candidate))
                    return candidate;
            }

            return string.Empty;
        }

        private static bool CanLaunchCli(string executable, string workingDirectory)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = "--help",
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var process = Process.Start(psi);
                if (process == null) return false;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return false;
                }

                _ = stdout.GetAwaiter().GetResult();
                _ = stderr.GetAwaiter().GetResult();
                // OpenMVS CLI tools may return EXIT_FAILURE (1) for --help/no-input,
                // while still loading all runtime DLLs correctly. Native crash/DLL
                // failure codes are outside this accepted range.
                return process.ExitCode is 0 or 1;
            }
            catch
            {
                return false;
            }
        }

        private static void AddCandidate(List<string> candidates, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;

            try
            {
                string full = Path.GetFullPath(value.Trim().Trim('"'));
                candidates.Add(full);
                if (!File.Exists(Path.Combine(full, "InterfaceCOLMAP.exe")))
                    candidates.Add(Path.Combine(full, "bin"));
            }
            catch { }
        }

        private static (bool Found, string Name) DetectNvidiaCudaDevice()
        {
            var candidates = new[]
            {
                "nvidia-smi",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
            };

            foreach (string executable in candidates)
            {
                if (!string.Equals(executable, "nvidia-smi", StringComparison.OrdinalIgnoreCase) && !File.Exists(executable))
                    continue;

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = executable,
                        Arguments = "--query-gpu=name --format=csv,noheader",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };

                    using var process = Process.Start(psi);
                    if (process == null) continue;
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(3000))
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        continue;
                    }
                    string output = outputTask.GetAwaiter().GetResult();
                    _ = errorTask.GetAwaiter().GetResult();

                    if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    {
                        string name = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault()?.Trim() ?? "NVIDIA GPU";
                        return (true, name);
                    }
                }
                catch { }
            }

            return (false, string.Empty);
        }
    }
}
