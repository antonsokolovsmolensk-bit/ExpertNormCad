using System;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

/// <summary>
/// Safe staged-image preprocessing. The installed OpenCvSharp 4.11 wrapper in this
/// project does not expose the Cv2.Ocl API required to verify or control an OpenCL device.
/// This implementation therefore reports CPU fallback honestly and never labels UMat/CPU
/// execution as AMD GPU acceleration. Source images are replaced only after successful output.
/// </summary>
public static class Hce600OpenClPreprocessor
{
    public sealed record PreprocessResult(bool Success, bool UMatPathEnabled, bool OpenClDeviceDetected,
        bool UsedCpuFallback, string Device, string Message);

    public static PreprocessResult PreprocessImage(string inputPath, string outputPath)
    {
        if (!File.Exists(inputPath))
            return new(false, false, false, true, "CPU", "Input image is missing.");

        try
        {
            using var source = Cv2.ImRead(inputPath, ImreadModes.Color);
            if (source.Empty())
                return new(false, false, false, true, "CPU", "OpenCV could not decode the input image.");

            using var result = new Mat();
            Cv2.GaussianBlur(source, result, new Size(3, 3), 0);
            if (!Cv2.ImWrite(outputPath, result))
                throw new IOException("OpenCV could not write the CPU-preprocessed image.");

            return new(true, false, false, true, "CPU",
                "CPU preprocessing completed. AMD OpenCL is not enabled because this OpenCvSharp build does not expose a verifiable OpenCL control API.");
        }
        catch (Exception ex)
        {
            return new(false, false, false, true, "CPU", "CPU preprocessing failed: " + ex.Message);
        }
    }

    public static (int Processed, int OpenClPath, int CpuFallback, int Failed) PreprocessDirectory(
        string imageDirectory, CancellationToken cancellationToken, Action<string>? progress = null)
    {
        if (!Directory.Exists(imageDirectory))
            throw new DirectoryNotFoundException("Staged image directory is missing.");

        string[] files = Directory.GetFiles(imageDirectory, "*.*", SearchOption.AllDirectories)
            .Where(path => new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

        int processed = 0, cpu = 0, failed = 0;
        foreach (string input in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string temp = input + ".preprocess" + Path.GetExtension(input);
            try
            {
                var result = PreprocessImage(input, temp);
                if (!result.Success)
                {
                    failed++;
                    progress?.Invoke(Path.GetFileName(input) + ": CPU preprocessing failed; original staged image retained. " + result.Message);
                    continue;
                }

                File.Move(temp, input, true);
                processed++;
                if (result.UsedCpuFallback) cpu++;
                progress?.Invoke(Path.GetFileName(input) + ": CPU preprocessing completed; original staged image replaced.");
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

        return (processed, 0, cpu, failed);
    }
}
