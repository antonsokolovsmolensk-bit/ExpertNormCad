using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Sequential, metadata-only inspection of videos in a user-selected field export.
/// No frames are decoded for export and no source files are modified.
/// </summary>
public static class FieldVideoMetadataInspector
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".mov", ".avi", ".mkv", ".m4v", ".3gp", ".mts", ".m2ts" };

    public static FieldVideoInspectionResult InspectFolder(string root, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Не найдена папка полевой выгрузки.");

        string fullRoot = Path.GetFullPath(root);
        var result = new FieldVideoInspectionResult { RootDirectory = fullRoot, StartedUtc = DateTime.UtcNow };
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            string[] directories;
            string[] files;
            try { directories = Directory.GetDirectories(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                directories = Array.Empty<string>();
            }
            try { files = Directory.GetFiles(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                files = Array.Empty<string>();
            }

            foreach (string child in directories)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(child);
                }
                catch (Exception ex) { result.Warnings.Add(Path.GetRelativePath(fullRoot, child) + " — " + ex.Message); }
            }

            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                        !VideoExtensions.Contains(Path.GetExtension(file)))
                        continue;
                    result.Videos.Add(InspectOne(file, Path.GetRelativePath(fullRoot, file), token));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result.Warnings.Add(Path.GetRelativePath(fullRoot, file) + " — " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        result.CompletedUtc = DateTime.UtcNow;
        return result;
    }

    private static FieldVideoMetadata InspectOne(string path, string relativePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new FieldVideoMetadata { RelativePath = relativePath };
        try
        {
            var info = new FileInfo(path);
            result.FileSizeBytes = info.Length;
            result.LastWriteTimeUtc = info.LastWriteTimeUtc;

            using var capture = new VideoCapture(path, VideoCaptureAPIs.ANY);
            if (!capture.IsOpened())
            {
                result.Error = "OpenCV не смог открыть видеопоток. Возможны неподдерживаемый кодек, повреждённый файл или отсутствие видеопотока.";
                return result;
            }

            double fps = capture.Get(VideoCaptureProperties.Fps);
            double frameCount = capture.Get(VideoCaptureProperties.FrameCount);
            double width = capture.Get(VideoCaptureProperties.FrameWidth);
            double height = capture.Get(VideoCaptureProperties.FrameHeight);
            double fourcc = capture.Get(VideoCaptureProperties.FourCC);

            if (double.IsFinite(fps) && fps > 0) result.FramesPerSecond = fps;
            if (double.IsFinite(frameCount) && frameCount > 0) result.FrameCount = frameCount;
            if (double.IsFinite(width) && width > 0) result.Width = (int)Math.Round(width);
            if (double.IsFinite(height) && height > 0) result.Height = (int)Math.Round(height);
            if (double.IsFinite(fourcc) && fourcc > 0) result.FourCc = DecodeFourCc((int)fourcc);
            if (result.FramesPerSecond.HasValue && result.FrameCount.HasValue)
            {
                double duration = result.FrameCount.Value / result.FramesPerSecond.Value;
                if (double.IsFinite(duration) && duration >= 0)
                    result.DurationSeconds = duration;
                else
                    result.Warnings.Add("Контейнер вернул некорректную длительность; значение не используется.");
            }

            if (!result.FramesPerSecond.HasValue || !result.FrameCount.HasValue)
                result.Warnings.Add("Контейнер не предоставил FPS или число кадров; длительность не вычислена.");
        }
        catch (Exception ex)
        {
            result.Error = ex.GetType().Name + ": " + ex.Message;
        }
        return result;
    }

    private static string DecodeFourCc(int value)
    {
        char[] chars =
        {
            (char)(value & 0xFF),
            (char)((value >> 8) & 0xFF),
            (char)((value >> 16) & 0xFF),
            (char)((value >> 24) & 0xFF)
        };
        string decoded = new(chars);
        return decoded.All(c => c >= 32 && c <= 126) ? decoded : value.ToString("X8");
    }
}

public sealed class FieldVideoInspectionResult
{
    public string RootDirectory { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public List<FieldVideoMetadata> Videos { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class FieldVideoMetadata
{
    public string RelativePath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? FramesPerSecond { get; set; }
    public double? FrameCount { get; set; }
    public double? DurationSeconds { get; set; }
    public string? FourCc { get; set; }
    public string? Error { get; set; }
    public List<string> Warnings { get; } = new();
}
