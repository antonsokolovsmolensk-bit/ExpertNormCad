using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// DexiNed boundary detector. The model supplies image edges only; it does not
    /// assign object classes and its output is always a reviewable geometry source.
    /// Input contract follows the upstream OpenCV reference: BGR 512x512,
    /// float32 NCHW, channel means 103.5/116.2/123.6.
    /// </summary>
    public sealed class OnnxDexiNedBoundaryEngine : IDisposable
    {
        public const string ModelFileName = "edge_detection_dexined_2024sep.onnx";
        private const int InputSize = 512;
        private readonly InferenceSession _session;
        private readonly string _inputName;
        private readonly string _outputName;
        private readonly object _runLock = new();

        private static readonly Lazy<OnnxDexiNedBoundaryEngine?> DefaultModel =
            new(() =>
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Models", ModelFileName);
                if (!File.Exists(path)) return null;
                try { return new OnnxDexiNedBoundaryEngine(path); }
                catch { return null; }
            });

        public static OnnxDexiNedBoundaryEngine? DefaultInstance => DefaultModel.Value;

        public OnnxDexiNedBoundaryEngine(string modelPath)
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                throw new FileNotFoundException("DexiNed ONNX model was not found.", modelPath);

            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            _session = new InferenceSession(modelPath, options);
            _inputName = _session.InputMetadata.Keys.First();
            _outputName = _session.OutputMetadata.Keys.Last();
        }

        /// <summary>Returns a full-resolution 8-bit edge probability map (0..255).</summary>
        public Mat DetectEdges(Mat sourceBgr)
        {
            if (sourceBgr == null || sourceBgr.Empty())
                throw new ArgumentException("A non-empty BGR raster is required.", nameof(sourceBgr));

            using var resized = new Mat();
            Cv2.Resize(sourceBgr, resized, new Size(InputSize, InputSize), 0, 0, InterpolationFlags.Linear);
            int plane = InputSize * InputSize;
            var input = new float[3 * plane];

            for (int y = 0; y < InputSize; y++)
            {
                for (int x = 0; x < InputSize; x++)
                {
                    Vec3b pixel = resized.At<Vec3b>(y, x);
                    int index = y * InputSize + x;
                    input[index] = pixel.Item0 - 103.5f;
                    input[plane + index] = pixel.Item1 - 116.2f;
                    input[2 * plane + index] = pixel.Item2 - 123.6f;
                }
            }

            var tensor = new DenseTensor<float>(input, new[] { 1, 3, InputSize, InputSize });
            int[] dimensions;
            float[] logits;
            lock (_runLock)
            {
                using var result = _session.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor(_inputName, tensor)
                });
                var output = result.FirstOrDefault(x => x.Name == _outputName)
                    ?? throw new InvalidDataException("DexiNed returned no configured output tensor.");
                var outputTensor = output.AsTensor<float>();
                dimensions = outputTensor.Dimensions.ToArray();
                logits = outputTensor.ToArray();
            }
            if (dimensions.Length < 2)
                throw new InvalidDataException("DexiNed output must contain a two-dimensional edge map.");

            int height = dimensions[^2];
            int width = dimensions[^1];
            if (height <= 0 || width <= 0 || logits.Length < height * width)
                throw new InvalidDataException("DexiNed output tensor dimensions are invalid.");

            // DexiNed returns logits. Match the upstream sigmoid + min/max normalization.
            var probabilities = new float[height * width];
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < probabilities.Length; i++)
            {
                float value = logits[i];
                float probability = value >= 40 ? 1f : value <= -40 ? 0f : 1f / (1f + MathF.Exp(-value));
                probabilities[i] = probability;
                if (probability < min) min = probability;
                if (probability > max) max = probability;
            }

            float range = Math.Max(1e-6f, max - min);
            var bytes = new byte[probabilities.Length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)Math.Clamp((probabilities[i] - min) * 255f / range, 0f, 255f);

            using var smallMap = new Mat(height, width, MatType.CV_8UC1);
            Marshal.Copy(bytes, 0, smallMap.Data, bytes.Length);
            var fullMap = new Mat();
            Cv2.Resize(smallMap, fullMap, sourceBgr.Size(), 0, 0, InterpolationFlags.Linear);
            return fullMap;
        }

        public void Dispose() => _session.Dispose();
    }
}
