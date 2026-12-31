using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// CPU-only ONNX Runtime session wrapper. Model-specific preprocessing and output decoding
/// stay in adapters so an ONNX file cannot be silently interpreted using the wrong tensor contract.
/// </summary>
public sealed class TrafficOnnxModelSession : IDisposable
{
    private readonly InferenceSession _session;
    private bool _disposed;

    public TrafficOnnxModelSession(string modelPath, int? intraOpThreads = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("Traffic ONNX model file was not found.", modelPath);

        using var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(intraOpThreads ?? Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2)), 1, 16),
            InterOpNumThreads = 1,
            EnableCpuMemArena = true,
            EnableMemoryPattern = true
        };

        // Microsoft.ML.OnnxRuntime (not the GPU package) uses the CPU execution provider by default.
        _session = new InferenceSession(Path.GetFullPath(modelPath), options);
    }

    public IReadOnlyDictionary<string, NodeMetadata> Inputs
    {
        get { ThrowIfDisposed(); return _session.InputMetadata; }
    }

    public IReadOnlyDictionary<string, NodeMetadata> Outputs
    {
        get { ThrowIfDisposed(); return _session.OutputMetadata; }
    }

    public IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(
        IReadOnlyCollection<NamedOnnxValue> inputs,
        IReadOnlyCollection<string>? outputNames = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(inputs);
        return outputNames is null
            ? _session.Run(inputs)
            : _session.Run(inputs, outputNames);
    }

    public static DenseTensor<float> CreateNchwTensor(
        ReadOnlySpan<float> values, int channels, int height, int width)
    {
        if (channels <= 0 || height <= 0 || width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Tensor dimensions must be positive.");
        int expected = checked(channels * height * width);
        if (values.Length != expected)
            throw new ArgumentException($"Expected {expected} values for [1,{channels},{height},{width}], got {values.Length}.", nameof(values));

        var tensor = new DenseTensor<float>(new[] { 1, channels, height, width });
        values.CopyTo(tensor.Buffer.Span);
        return tensor;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TrafficOnnxModelSession));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _session.Dispose();
        _disposed = true;
    }
}
