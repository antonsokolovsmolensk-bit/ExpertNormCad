using Microsoft.ML.OnnxRuntime;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// CPU-провайдер ONNX Runtime. Загружает пользовательскую ONNX-модель,
    /// предоставляет имена входов/выходов и выполнение inference.
    /// Предобработка изображения и интерпретация выходных тензоров зависят
    /// от конкретной модели и намеренно не зашиты в этот универсальный адаптер.
    /// </summary>
    public sealed class OnnxSatelliteSegmentationEngine : ISatelliteSegmentationEngine
    {
        private readonly InferenceSession _session;
        private readonly object _runLock = new();

        public bool IsReady => _session != null;
        public IReadOnlyList<string> InputNames { get; }
        public IReadOnlyList<string> OutputNames { get; }
        public string ModelPath { get; }

        public OnnxSatelliteSegmentationEngine(string modelPath, int intraOpNumThreads = 0)
        {
            if (string.IsNullOrWhiteSpace(modelPath))
                throw new ArgumentException("Не задан путь к ONNX-модели.", nameof(modelPath));

            ModelPath = Path.GetFullPath(modelPath);
            if (!File.Exists(ModelPath))
                throw new FileNotFoundException(
                    "Файл ONNX-модели не найден. Поместите совместимую модель в каталог моделей ExpertNormCAD.",
                    ModelPath);

            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            if (intraOpNumThreads > 0)
                options.IntraOpNumThreads = intraOpNumThreads;

            _session = new InferenceSession(ModelPath, options);
            InputNames = _session.InputMetadata.Keys.ToArray();
            OutputNames = _session.OutputMetadata.Keys.ToArray();
        }

        /// <summary>
        /// Выполняет модель с подготовленными входными тензорами.
        /// Возвращённая коллекция владеет выходными тензорами и должна быть Dispose().
        /// </summary>
        public IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(
            IEnumerable<NamedOnnxValue> inputs)
        {
            if (inputs == null) throw new ArgumentNullException(nameof(inputs));
            lock (_runLock)
                return _session.Run(inputs as IReadOnlyCollection<NamedOnnxValue> ?? inputs.ToArray());
        }

        public void Dispose() => _session.Dispose();
    }
}
