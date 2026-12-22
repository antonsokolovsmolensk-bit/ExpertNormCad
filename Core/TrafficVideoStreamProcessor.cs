using OpenCvSharp;
using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace ExpertNormCAD.Core;

/// <summary>
/// Bounded, sequential CPU video decoder for the isolated Traffic pipeline.
/// Frames are delivered in source order; the consumer owns each frame only for
/// the duration of its callback and must not retain the Mat after returning.
/// The source video is opened read-only and is never modified.
/// </summary>
public static class TrafficVideoStreamProcessor
{
    public static async Task<TrafficVideoStreamResult> ProcessAsync(
        string videoPath,
        Func<TrafficDecodedFrame, CancellationToken, ValueTask> onFrameAsync,
        IProgress<TrafficVideoStreamProgress>? progress = null,
        int bufferCapacity = 3,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Не найден исходный видеофайл.", videoPath);
        ArgumentNullException.ThrowIfNull(onFrameAsync);
        if (bufferCapacity < 1 || bufferCapacity > 32)
            throw new ArgumentOutOfRangeException(nameof(bufferCapacity), "Размер буфера кадров должен быть от 1 до 32.");

        string source = Path.GetFullPath(videoPath);
        var result = new TrafficVideoStreamResult
        {
            SourceVideoPath = source,
            StartedUtc = DateTime.UtcNow,
            BufferCapacity = bufferCapacity
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = Channel.CreateBounded<TrafficDecodedFrame>(new BoundedChannelOptions(bufferCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = true
        });

        Task producer = Task.Run(() =>
        {
            Exception? failure = null;
            try
            {
                using var capture = new VideoCapture(source, VideoCaptureAPIs.ANY);
                if (!capture.IsOpened())
                    throw new InvalidOperationException("OpenCV не смог открыть видео. Проверьте контейнер и установленный кодек.");

                double fps = capture.Get(VideoCaptureProperties.Fps);
                if (!double.IsFinite(fps) || fps <= 0)
                    throw new InvalidOperationException("Видеоконтейнер не сообщил корректную частоту кадров.");

                double rawFrameCount = capture.Get(VideoCaptureProperties.FrameCount);
                result.FramesPerSecond = fps;
                if (double.IsFinite(rawFrameCount) && rawFrameCount > 0)
                    result.SourceFrameCount = rawFrameCount;

                using var decoded = new Mat();
                long frameIndex = 0;
                while (!linked.IsCancellationRequested)
                {
                    if (!capture.Read(decoded) || decoded.Empty())
                        break;

                    var ownedFrame = new TrafficDecodedFrame(
                        decoded.Clone(),
                        frameIndex,
                        frameIndex / fps,
                        decoded.Width,
                        decoded.Height);

                    try
                    {
                        channel.Writer.WriteAsync(ownedFrame, linked.Token).AsTask().GetAwaiter().GetResult();
                    }
                    catch
                    {
                        ownedFrame.Dispose();
                        throw;
                    }

                    frameIndex++;
                    Interlocked.Exchange(ref result.DecodedFrameCount, frameIndex);
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result.WasCancelled = true;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                channel.Writer.TryComplete(failure);
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            {
                using (frame)
                {
                    await onFrameAsync(frame, linked.Token).ConfigureAwait(false);
                    result.ProcessedFrameCount++;
                    progress?.Report(new TrafficVideoStreamProgress(
                        result.DecodedFrameCount,
                        result.ProcessedFrameCount,
                        frame.FrameIndex,
                        frame.TimestampSeconds,
                        result.FramesPerSecond));
                }
            }

            await producer.ConfigureAwait(false);
        }
        catch
        {
            linked.Cancel();
            try { await producer.ConfigureAwait(false); } catch { }
            while (channel.Reader.TryRead(out var pending))
                pending.Dispose();
            throw;
        }
        finally
        {
            if (linked.IsCancellationRequested)
            {
                while (channel.Reader.TryRead(out var pending))
                    pending.Dispose();
            }
            result.WasCancelled |= cancellationToken.IsCancellationRequested;
            result.CompletedUtc = DateTime.UtcNow;
        }

        return result;
    }
}

public sealed class TrafficDecodedFrame : IDisposable
{
    internal TrafficDecodedFrame(Mat image, long frameIndex, double timestampSeconds, int width, int height)
    {
        Image = image;
        FrameIndex = frameIndex;
        TimestampSeconds = timestampSeconds;
        Width = width;
        Height = height;
    }

    /// <summary>Borrowed for the callback lifetime only. Do not retain or dispose.</summary>
    public Mat Image { get; }
    public long FrameIndex { get; }
    public double TimestampSeconds { get; }
    public int Width { get; }
    public int Height { get; }

    public void Dispose() => Image.Dispose();
}

public sealed class TrafficVideoStreamResult
{
    private long _decodedFrameCount;
    public string SourceVideoPath { get; init; } = string.Empty;
    public DateTime StartedUtc { get; init; }
    public DateTime? CompletedUtc { get; set; }
    public double FramesPerSecond { get; set; }
    public double? SourceFrameCount { get; set; }
    public long DecodedFrameCount
    {
        get => Interlocked.Read(ref _decodedFrameCount);
        internal set => Interlocked.Exchange(ref _decodedFrameCount, value);
    }
    public long ProcessedFrameCount { get; set; }
    public int BufferCapacity { get; init; }
    public bool WasCancelled { get; set; }
}

public sealed class TrafficVideoStreamProgress
{
    public TrafficVideoStreamProgress(
        long decodedFrames,
        long processedFrames,
        long currentFrameIndex,
        double currentTimestampSeconds,
        double framesPerSecond)
    {
        DecodedFrames = decodedFrames;
        ProcessedFrames = processedFrames;
        CurrentFrameIndex = currentFrameIndex;
        CurrentTimestampSeconds = currentTimestampSeconds;
        FramesPerSecond = framesPerSecond;
    }

    public long DecodedFrames { get; }
    public long ProcessedFrames { get; }
    public long CurrentFrameIndex { get; }
    public double CurrentTimestampSeconds { get; }
    public double FramesPerSecond { get; }
}
