using System;
using System.Collections.Generic;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Контракт для дополнительных движков сегментации спутникового растра.
    /// Не заменяет четыре существующих этапа векторизации и не присваивает
    /// семантические классы инженерным объектам.
    /// </summary>
    public interface ISatelliteSegmentationEngine : IDisposable
    {
        bool IsReady { get; }
        IReadOnlyList<string> InputNames { get; }
        IReadOnlyList<string> OutputNames { get; }
    }

    /// <summary>
    /// Результат проверки геометрии. Исходные координаты никогда не меняются
    /// валидатором; исправленная геометрия возвращается отдельным кандидатом.
    /// </summary>
    public sealed record SatelliteTopologyReport(
        bool IsValid,
        string Message,
        double Area,
        int CoordinateCount);

    public sealed record SatelliteTopologyRepair(
        bool Success,
        string Message,
        IReadOnlyList<(double X, double Y)> Coordinates);
}
