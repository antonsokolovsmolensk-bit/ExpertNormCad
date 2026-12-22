using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Sequential frame sampling for a selected field video. The source video is read-only;
/// extracted frames are written to a separate destination and receive relative video offsets only.
/// No GNSS/CRS/camera pose is inferred here.
/// </summary>
public static class FieldVideoFrameExtractionEngine
{
    public static FieldVideoFrameExtractionResult ExtractFrames(
        string videoPath,
        string destinationRoot,
        double intervalSeconds,
        int maximumFrames,
        IProgress<FieldVideoFrameExtractionProgress>? progress = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Не найден исходный видеофайл.", videoPath);
        if (!double.IsFinite(intervalSeconds) || intervalSeconds <= 0 || intervalSeconds > 3600)
            throw new ArgumentOutOfRangeException(nameof(intervalSeconds), "Интервал должен быть больше 0 и не более 3600 секунд.");
        if (maximumFrames < 1 || maximumFrames > 100000)
            throw new ArgumentOutOfRangeException(nameof(maximumFrames), "Лимит кадров должен быть от 1 до 100 000.");
        if (string.IsNullOrWhiteSpace(destinationRoot))
            throw new ArgumentException("Не задана папка назначения.", nameof(destinationRoot));

        string source = Path.GetFullPath(videoPath);
        string destination = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(destination);

        var result = new FieldVideoFrameExtractionResult
        {
            SourceVideoPath = source,
            DestinationRoot = destination,
            IntervalSeconds = intervalSeconds,
            MaximumFrames = maximumFrames,
            StartedUtc = DateTime.UtcNow
        };

        using var capture = new VideoCapture(source, VideoCaptureAPIs.ANY);
        if (!capture.IsOpened())
            throw new InvalidOperationException("OpenCV не смог открыть видео. Проверьте контейнер и установленный кодек.");

        double fps = capture.Get(VideoCaptureProperties.Fps);
        double frameCount = capture.Get(VideoCaptureProperties.FrameCount);
        if (!double.IsFinite(fps) || fps <= 0)
            throw new InvalidOperationException("Видеоконтейнер не сообщил корректную частоту кадров; безопасный интервал выборки вычислить нельзя.");

        result.FramesPerSecond = fps;
        if (double.IsFinite(frameCount) && frameCount > 0)
            result.SourceFrameCount = frameCount;

        double rawStep = intervalSeconds * fps;
        if (!double.IsFinite(rawStep) || rawStep > long.MaxValue)
            throw new InvalidOperationException("Интервал выборки слишком велик для этого видео.");
        long frameStep = Math.Max(1, (long)Math.Round(rawStep, MidpointRounding.AwayFromZero));
        result.FrameStep = frameStep;

        using var frame = new Mat();
        long frameIndex = 0;
        try
        {
            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    result.WasCancelled = true;
                    break;
                }

                bool read = capture.Read(frame);
                if (!read || frame.Empty())
                    break;

                if (frameIndex % frameStep == 0)
                {
                    if (result.Frames.Count >= maximumFrames)
                    {
                        result.WasTruncated = true;
                        break;
                    }

                    string fileName = $"frame_{frameIndex:D10}_{(long)Math.Round(frameIndex / fps * 1000):D12}ms.jpg";
                    string target = Path.Combine(destination, fileName);
                    string temp = Path.Combine(destination, fileName + ".partial.jpg");
                    try
                    {
                        bool written = Cv2.ImWrite(temp, frame,
                            new ImageEncodingParam(ImwriteFlags.JpegQuality, 95));
                        if (!written || !File.Exists(temp))
                            throw new IOException("OpenCV не смог записать выбранный кадр.");

                        long size = new FileInfo(temp).Length;
                        string hash = ComputeSha256(temp);
                        File.Move(temp, target, overwrite: false);
                        result.Frames.Add(new FieldVideoExtractedFrame
                        {
                            FileName = fileName,
                            FrameIndex = frameIndex,
                            VideoOffsetMilliseconds = frameIndex / fps * 1000.0,
                            Width = frame.Width,
                            Height = frame.Height,
                            FileSizeBytes = size,
                            Sha256 = hash
                        });
                        progress?.Report(new FieldVideoFrameExtractionProgress(result, frameIndex));
                    }
                    catch
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        throw;
                    }
                }

                frameIndex++;
                result.DecodedFrames = frameIndex;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Error = ex.GetType().Name + ": " + ex.Message;
        }

        result.CompletedUtc = DateTime.UtcNow;
        return result;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

public sealed class FieldVideoFrameExtractionResult
{
    public string SourceVideoPath { get; set; } = string.Empty;
    public string DestinationRoot { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public double IntervalSeconds { get; set; }
    public long FrameStep { get; set; }
    public int MaximumFrames { get; set; }
    public double FramesPerSecond { get; set; }
    public double? SourceFrameCount { get; set; }
    public long DecodedFrames { get; set; }
    public bool WasCancelled { get; set; }
    public bool WasTruncated { get; set; }
    public string? Error { get; set; }
    public List<FieldVideoExtractedFrame> Frames { get; } = new();
}

public sealed class FieldVideoExtractedFrame
{
    public string FileName { get; set; } = string.Empty;
    public long FrameIndex { get; set; }
    public double VideoOffsetMilliseconds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class FieldVideoFrameExtractionProgress
{
    public FieldVideoFrameExtractionProgress(FieldVideoFrameExtractionResult result, long currentFrameIndex)
    {
        ExtractedFrames = result.Frames.Count;
        DecodedFrames = result.DecodedFrames;
        CurrentFrameIndex = currentFrameIndex;
        CurrentVideoOffsetMilliseconds = currentFrameIndex / result.FramesPerSecond * 1000.0;
    }

    public int ExtractedFrames { get; }
    public long DecodedFrames { get; }
    public long CurrentFrameIndex { get; }
    public double CurrentVideoOffsetMilliseconds { get; }
}
