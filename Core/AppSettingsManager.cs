using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ExpertNormCAD.Core
{
    public sealed class AppSettingsModel
    {
        public string Language { get; set; } = "RU";
        public string PhotogrammetryExePath { get; set; } = @"C:\Tools\COLMAP\COLMAP.bat";
        /// <summary>Необязательный путь к папке bin OpenMVS; пусто = автоматический поиск.</summary>
        public string OpenMvsBinDirectory { get; set; } = string.Empty;
        /// <summary>HCE600 OpenMVS dense resolution: 0 = full quality, 1 = half resolution (OpenMVS 2.4.0 default; preserves legacy behavior).</summary>
        public int Hce600DenseResolutionLevel { get; set; } = 1;
        /// <summary>Opt-in HCE600 Balanced CPU profile: up to eight logical CPUs, Normal priority and a 60% Job Object cap.</summary>
        public bool Hce600BalancedModeEnabled { get; set; } = false;\n        /// <summary>HCE600 equipment power profile: Auto, LaptopSafe, or WorkstationMaximum.</summary>\n        public string Hce600PowerProfile { get; set; } = "Auto";
        /// <summary>Opt-in unpruned cross-ImageTask graph; default is 48 m plan radius and a stratified quota of 32 neighbors per frame.</summary>
        public bool Hce600MaximumCrossImageTaskGraphEnabled { get; set; } = false;
        /// <summary>Use custom COLMAP image pairs from ±15 pass neighbors and local E/N/H spatial neighbors.</summary>
        public bool Hce600UseSpatialSequenceMatching { get; set; } = false;
        /// <summary>Enable conservative HCE600 pooled pre-filtering before COLMAP.</summary>
        public bool Hce600SmartFrameFilteringEnabled { get; set; } = false;
        /// <summary>Marks an explicit user choice; absent/false migrates legacy implicit-on defaults to OFF.</summary>
        public bool Hce600SmartFrameFilteringConfigured { get; set; } = false;
        /// <summary>Automatically upload small block-scoped HCE600 diagnostics after each block.</summary>
        public bool Hce600AutoUploadDiagnostics { get; set; } = true;
        /// <summary>Capture profile selector: Auto, GroundHce600, or UavDrone. HCE600 markers always force GroundHce600.</summary>
        public string Hce600CaptureProfile { get; set; } = "Auto";
        public double Hce600DuplicateStepMeters { get; set; } = 0.45;
        public double Hce600DuplicateYawDegrees { get; set; } = 10.0;
        public double Hce600MaxPoleTiltDegrees { get; set; } = 25.0;
        public string AdminTabletsRootFolder { get; set; } = string.Empty;
        public string FieldMediaRootFolder { get; set; } = string.Empty;
        public string ServerProjectsFolder { get; set; } = string.Empty;

        /// <summary>Адрес корпоративного сервера Seafile (доступен через VPN Pritunl).</summary>
        public string ServerUrl { get; set; } = "https://file.interkarto.ru";
        public string ServerLogin { get; set; } = string.Empty;
        // Оформление
        public string AppearanceTheme { get; set; } = "Dark";
        public string BackgroundImagePath { get; set; } = string.Empty;
        public string BackgroundImageAlignment { get; set; } = "Center";
        public double BackgroundImageOpacity { get; set; } = 0.35;
        /// <summary>Навигационный образ компактного 3D Orbit: TajMahal, Earth, Terrain, Human, Compass.</summary>
        public string OrbitNavigationStyle { get; set; } = "TajMahal";
        /// <summary>Размер навигационного индикатора в процентах от стандартного.</summary>
        public double OrbitNavigationScale { get; set; } = 1.0;
        public string CustomSatelliteUrlTemplate { get; set; } = string.Empty;
        /// <summary>XYZ-шаблон тайлов Planetary Computer из TileJSON.</summary>
        public string PlanetaryComputerTileUrlTemplate { get; set; } = string.Empty;
        public string UpdatesFolder { get; set; } = string.Empty;
        public string SatelliteApiKey { get; set; } = string.Empty;
        public string CompanyName { get; set; } = "ООО «Проектно-изыскательская компания»";
        public string CompanyRequisites { get; set; } = "ИНН / КПП, ОГРН, г. Владивосток";
        public string SignerPosition { get; set; } = "Главный инженер проекта";
        public string SignerName { get; set; } = "А. Соколов";
        public double RateDrillingPerMeterRub { get; set; } = 4800.0;
        public double RateGeodesyPerHaRub { get; set; } = 35000.0;
        public double RateApprovalPerOrgRub { get; set; } = 15000.0;
        public int TerrainStep3DMeters { get; set; } = 12;
        public List<string> RecentProjects { get; set; } = new();

        /// <summary>Запомненный выбор объектов для папок комплектов: путь папки → выбранные файлы.</summary>
        public Dictionary<string, List<string>> ObjectSelectionByFolder { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Запомненное название объекта для папки комплекта: путь → человекочитаемое наименование.</summary>
        public Dictionary<string, string> ObjectTitleByFolder { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static class AppSettingsManager
    {
        private static readonly string SettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app_settings.json");
        public static AppSettingsModel Current { get; private set; } = Load();

        public static AppSettingsModel Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var loaded = JsonSerializer.Deserialize<AppSettingsModel>(File.ReadAllText(SettingsPath));
                    if (loaded != null)
                    {
                        if (!loaded.Hce600SmartFrameFilteringConfigured)
                            loaded.Hce600SmartFrameFilteringEnabled = false;
                        return loaded;
                    }
                }
            }
            catch { }
            return new AppSettingsModel();
        }

        public static void Save()
        {
            try
            {
                var opts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Current, opts));
            }
            catch { }
        }

        public static void SaveProjectToFile(string filePath, UnifiedProjectModel project)
        {
            var opts = new JsonSerializerOptions { WriteIndented = false, IncludeFields = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
            File.WriteAllText(filePath, JsonSerializer.Serialize(project, opts));
            if (!Current.RecentProjects.Contains(filePath))
            {
                Current.RecentProjects.Insert(0, filePath);
                if (Current.RecentProjects.Count > 15) Current.RecentProjects.RemoveAt(Current.RecentProjects.Count - 1);
                Save();
            }
        }

        public static UnifiedProjectModel? LoadProjectFromFile(string filePath)
        {
            if (!File.Exists(filePath)) return null;
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                IncludeFields = true,
                PreferredObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate,
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
            };
            return JsonSerializer.Deserialize<UnifiedProjectModel>(File.ReadAllText(filePath), opts);
        }
    }
}
