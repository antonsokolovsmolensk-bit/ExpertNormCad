using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Core
{
    public enum IssueSeverity
    {
        Info,
        Warning,
        Critical
    }

    public enum IssueCategory
    {
        LoadsAndGeology,
        HydraulicsAndStormDrain,
        NetworkRoutingAndGost,
        BalanceHoldersAndTu,
        ContractAndTender,
        EstimatesAndVolumes,
        NormativesAndText
    }

    public enum EngineeringWorkStatus
    {
        Existing,
        Projected,
        Dismantled
    }

    public sealed class SenderCompanyHeader
    {
        public string CompanyName { get; set; } = "ООО «Проектно-изыскательская компания»";
        public string RequisitesLine { get; set; } = "ИНН / КПП, ОГРН, г. Владивосток, тел., e-mail";
        public string SignerPosition { get; set; } = "Главный инженер проекта";
        public string SignerFullName { get; set; } = "А. Соколов";
        public bool IsExtractedFromDocs { get; set; }
    }

    public sealed class CadLayerState
    {
        public string LayerName { get; set; } = string.Empty;
        public string NetworkType { get; set; } = string.Empty;
        public EngineeringWorkStatus WorkStatus { get; set; } = EngineeringWorkStatus.Existing;
        public bool IsVisible { get; set; } = true;
        public int EntityCount { get; set; }

        public string StatusDisplayName => WorkStatus switch
        {
            EngineeringWorkStatus.Projected => "Проектируемые",
            EngineeringWorkStatus.Dismantled => "Демонтируемые",
            _ => "Существующие"
        };

        public static EngineeringWorkStatus DetectStatusFromLayerName(string layerName)
        {
            if (string.IsNullOrWhiteSpace(layerName)) return EngineeringWorkStatus.Existing;
            string l = layerName.ToLowerInvariant();
            if (l.Contains("демонт") || l.Contains("дем_") || l.Contains("снос") || l.Contains("вынос") || l.Contains("ликвид"))
                return EngineeringWorkStatus.Dismantled;
            if (l.StartsWith("пр_") || l.StartsWith("пр ") || l.Contains("_пр") || l.StartsWith("апр_") ||
                l.Contains("проект") || l.Contains("нов_") || l.Contains("proposed") || l.Contains("new"))
                return EngineeringWorkStatus.Projected;
            return EngineeringWorkStatus.Existing;
        }
    }
    public sealed class UnifiedProjectModel
    {
        public string ProjectName { get; set; } = "Новый проект";
        /// <summary>
        /// Stable link to CompanyObjectCard.ObjectId. Empty for legacy/unassigned projects;
        /// never derive this key from ProjectName or object display name.
        /// </summary>
        public string ObjectId { get; set; } = string.Empty;
        /// <summary>Сдвиг спутниковой подложки, сохранённый в конкретном проекте (метры МСК-25).</summary>
        public double SatelliteCalibrationShiftE { get; set; }
        public double SatelliteCalibrationShiftN { get; set; }
        /// <summary>Точная строка CoordSys из MapInfo MIF; координаты не преобразуются автоматически.</summary>
        public string MapInfoCoordSys { get; set; } = string.Empty;
        /// <summary>Система высот проекта (например, Балтийская 1977); пусто означает неизвестно.</summary>
        public string VerticalCoordinateSystem { get; set; } = string.Empty;
        /// <summary>Знаменатель масштаба цифрового инженерно-топографического плана.</summary>
        public int MapScaleDenominator { get; set; } = 500;
        /// <summary>Высота сечения рельефа в метрах; 0 означает не задано.</summary>
        public double ContourIntervalMeters { get; set; } = 0.0;
        public string SurveyDate { get; set; } = string.Empty;
        public string SurveyMethod { get; set; } = string.Empty;
        public string SurveyOrganization { get; set; } = string.Empty;
        public string ServerSyncFolder { get; set; } = string.Empty;
        public string Region { get; set; } = "г. Владивосток / Приморский край";
        public double FrostDepthMeters { get; set; } = 1.65;
        public double RainIntensityQ20 { get; set; } = 115.0;
        public double SeismicIntensityPoints { get; set; } = 7.0;
        public double SnowLoadKPa { get; set; } = 1.8;
        public double WindPressureKPa { get; set; } = 0.73;

        public bool ShowSatelliteMap { get; set; } = true; // спутник включён по умолчанию: флаг не сохранялся в проект и гас после перезапуска
        public bool Is3DViewMode { get; set; } = false;
        public double VerticalExaggeration3D { get; set; } = 3.0;

        public List<(double X, double Y)> ProjectBoundaryPolygon { get; } = new();
        public double BoundaryBufferMeters { get; set; } = 5.0;

        public SenderCompanyHeader SenderHeader { get; set; } = new();
        public List<CadLayerState> LayerStates { get; } = new();
        public List<string> LoadedFolderPaths { get; } = new();
        public List<LoadedSourceFile> SourceFiles { get; } = new();
        public List<OrthophotoLayer> Orthophotos { get; } = new();
        public List<SoilLayerRecord> SoilLayers { get; } = new();
        public List<BoreholeRecord> Boreholes { get; } = new();
        public List<StructuralLoadRecord> StructuralLoads { get; } = new();
        public List<CadPolylineEntity> CadEntities { get; } = new();
        /// <summary>Сохранённые высотные наблюдения и ручная классификация DSM/DTM.</summary>
        public List<ProjectSurfaceObservation> SurfaceObservations { get; } = new();
        /// <summary>Надписи чертежа (TEXT/MTEXT/ATTRIB): отметки, подписи, пикеты.</summary>
        public List<CadTextLabel> TextLabels { get; } = new();
        public List<EstimatePositionRecord> EstimateItems { get; } = new();
        public List<PirEstimateItem> PirEstimateItems { get; } = new();
        public List<ProjectTaskAssignment> TaskAssignments { get; } = new();
        public List<ReportDocumentSection> ReportSections { get; } = new();
        public List<BalanceHolderRequirement> BalanceHolders { get; } = new();
        public List<ContractRiskItem> ContractRisks { get; } = new();
        public List<AuditIssueAndImprovement> AuditResults { get; } = new();
        /// <summary>Общая пространственная сцена фотограмметрии и полевых наблюдений; сохраняется внутри файла проекта.</summary>
        public SpatialReconstructionScene SpatialScene { get; set; } = new();

        public bool IsPointInsideProjectBoundary(double x, double y, double extraBuffer = 0.0)
        {
            if (ProjectBoundaryPolygon.Count < 3) return true;
            double minX = ProjectBoundaryPolygon.Min(p => p.X) - BoundaryBufferMeters - extraBuffer;
            double maxX = ProjectBoundaryPolygon.Max(p => p.X) + BoundaryBufferMeters + extraBuffer;
            double minY = ProjectBoundaryPolygon.Min(p => p.Y) - BoundaryBufferMeters - extraBuffer;
            double maxY = ProjectBoundaryPolygon.Max(p => p.Y) + BoundaryBufferMeters + extraBuffer;
            if (x < minX || x > maxX || y < minY || y > maxY) return false;

            bool inside = false;
            for (int i = 0, j = ProjectBoundaryPolygon.Count - 1; i < ProjectBoundaryPolygon.Count; j = i++)
            {
                double xi = ProjectBoundaryPolygon[i].X, yi = ProjectBoundaryPolygon[i].Y;
                double xj = ProjectBoundaryPolygon[j].X, yj = ProjectBoundaryPolygon[j].Y;
                if (((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / (yj - yi + 1e-12) + xi))
                    inside = !inside;
            }
            return inside;
        }

        public void RemoveSourceFileCompletely(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return;
            SourceFiles.RemoveAll(f => f.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            CadEntities.RemoveAll(e => e.SourceFileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            SurfaceObservations.RemoveAll(p =>
                string.Equals((p.Source ?? string.Empty).Split('|')[0].Trim(), fileName, StringComparison.OrdinalIgnoreCase));
            TextLabels.RemoveAll(t => t.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            SoilLayers.RemoveAll(s => s.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            StructuralLoads.RemoveAll(l => l.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            EstimateItems.RemoveAll(e => e.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            ReportSections.RemoveAll(r => r.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            BalanceHolders.RemoveAll(b => b.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            ContractRisks.RemoveAll(c => c.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            AuditResults.RemoveAll(a => a.SourceFileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            RebuildLayerStatesFromEntities();
        }

        /// <summary>
        /// Вспомогательные слои (ППР / ОТС / ТБЭ / вспомогательные сооружения) загружаются в проект,
        /// но по умолчанию скрыты, чтобы не накладываться на основную схему объекта.
        /// </summary>
        public static bool IsAuxiliaryLayerName(string? layerName)
        {
            if (string.IsNullOrWhiteSpace(layerName)) return false;
            if (layerName.Contains("вспомогат", StringComparison.OrdinalIgnoreCase)) return true;
            return Regex.IsMatch(layerName, @"(?<![А-ЯЁA-Z0-9])(?:ППР|ОТС|ТБЭ)(?![А-ЯЁA-Z0-9])", RegexOptions.IgnoreCase);
        }

        public void RebuildLayerStatesFromEntities()
        {
            // Без ToDictionary: повторяющиеся имена слоёв (в т. ч. различающиеся регистром)
            // больше не приводят к ArgumentException «An item with the same key has already been added».
            lock (LayerStates)
            {
                var prevVisibility = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var layer in LayerStates)
                {
                    if (!string.IsNullOrEmpty(layer.LayerName))
                        prevVisibility[layer.LayerName] = layer.IsVisible;
                }

                LayerStates.Clear();
                foreach (var grp in CadEntities
                    .Where(e => !string.IsNullOrEmpty(e.LayerName))
                    .GroupBy(e => e.LayerName, StringComparer.OrdinalIgnoreCase))
                {
                    var first = grp.First();
                    LayerStates.Add(new CadLayerState
                    {
                        LayerName = grp.Key,
                        NetworkType = first.NetworkType,
                        WorkStatus = first.WorkStatus,
                        EntityCount = grp.Count(),
                        IsVisible = prevVisibility.TryGetValue(grp.Key, out bool vis)
                            ? vis
                            : !IsAuxiliaryLayerName(grp.Key)
                    });
                }
            }
        }
    }
    public sealed class OrthophotoLayer
    {
        public string FilePath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public double PixelSizeX { get; set; } = 0.1;
        public double PixelSizeY { get; set; } = -0.1;
        public double TopLeftX { get; set; }
        public double TopLeftY { get; set; }
        public bool IsVisible { get; set; } = true;
    }

    public sealed class LoadedSourceFile
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string FormatType { get; set; } = string.Empty;
        public string DetectedDiscipline { get; set; } = string.Empty;
        public DateTime LoadedAt { get; set; } = DateTime.Now;
        public string Summary { get; set; } = string.Empty;
        public bool IsIncluded { get; set; } = true;
        public long FileSizeBytes { get; set; }
        public DateTime LastWriteTimeUtc { get; set; }
    }

    public sealed class SoilLayerRecord
    {
        public string IgeCode { get; set; } = string.Empty;
        public string SoilName { get; set; } = string.Empty;
        public double DeformationModulusMPa { get; set; }
        public double DensityKnM3 { get; set; }
        public double CohesionKPa { get; set; }
        public double FrictionAngleDeg { get; set; }
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class BoreholeRecord
    {
        public string BoreholeId { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public double MouthZ { get; set; }
        public double DepthMeters { get; set; } = 10.0;
        public double GroundwaterDepthM { get; set; }
        public bool IsIncludedInEstimate { get; set; } = true;
    }

    public sealed class StructuralLoadRecord
    {
        public string LoadId { get; set; } = string.Empty;
        public string LoadClass { get; set; } = "НК-100 / А14";
        public string StationPicket { get; set; } = string.Empty;
        public double VerticalForceKn { get; set; }
        public double MomentXKnM { get; set; }
        public double MomentYKnM { get; set; }
        public double PressureOnSoilKPa { get; set; }
        public string SourceSoftware { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class CadPolylineEntity
    {
        /// <summary>Видимость конкретного объекта (переключается галочкой файла-источника).</summary>
        public bool IsVisible { get; set; } = true;

        /// <summary>DXF polyline closure flag; retained independently of an explicit repeated first vertex.</summary>
        public bool IsClosed { get; set; }

        public string Material { get; set; } = string.Empty;
        public string HandleId { get; set; } = string.Empty;
        /// <summary>Внешний код объекта из импортированной ГИС/САПР; не подменяет Material.</summary>
        public string ExternalCode { get; set; } = string.Empty;
        public string ExternalCodeSystem { get; set; } = string.Empty;
        public string NormativeSymbolNumber { get; set; } = string.Empty;
        public string NormativeSource { get; set; } = string.Empty;
        /// <summary>True only for a source CAD POINT entity; excludes one-vertex helper geometry from DTM/DSM.</summary>
        public bool IsSurveyPoint { get; set; }
        public string LayerName { get; set; } = string.Empty;
        /// <summary>Исходный слой импортированного файла; LayerName хранит нормализованный слой проекта.</summary>
        public string OriginalLayerName { get; set; } = string.Empty;
        public string SourceFileName { get; set; } = string.Empty;
        public string NetworkType { get; set; } = "Прочие объекты / Контуры";

        /// <summary>Семантика объекта в формате ГИС: «код=значение;…».</summary>
        public string BlockName { get; set; } = string.Empty;
        /// <summary>Полевая семантика объекта (число кабелей КЛ, номер ТП, ОВТ/ОНТ и т.п.).</summary>
        public string FieldSemantics { get; set; } = string.Empty;
        public EngineeringWorkStatus WorkStatus { get; set; } = EngineeringWorkStatus.Existing;
        public string BalanceHolder { get; set; } = "Не определён";
        public double DiameterMm { get; set; }
        public double SlopePermille { get; set; }
        public double InvertDepthM { get; set; }
        public bool IsProposedOptimization { get; set; }
        public bool IsEngineeringNetwork { get; set; }
        public bool IsUserEdited { get; set; }
        /// <summary>Ширина коридора, если линия получена из контура (0 — обычная ось).</summary>
        public double CorridorWidthM { get; set; }
        public List<(double X, double Y)> Points { get; } = new();
        public List<double> PointZ { get; } = new();
        /// <summary>Per-vertex marker distinguishing an explicitly measured Z=0 from a missing DXF Z code.</summary>
        public List<bool> PointZIsExplicit { get; } = new();
    }

    /// <summary>Текстовая надпись чертежа: отметка высоты, подпись, пикет, марка.</summary>
    /// <summary>Persisted surface observation and operator class; derived TIN/rasters can be rebuilt from this data.</summary>
    public sealed class ProjectSurfaceObservation
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public string ClassName { get; set; } = "Unknown";
        public string Source { get; set; } = string.Empty;
    }

    public sealed class CadTextLabel
    {
        public bool IsVisible { get; set; } = true;

        public string Text { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public double Height { get; set; }
        public double RotationDeg { get; set; }
        public string LayerName { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class EstimatePositionRecord
    {
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public double Quantity { get; set; }
        public double UnitPrice { get; set; }
        public double TotalCost { get; set; }
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class PirEstimateItem
    {
        public string SectionCode { get; set; } = string.Empty;
        public string WorkName { get; set; } = string.Empty;
        public string Unit { get; set; } = "шт.";
        public double NormativeQuantity { get; set; }
        public double EditableQuantity { get; set; }
        public double UnitRateRub { get; set; }
        public double RegionalCoeff { get; set; } = 1.0;
        public bool IsIncluded { get; set; } = true;
        public double TotalRub => IsIncluded ? Math.Round(EditableQuantity * UnitRateRub * RegionalCoeff, 2) : 0.0;
    }

    public sealed class ProjectTaskAssignment
    {
        public string SectionCode { get; set; } = string.Empty;
        public string TaskTitle { get; set; } = string.Empty;
        public string AssigneeName { get; set; } = string.Empty;
        public string AssigneeEmail { get; set; } = string.Empty;
        public string Status { get; set; } = "Ожидает исходных данных";
        public string MissingDataNote { get; set; } = string.Empty;
    }

    public sealed class ReportDocumentSection
    {
        public string SourceFile { get; set; } = string.Empty;
        public int PageOrSectionNumber { get; set; }
        public string Title { get; set; } = string.Empty;
        public string RawText { get; set; } = string.Empty;
    }

    public sealed class BalanceHolderRequirement
    {
        public string OrganizationName { get; set; } = string.Empty;
        public string FacilityName { get; set; } = string.Empty;
        public string DocumentNumberAndDate { get; set; } = string.Empty;
        public string IncomingRefNumberAndDate { get; set; } = "На № ______ от __.__.202_ г.";
        public string ValidUntil { get; set; } = string.Empty;
        public string RequestedMethod { get; set; } = "Кабельная канализация / Грунт";
        public string RequirementSummary { get; set; } = string.Empty;
        public double EstimatedLengthM { get; set; } = 100.0;
        public double CalculatedCostRub { get; set; }
        public bool IsAccepted { get; set; }
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class ContractRiskItem
    {
        public string ClauseTitle { get; set; } = string.Empty;
        public string RiskDescription { get; set; } = string.Empty;
        public string ProposedAction { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
    }

    public sealed class AuditIssueAndImprovement
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public IssueSeverity Severity { get; set; }
        public IssueCategory Category { get; set; }
        public string BalanceHolderTag { get; set; } = "Общие";
        public string Location { get; set; } = string.Empty;
        public string NormativeReference { get; set; } = string.Empty;
        public string ProblemDescription { get; set; } = string.Empty;
        public string WasValue { get; set; } = string.Empty;
        public string ProposedImprovement { get; set; } = string.Empty;
        public string SourceFileName { get; set; } = string.Empty;
        public int SourcePageNumber { get; set; }
        public string DocumentExcerpt { get; set; } = string.Empty;
        public string ActionButtonTitle { get; set; } = "Принять решение";
        public string ActionCode { get; set; } = "ACCEPT_TEXT";
        public bool HasCoordinates { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public bool IsApplied { get; set; }
        public bool IsIgnored { get; set; }

        public bool CanApplyGraphically
        {
            get => ActionCode == "DRAW_ROUTE_90";
            set => ActionCode = value ? "DRAW_ROUTE_90" : "ACCEPT_TEXT";
        }
    }

    /// <summary>
    /// Persisted manifest for the unified spatial reconstruction. It stores provenance and
    /// registration metadata; large point clouds/meshes remain external derived files.
    /// </summary>
    public sealed class SpatialReconstructionScene
    {
        public int SchemaVersion { get; set; } = 1;
        public string ProjectCoordinateSystem { get; set; } = "МСК-25, зона 1";
        public string ProjectVerticalDatum { get; set; } = string.Empty;
        public string RegistrationStatus { get; set; } = "Unregistered";
        public List<SpatialSourceRecord> Sources { get; set; } = new();
        public List<SpatialPointObservation> PointObservations { get; set; } = new();
        public List<SpatialTrajectoryRecord> Trajectories { get; set; } = new();
        public List<SpatialControlPoint> ControlPoints { get; set; } = new();
        public List<SpatialRegistrationRecord> Registrations { get; set; } = new();
        public List<SpatialGeometryProduct> GeometryProducts { get; set; } = new();
        /// <summary>Stable per-base-station display colors; independent of point-quality thresholds.</summary>
        public List<SpatialBaseStationAppearance> BaseStationAppearances { get; set; } = new();
        /// <summary>Configurable warning/critical thresholds for reported field-point accuracy, shared by all stations.</summary>
        public SpatialPointQualitySettings PointQualitySettings { get; set; } = new();
    }

    /// <summary>Persistent visual identity for one GNSS base station. Color is presentation only.</summary>
    public sealed class SpatialBaseStationAppearance
    {
        public string StationId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ColorHex { get; set; } = "#2F80ED";
        public bool IsVisible { get; set; } = true;
    }

    /// <summary>One imported field or photogrammetric source; disabled until explicitly enabled by the user.</summary>
    public sealed class SpatialSourceRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string SourceKind { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string OriginalPath { get; set; } = string.Empty;
        public string ProjectRelativePath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public bool HasPlanCoordinates { get; set; }
        public double Easting { get; set; }
        public double Northing { get; set; }
        public double? HeightM { get; set; }
        public double? HeadingDeg { get; set; }
        public string ImportAdapter { get; set; } = string.Empty;
        public string ImportStatus { get; set; } = "Discovered";
        public bool IsIncluded { get; set; }
        public DateTime? CaptureStartUtc { get; set; }
        public DateTime? CaptureEndUtc { get; set; }
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>Default point-quality thresholds in centimetres; boundary semantics are defined by SpatialPointAccuracyEngine.</summary>
    public sealed class SpatialPointQualitySettings
    {
        public int SchemaVersion { get; set; } = 1;
        public double PlanGreenMaxCm { get; set; } = 4.0;
        public double PlanYellowMaxCm { get; set; } = 6.0;
        public double PlanBlueMaxCm { get; set; } = 8.0;
        public double HeightGreenMaxCm { get; set; } = 4.0;
        public double HeightYellowMaxCm { get; set; } = 6.0;
        public double HeightBlueMaxCm { get; set; } = 10.0;
        public string GreenColorHex { get; set; } = "#2EAD62";
        public string YellowColorHex { get; set; } = "#FACC15";
        public string BlueColorHex { get; set; } = "#3B82F6";
        public string RedColorHex { get; set; } = "#EF4444";
        public string UnknownColorHex { get; set; } = "#9CA3AF";
        public bool ExcludeRedHeightPointsFromDtm { get; set; } = true;
        public bool IncludeUnknownHeightPointsInDtm { get; set; } = false;
    }

    /// <summary>Semantic LandStar point observation and its verified media links.</summary>
    public sealed class SpatialPointObservation
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string SourceId { get; set; } = string.Empty;
        public string PointId { get; set; } = string.Empty;
        public string PointCode { get; set; } = string.Empty;
        /// <summary>Explicit GNSS base-station identifier; empty when the source does not identify a station.</summary>
        public string BaseStationId { get; set; } = string.Empty;
        public double Easting { get; set; }
        public double Northing { get; set; }
        public double? Height { get; set; }
        /// <summary>Controller-reported plan and height uncertainty in metres; null means not supplied.</summary>
        public double? PlanAccuracyM { get; set; }
        public double? HeightAccuracyM { get; set; }
        /// <summary>Optional raw per-axis standard deviations; kept separate from controller summary accuracy.</summary>
        public double? SigmaEastM { get; set; }
        public double? SigmaNorthM { get; set; }
        public double? SigmaHeightM { get; set; }
        /// <summary>Measured pole/receiver tilt if supplied by the controller, in degrees.</summary>
        public double? TiltDeg { get; set; }
        public string AccuracyValueKind { get; set; } = string.Empty;
        public string AccuracySourceField { get; set; } = string.Empty;
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public DateTime? MeasuredAtUtc { get; set; }
        public string LowerCameraMediaSourceId { get; set; } = string.Empty;
        public string FrontCameraMediaSourceId { get; set; } = string.Empty;
        public string MediaLinkStatus { get; set; } = "Unresolved";
        public string RawRecordReference { get; set; } = string.Empty;
    }

    /// <summary>Georeferenced trajectory sampled from an existing video/GNSS track.</summary>
    public sealed class SpatialTrajectoryRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string SourceId { get; set; } = string.Empty;
        public string DeviceKind { get; set; } = string.Empty;
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public List<SpatialTrajectorySample> Samples { get; set; } = new();
    }

    public sealed class SpatialTrajectorySample
    {
        public DateTime TimestampUtc { get; set; }
        public double VideoOffsetSec { get; set; }
        public double Easting { get; set; }
        public double Northing { get; set; }
        public double? HeightM { get; set; }
        public double HeadingDeg { get; set; }
        public double SpeedMps { get; set; }
        public int FixQuality { get; set; }
        public double Dop { get; set; }
    }

    /// <summary>Ground control or independent check point. A point must not serve both roles.</summary>
    public sealed class SpatialControlPoint
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string PointName { get; set; } = string.Empty;
        public double Easting { get; set; }
        public double Northing { get; set; }
        public double Height { get; set; }
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public double? SigmaE { get; set; }
        public double? SigmaN { get; set; }
        public double? SigmaZ { get; set; }
        public bool UseForAdjustment { get; set; }
        public bool UseAsIndependentCheck { get; set; }
        public string SourceId { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>Persisted registration/adjustment result with explicit quality and datum provenance.</summary>
    public sealed class SpatialRegistrationRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string Engine { get; set; } = string.Empty;
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public string Status { get; set; } = "Unverified";
        public List<string> SourceIds { get; set; } = new();
        public List<string> AdjustmentPointIds { get; set; } = new();
        public List<string> IndependentCheckPointIds { get; set; } = new();
        public double? RmsE { get; set; }
        public double? RmsN { get; set; }
        public double? RmsZ { get; set; }
        public double? MaxHorizontalResidual { get; set; }
        public double? MaxVerticalResidual { get; set; }
        public string ReportPath { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>External derived cloud/mesh/orthophoto product and its provenance.</summary>
    public sealed class SpatialGeometryProduct
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string ProductKind { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string FilePath { get; set; } = string.Empty;
        public string CoordinateSystem { get; set; } = string.Empty;
        public string VerticalDatum { get; set; } = string.Empty;
        public string RegistrationId { get; set; } = string.Empty;
        public List<string> SourceIds { get; set; } = new();
        public bool IsIncluded { get; set; }
        public string GeometryStatus { get; set; } = "Preview";
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>
    /// Validates scene referential integrity and prevents an unadjusted preview from being
    /// represented as a verified georeferenced product.
    /// </summary>
    public static class SpatialSceneValidator
    {
        public static List<string> Validate(SpatialReconstructionScene? scene)
        {
            var errors = new List<string>();
            if (scene is null)
            {
                errors.Add("Spatial scene is missing.");
                return errors;
            }

            var sources = scene.Sources ?? new List<SpatialSourceRecord>();
            var observations = scene.PointObservations ?? new List<SpatialPointObservation>();
            var trajectories = scene.Trajectories ?? new List<SpatialTrajectoryRecord>();
            var controls = scene.ControlPoints ?? new List<SpatialControlPoint>();
            var registrations = scene.Registrations ?? new List<SpatialRegistrationRecord>();
            var products = scene.GeometryProducts ?? new List<SpatialGeometryProduct>();
            var sourceIds = new HashSet<string>(sources.Where(x => !string.IsNullOrWhiteSpace(x.Id)).Select(x => x.Id), StringComparer.Ordinal);
            var controlIds = new HashSet<string>(controls.Where(x => !string.IsNullOrWhiteSpace(x.Id)).Select(x => x.Id), StringComparer.Ordinal);
            var registrationIds = new HashSet<string>(registrations.Where(x => !string.IsNullOrWhiteSpace(x.Id)).Select(x => x.Id), StringComparer.Ordinal);

            if (sources.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != sources.Count)
                errors.Add("Spatial source IDs must be unique.");
            if (controls.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != controls.Count)
                errors.Add("Control/check point IDs must be unique.");
            if (registrations.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != registrations.Count)
                errors.Add("Registration IDs must be unique.");

            if (sources.Any(x => x.IsIncluded && string.IsNullOrWhiteSpace(x.CoordinateSystem)))
                errors.Add("An included source has no declared coordinate system.");
            if (sources.Any(x => x.IsIncluded && string.IsNullOrWhiteSpace(x.VerticalDatum)))
                errors.Add("An included source has no declared vertical datum.");

            foreach (var observation in observations)
            {
                if (!sourceIds.Contains(observation.SourceId))
                    errors.Add($"Point observation '{observation.PointId}' references an unknown source.");
                if (!double.IsFinite(observation.Easting) || !double.IsFinite(observation.Northing) ||
                    (observation.Height.HasValue && !double.IsFinite(observation.Height.Value)))
                    errors.Add($"Point observation '{observation.PointId}' contains non-finite coordinates.");
                if (!string.IsNullOrWhiteSpace(observation.LowerCameraMediaSourceId) &&
                    !sourceIds.Contains(observation.LowerCameraMediaSourceId))
                    errors.Add($"Point observation '{observation.PointId}' references an unknown lower-camera media source.");
                if (!string.IsNullOrWhiteSpace(observation.FrontCameraMediaSourceId) &&
                    !sourceIds.Contains(observation.FrontCameraMediaSourceId))
                    errors.Add($"Point observation '{observation.PointId}' references an unknown front-camera media source.");
                if (string.Equals(observation.MediaLinkStatus, "Verified", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(observation.LowerCameraMediaSourceId) ||
                     string.IsNullOrWhiteSpace(observation.FrontCameraMediaSourceId)))
                    errors.Add($"Point observation '{observation.PointId}' is marked as media-verified without both camera images.");
            }

            foreach (var trajectory in trajectories)
            {
                if (!sourceIds.Contains(trajectory.SourceId))
                    errors.Add($"Trajectory '{trajectory.Id}' references an unknown source.");
                var trajectorySamples = trajectory.Samples ?? new List<SpatialTrajectorySample>();
                if (trajectorySamples.Count > 0 && string.IsNullOrWhiteSpace(trajectory.CoordinateSystem))
                    errors.Add($"Trajectory '{trajectory.Id}' has samples but no coordinate system.");
                foreach (var sample in trajectorySamples)
                {
                    if (!double.IsFinite(sample.Easting) || !double.IsFinite(sample.Northing) ||
                        (sample.HeightM.HasValue && !double.IsFinite(sample.HeightM.Value)) ||
                        !double.IsFinite(sample.VideoOffsetSec) || !double.IsFinite(sample.HeadingDeg) ||
                        !double.IsFinite(sample.SpeedMps) || !double.IsFinite(sample.Dop))
                        errors.Add($"Trajectory '{trajectory.Id}' contains a non-finite sample value.");
                }
            }

            foreach (var point in controls)
            {
                if (point.UseForAdjustment && point.UseAsIndependentCheck)
                    errors.Add($"Control point '{point.PointName}' cannot be both an adjustment point and an independent check point.");
                if (!double.IsFinite(point.Easting) || !double.IsFinite(point.Northing) || !double.IsFinite(point.Height))
                    errors.Add($"Control point '{point.PointName}' contains non-finite coordinates.");
                if (point.UseForAdjustment || point.UseAsIndependentCheck)
                {
                    if (string.IsNullOrWhiteSpace(point.CoordinateSystem))
                        errors.Add($"Control point '{point.PointName}' has no coordinate system.");
                    if (string.IsNullOrWhiteSpace(point.VerticalDatum))
                        errors.Add($"Control point '{point.PointName}' has no vertical datum.");
                }
            }

            foreach (var registration in registrations)
            {
                if (!string.Equals(registration.Status, "Verified", StringComparison.OrdinalIgnoreCase))
                    continue;
                var registrationSources = registration.SourceIds ?? new List<string>();
                var adjustmentIds = registration.AdjustmentPointIds ?? new List<string>();
                var independentIds = registration.IndependentCheckPointIds ?? new List<string>();
                if (registrationSources.Count == 0 || adjustmentIds.Count == 0 || independentIds.Count == 0)
                    errors.Add($"Verified registration '{registration.Id}' must reference sources, adjustment points and independent check points.");
                if (adjustmentIds.Intersect(independentIds, StringComparer.Ordinal).Any())
                    errors.Add($"Verified registration '{registration.Id}' reuses an adjustment point as an independent check point.");
                if (adjustmentIds.Any(id => !controlIds.Contains(id)) ||
                    independentIds.Any(id => !controlIds.Contains(id)))
                    errors.Add($"Verified registration '{registration.Id}' references an unknown control/check point.");
                if (registrationSources.Any(id => !sourceIds.Contains(id)))
                    errors.Add($"Verified registration '{registration.Id}' references an unknown source.");
                if (string.IsNullOrWhiteSpace(registration.CoordinateSystem) ||
                    string.IsNullOrWhiteSpace(registration.VerticalDatum))
                    errors.Add($"Verified registration '{registration.Id}' has no coordinate system or vertical datum.");
                var rms = new[] { registration.RmsE, registration.RmsN, registration.RmsZ };
                if (rms.Any(x => !x.HasValue || !double.IsFinite(x.Value) || x.Value < 0))
                    errors.Add($"Verified registration '{registration.Id}' has incomplete or invalid RMS values.");
            }

            foreach (var product in products)
            {
                var productSourceIds = product.SourceIds ?? new List<string>();
                if (productSourceIds.Any(id => !sourceIds.Contains(id)))
                    errors.Add($"Geometry product '{product.DisplayName}' references an unknown source.");
                if (string.Equals(product.GeometryStatus, "Georeferenced", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(product.RegistrationId) ||
                     !registrations.Any(r => r.Id == product.RegistrationId &&
                         string.Equals(r.Status, "Verified", StringComparison.OrdinalIgnoreCase))))
                    errors.Add($"Geometry product '{product.DisplayName}' is marked georeferenced without a verified registration.");
                if (!string.IsNullOrWhiteSpace(product.RegistrationId) && !registrationIds.Contains(product.RegistrationId))
                    errors.Add($"Geometry product '{product.DisplayName}' references an unknown registration.");
            }

            if (string.Equals(scene.RegistrationStatus, "Verified", StringComparison.OrdinalIgnoreCase) &&
                !registrations.Any(x => string.Equals(x.Status, "Verified", StringComparison.OrdinalIgnoreCase)))
                errors.Add("The scene is marked verified but has no verified registration record.");

            return errors;
        }
    }

}
