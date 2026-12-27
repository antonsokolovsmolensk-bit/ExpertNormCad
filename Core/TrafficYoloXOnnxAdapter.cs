using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>Explicit YOLOX-S ONNX contract. No implicit tensor or color assumptions.</summary>
public sealed record TrafficYoloXModelContract(
    int InputWidth,
    int InputHeight,
    string InputTensorName,
    string OutputTensorName,
    IReadOnlyList<string> ClassNames,
    bool DecodeInInference,
    IReadOnlyList<int> Strides,
    double ConfidenceThreshold = 0.25,
    double NmsThreshold = 0.45,
    bool ClassAgnosticNms = false)
{
    public void Validate()
    {
        if (InputWidth <= 0 || InputHeight <= 0 || string.IsNullOrWhiteSpace(InputTensorName) ||
            string.IsNullOrWhiteSpace(OutputTensorName) || ClassNames is null || ClassNames.Count == 0)
            throw new ArgumentException("YOLOX model contract is incomplete.");
        if (!double.IsFinite(ConfidenceThreshold) || ConfidenceThreshold < 0 || ConfidenceThreshold > 1 ||
            !double.IsFinite(NmsThreshold) || NmsThreshold < 0 || NmsThreshold > 1)
            throw new ArgumentOutOfRangeException(nameof(ConfidenceThreshold));
        if (!DecodeInInference && (Strides is null || Strides.Count == 0 || Strides.Any(s => s <= 0)))
            throw new ArgumentException("Raw YOLOX output requires positive strides.");
    }
}

public readonly record struct TrafficLetterboxTransform(
    int SourceWidth, int SourceHeight, int TargetWidth, int TargetHeight,
    double Scale, int PadLeft, int PadTop)
{
    public (double X, double Y) ToSource(double x, double y) =>
        (Math.Clamp((x - PadLeft) / Scale, 0, SourceWidth),
         Math.Clamp((y - PadTop) / Scale, 0, SourceHeight));
}

public sealed record TrafficYoloXDetection(TrafficBoundingBox Box, double Confidence, int ClassId, string Label);

/// <summary>
/// YOLOX-S adapter. Input pixels are BGR8; standard ValTransform uses BGR NCHW float [0,255] with top-left letterbox. Output tensor is [1,N,5+C]
/// in YOLOX xywh/objectness/class-score format. Raw-head decoding uses grid/stride.
/// </summary>
public sealed class TrafficYoloXOnnxAdapter
{
    private readonly TrafficYoloXModelContract _contract;
    public TrafficYoloXOnnxAdapter(TrafficYoloXModelContract contract)
    {
        _contract = contract ?? throw new ArgumentNullException(nameof(contract));
        _contract.Validate();
    }

    public (float[] Nchw, TrafficLetterboxTransform Transform) PreprocessBgr(
        ReadOnlySpan<byte> bgr, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || bgr.Length != checked(sourceWidth * sourceHeight * 3))
            throw new ArgumentException("BGR buffer dimensions do not match the supplied pixel data.", nameof(bgr));

        double scale = Math.Min((double)_contract.InputWidth / sourceWidth, (double)_contract.InputHeight / sourceHeight);
        int resizedWidth = Math.Clamp((int)(sourceWidth * scale), 1, _contract.InputWidth);
        int resizedHeight = Math.Clamp((int)(sourceHeight * scale), 1, _contract.InputHeight);
        // Official YOLOX ValTransform places the resized image at the top-left; padding is right/bottom.
        int padLeft = 0;
        int padTop = 0;
        var output = new float[checked(3 * _contract.InputWidth * _contract.InputHeight)];
        // Official YOLOX ValTransform: OpenCV BGR order, float32 values in [0,255], no normalization.
        Array.Fill(output, 114f);
        for (int y = 0; y < resizedHeight; y++)
        {
            double sy = Math.Clamp((y + 0.5) * sourceHeight / resizedHeight - 0.5, 0, sourceHeight - 1);
            int y0 = (int)Math.Floor(sy);
            int y1 = Math.Min(sourceHeight - 1, y0 + 1);
            double fy = sy - y0;
            for (int x = 0; x < resizedWidth; x++)
            {
                double sx = Math.Clamp((x + 0.5) * sourceWidth / resizedWidth - 0.5, 0, sourceWidth - 1);
                int x0 = (int)Math.Floor(sx);
                int x1 = Math.Min(sourceWidth - 1, x0 + 1);
                double fx = sx - x0;
                int dst = (y + padTop) * _contract.InputWidth + x + padLeft;
                for (int channel = 0; channel < 3; channel++)
                {
                    int bgrChannel = channel;
                    double p00 = bgr[(y0 * sourceWidth + x0) * 3 + bgrChannel];
                    double p01 = bgr[(y0 * sourceWidth + x1) * 3 + bgrChannel];
                    double p10 = bgr[(y1 * sourceWidth + x0) * 3 + bgrChannel];
                    double p11 = bgr[(y1 * sourceWidth + x1) * 3 + bgrChannel];
                    double top = p00 + (p01 - p00) * fx;
                    double bottom = p10 + (p11 - p10) * fx;
                    output[channel * _contract.InputWidth * _contract.InputHeight + dst] =
                        (float)(top + (bottom - top) * fy);
                }
            }
        }

        return (output, new TrafficLetterboxTransform(sourceWidth, sourceHeight,
            _contract.InputWidth, _contract.InputHeight, scale, padLeft, padTop));
    }

    public IReadOnlyList<TrafficYoloXDetection> Decode(
        ReadOnlySpan<float> output, int candidateCount, TrafficLetterboxTransform transform)
    {
        int classCount = _contract.ClassNames.Count;
        int rowWidth = 5 + classCount;
        if (candidateCount < 0 || output.Length != checked(candidateCount * rowWidth))
            throw new ArgumentException($"Expected YOLOX output [1,{candidateCount},{rowWidth}].", nameof(output));
        if (transform.TargetWidth != _contract.InputWidth || transform.TargetHeight != _contract.InputHeight ||
            transform.SourceWidth <= 0 || transform.SourceHeight <= 0 || transform.Scale <= 0)
            throw new ArgumentException("Letterbox transform does not match model contract.", nameof(transform));

        if (!_contract.DecodeInInference)
        {
            int expected = _contract.Strides.Sum(stride => checked((_contract.InputWidth / stride) * (_contract.InputHeight / stride)));
            if (_contract.Strides.Any(stride => _contract.InputWidth % stride != 0 || _contract.InputHeight % stride != 0) || candidateCount != expected)
                throw new ArgumentException($"Raw YOLOX tensor has {candidateCount} candidates; contract requires {expected}.", nameof(candidateCount));
        }
        var candidates = new List<TrafficYoloXDetection>();
        int candidateIndex = 0;
        foreach (int stride in _contract.DecodeInInference ? new[] { 0 } : _contract.Strides)
        {
            int gridWidth = stride == 0 ? 0 : _contract.InputWidth / stride;
            int gridHeight = stride == 0 ? 0 : _contract.InputHeight / stride;
            int count = stride == 0 ? candidateCount : checked(gridWidth * gridHeight);
            for (int cell = 0; cell < count && candidateIndex < candidateCount; cell++, candidateIndex++)
            {
                int offset = candidateIndex * rowWidth;
                double cx = output[offset], cy = output[offset + 1], width = output[offset + 2], height = output[offset + 3];
                if (stride != 0)
                {
                    int gx = cell % gridWidth, gy = cell / gridWidth;
                    cx = (cx + gx) * stride; cy = (cy + gy) * stride;
                    width = Math.Exp(Math.Clamp(width, -20, 20)) * stride;
                    height = Math.Exp(Math.Clamp(height, -20, 20)) * stride;
                }
                double objectness = output[offset + 4];
                if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(width) || !double.IsFinite(height) ||
                    !double.IsFinite(objectness) || width <= 0 || height <= 0) continue;

                int bestClass = -1;
                double bestClassScore = double.NegativeInfinity;
                for (int c = 0; c < classCount; c++)
                {
                    double score = output[offset + 5 + c];
                    if (double.IsFinite(score) && score > bestClassScore) { bestClassScore = score; bestClass = c; }
                }
                double confidence = objectness * bestClassScore;
                if (bestClass < 0 || !double.IsFinite(confidence) || confidence < _contract.ConfidenceThreshold) continue;
                var topLeft = transform.ToSource(cx - width * 0.5, cy - height * 0.5);
                var bottomRight = transform.ToSource(cx + width * 0.5, cy + height * 0.5);
                var box = new TrafficBoundingBox(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
                if (box.IsValid)
                    candidates.Add(new TrafficYoloXDetection(box, confidence, bestClass, _contract.ClassNames[bestClass]));
            }
        }

        if (candidateIndex != candidateCount)
            throw new InvalidOperationException("YOLOX decoder did not consume the complete output tensor.");
        return ApplyNms(candidates);
    }

    private IReadOnlyList<TrafficYoloXDetection> ApplyNms(IEnumerable<TrafficYoloXDetection> detections)
    {
        const double crossClassCarTruckIouThreshold = 0.65;
        var kept = new List<TrafficYoloXDetection>();
        foreach (var item in detections.OrderByDescending(d => d.Confidence))
        {
            bool suppressed = kept.Any(existing =>
            {
                double iou = existing.Box.IntersectionOverUnion(item.Box);
                if (iou <= _contract.NmsThreshold) return false;
                if (_contract.ClassAgnosticNms || existing.ClassId == item.ClassId) return true;

                // Preserve the normal class-aware NMS threshold for same-class duplicates;
                // cross-class car/truck suppression is deliberately weaker at IoU 0.65.
                bool carTruckPair =
                    (string.Equals(existing.Label, "car", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(item.Label, "truck", StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(existing.Label, "truck", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(item.Label, "car", StringComparison.OrdinalIgnoreCase));
                return carTruckPair && iou >= crossClassCarTruckIouThreshold &&
                    existing.Confidence - item.Confidence >= 0.08;
            });
            if (!suppressed) kept.Add(item);
        }
        return kept;
    }
}

/// <summary>Provenance and cryptographic identity required before a model can be activated.</summary>
public sealed record TrafficYoloXModelManifest(
    string Architecture, string ModelVersion, string Sha256,
    string TrainingDatasetProvenance, string TrainingDatasetLicense, string ExportFlags,
    TrafficYoloXModelContract Contract)
{
    public void VerifyModelFile(string modelPath)
    {
        if (!string.Equals(Architecture, "YOLOX-S", StringComparison.Ordinal))
            throw new InvalidDataException("Only the explicitly selected YOLOX-S architecture is accepted.");
        if (string.IsNullOrWhiteSpace(ModelVersion) || string.IsNullOrWhiteSpace(TrainingDatasetProvenance) ||
            string.IsNullOrWhiteSpace(TrainingDatasetLicense) || string.IsNullOrWhiteSpace(ExportFlags))
            throw new InvalidDataException("Model provenance, license and export flags are mandatory.");
        if (Sha256 is null || Sha256.Length != 64 || Sha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Model manifest SHA-256 must contain exactly 64 hexadecimal characters.");
        Contract.Validate();
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("YOLOX-S ONNX model file was not found.", modelPath);
        using var stream = File.OpenRead(modelPath);
        string actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        if (!string.Equals(actual, Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"YOLOX-S model SHA-256 mismatch. Expected {Sha256}, got {actual}.");
    }

    public void ValidateSession(TrafficOnnxModelSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.Inputs.TryGetValue(Contract.InputTensorName, out var input) ||
            !session.Outputs.ContainsKey(Contract.OutputTensorName))
            throw new InvalidDataException("YOLOX-S ONNX tensor names do not match the manifest.");
        var dims = input.Dimensions;
        if (dims.Length != 4 || (dims[0] > 0 && dims[0] != 1) ||
            (dims[1] > 0 && dims[1] != 3) ||
            (dims[2] > 0 && dims[2] != Contract.InputHeight) ||
            (dims[3] > 0 && dims[3] != Contract.InputWidth))
            throw new InvalidDataException("YOLOX-S ONNX input must match NCHW [1,3,H,W] in the manifest.");
    }
}
