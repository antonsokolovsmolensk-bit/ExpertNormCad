using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

/// <summary>
/// Experimental OpenCV Transparent API preprocessing. A separate child process must pass
/// a 64x64 AMD OpenCL UMat smoke test within 500 ms before the parent enables the UMat path.
/// Every unavailable, slow or failed OpenCL path falls back to ordinary Mat/CPU processing.
/// </summary>
public static class Hce600OpenClPreprocessor
{
    public const int SmokeTimeoutMilliseconds = 500;
    private static bool? _openClReady;
    private static string _device = "CPU fallback";

    public sealed record PreprocessResult(bool Success, bool UMatPathEnabled, bool OpenClDeviceDetected,
        bool UsedCpuFallback, string Device, string Message);

    public static PreprocessResult PreprocessImage(string inputPath, string outputPath)
    {
        if (!File.Exists(inputPath)) return new(false, false, false, true, _device, "Input image is missing.");
        if (EnsureOpenCl())
        {
            try
            {
                using var source = Cv2.ImRead(inputPath, ImreadModes.Color);
                if (source.Empty()) throw new InvalidDataException("OpenCV could not decode the input image.");
                using var sourceU = new UMat();
                source.CopyTo(sourceU);
                using var resultU = new UMat();
                Cv2.GaussianBlur(sourceU, resultU, new Size(3, 3), 0);
                Cv2.Ocl.Finish();
                using var result = new Mat();
                resultU.CopyTo(result);
                if (!Cv2.ImWrite(outputPath, result)) throw new IOException("OpenCV could not write the preprocessed image.");
                return new(true, true, true, false, _device,
                    "UMat preprocessing completed; OpenCV Transparent API may use the detected OpenCL device or its internal fallback.");
            }
            catch (Exception ex)
            {
                _openClReady = false;
                return CpuFallback(inputPath, outputPath, "UMat/OpenCL failed: " + ex.Message);
            }
        }
        return CpuFallback(inputPath, outputPath, "AMD OpenCL smoke test was unavailable, timed out or failed.");
    }

    public static (int Processed, int OpenClPath, int CpuFallback, int Failed) PreprocessDirectory(
        string imageDirectory, CancellationToken cancellationToken, Action<string>? progress = null)
    {
        if (!Directory.Exists(imageDirectory)) throw new DirectoryNotFoundException("Staged image directory is missing.");
        string[] files = Directory.GetFiles(imageDirectory, "*.*", SearchOption.AllDirectories)
            .Where(path => new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        int processed = 0, openCl = 0, cpu = 0, failed = 0;
        foreach (string input in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string temp = input + ".preprocess" + Path.GetExtension(input);
            try
            {
                var result = PreprocessImage(input, temp);
                if (!result.Success) { failed++; progress?.Invoke(Path.GetFileName(input) + ": CPU/OpenCL preprocessing failed; original staged image retained."); continue; }
                File.Move(temp, input, true);
                processed++;
                if (result.UsedCpuFallback) cpu++; else if (result.UMatPathEnabled) openCl++;
            }
            catch (Exception ex)
            {
                failed++;
                progress?.Invoke(Path.GetFileName(input) + ": preprocessing failed; original staged image retained: " + ex.Message);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        return (processed, openCl, cpu, failed);
    }

    private static PreprocessResult CpuFallback(string inputPath, string outputPath, string reason)
    {
        try
        {
            using var source = Cv2.ImRead(inputPath, ImreadModes.Color);
            if (source.Empty()) return new(false, false, false, true, "CPU", reason + " Input image decode failed.");
            using var result = new Mat();
            Cv2.GaussianBlur(source, result, new Size(3, 3), 0);
            if (!Cv2.ImWrite(outputPath, result)) throw new IOException("OpenCV could not write the CPU-preprocessed image.");
            return new(true, false, false, true, "CPU", reason + " CPU fallback completed.");
        }
        catch (Exception ex)
        {
            return new(false, false, false, true, "CPU", reason + " CPU fallback failed: " + ex.Message);
        }
    }

    private static bool EnsureOpenCl()
    {
        if (_openClReady.HasValue) return _openClReady.Value;
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable) ||
            !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            _openClReady = false;
            return false;
        }
        string reportPath = Path.Combine(Path.GetTempPath(), "hce600_opencl_smoke_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }
            };
            process.StartInfo.ArgumentList.Add("--hce600-opencl-smoke");
            process.StartInfo.ArgumentList.Add(reportPath);
            if (!process.Start()) { _openClReady = false; return false; }
            if (!process.WaitForExit(SmokeTimeoutMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                _openClReady = false;
                return false;
            }
            if (process.ExitCode != 0 || !File.Exists(reportPath))
            {
                _openClReady = false;
                return false;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
            _device = doc.RootElement.GetProperty("device").GetString() ?? "Unknown OpenCL device";
            _openClReady = doc.RootElement.GetProperty("amdDevice").GetBoolean();
            if (_openClReady.Value)
            {
                Cv2.Ocl.SetUseOpenCL(true);
                _openClReady = Cv2.Ocl.HaveOpenCL() && Cv2.Ocl.UseOpenCL();
            }
            return _openClReady.Value;
        }
        catch
        {
            _openClReady = false;
            return false;
        }
        finally
        {
            try { if (File.Exists(reportPath)) File.Delete(reportPath); } catch { }
        }
    }

    /// <summary>Child-process entry point. Returns 0 only after a real 64x64 UMat blur and synchronization.</summary>
    public static int RunSmokeChild(string reportPath)
    {
        try
        {
            Cv2.Ocl.SetUseOpenCL(true);
            if (!Cv2.Ocl.HaveOpenCL() || !Cv2.Ocl.UseOpenCL()) return 3;
            var devices = Cv2.Ocl.GetPlatformsInfo().SelectMany(p => p.Devices)
                .Select(d => new { d.Name, d.Vendor, d.DriverVersion, d.OpenCLVersion }).ToArray();
            var amd = devices.FirstOrDefault(d =>
                (d.VendorName ?? "").Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                (d.Name ?? "").Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                (d.Name ?? "").Contains("Radeon", StringComparison.OrdinalIgnoreCase));
            if (amd == null) return 4;
            using var source = new Mat(64, 64, MatType.CV_8UC3, new Scalar(17, 83, 191));
            using var sourceU = new UMat();
            source.CopyTo(sourceU);
            using var resultU = new UMat();
            Cv2.GaussianBlur(sourceU, resultU, new Size(3, 3), 0);
            Cv2.Ocl.Finish();
            using var result = new Mat();
            resultU.CopyTo(result);
            if (result.Rows != 64 || result.Cols != 64 || result.Empty()) return 5;
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new
            {
                success = true,
                width = result.Cols,
                height = result.Rows,
                device = amd.Name,
                vendor = amd.VendorName,
                driver = amd.DriverVersion,
                openClVersion = amd.OpenCLVersion,
                amdDevice = true,
                operation = "UMat GaussianBlur 3x3 with OpenCL finish synchronization"
            }));
            return 0;
        }
        catch
        {
            return 2;
        }
    }
}
