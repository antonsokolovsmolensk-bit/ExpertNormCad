using System;
using System.Collections.Generic;

namespace ExpertNormCAD.Engines
{
    /// <summary>Профиль инженерной сети: нормативные элементы, материалы, расценки.</summary>
    public sealed class NetworkTypeProfile
    {
        public string Name { get; set; } = "Канализация";
        public double DefaultDiameterMm { get; set; } = 200;
        public double MinDepthM { get; set; } = 1.2;
        public double MaxDepthM { get; set; } = 6.0;

        public double MinSlope { get; set; } = 0.008;
        public double MaxSlope { get; set; } = 0.15;
        public bool RequiresHydraulics { get; set; } = true;
        public bool IsPressure { get; set; } = false;

        // Колодцы / камеры
        public double WellIntervalM { get; set; } = 50;
        public double WellRateEach { get; set; } = 180000;
        public string WellName { get; set; } = "колодец";

        // Камеры (тепловые, водопроводные, кабельные)
        public bool HasChambers { get; set; }
        public double ChamberIntervalM { get; set; } = 150;
        public double ChamberRateEach { get; set; } = 950000;

        // Компенсаторы (теплосеть)
        public bool HasCompensators { get; set; }
        public double CompensatorIntervalM { get; set; } = 100;
        public double CompensatorRateEach { get; set; } = 320000;

        // Футляры на пересечениях (газ, тепло, напор)
        public bool NeedsCasingAtCrossings { get; set; }
        public double CasingRateEach { get; set; } = 260000;

        // Материалы: цена за метр при базовом диаметре и коэффициент роста по диаметру
        public Dictionary<string, (double RatePerM, double DiameterScale)> Materials { get; set; } = new();

        public string DefaultMaterial { get; set; } = "Пластик";

        public double PipeRate(string material, double diameterMm)
        {
            if (!Materials.TryGetValue(material, out var m)) m = Materials[DefaultMaterial];
            double scale = Math.Pow(Math.Max(50, diameterMm) / DefaultDiameterMm, m.DiameterScale);
            return m.RatePerM * scale;
        }
    }

    /// <summary>Библиотека профилей сетей: канализация, вода, тепло, кабель, газ, связь.</summary>
    public static class NetworkTypeProfiles
    {
        private static readonly Dictionary<string, NetworkTypeProfile> Profiles = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Канализация"] = new()
            {
                Name = "Канализация",
                DefaultDiameterMm = 200,
                MinDepthM = 1.2,
                MaxDepthM = 6.0,
                MinSlope = 0.008,
                MaxSlope = 0.15,
                RequiresHydraulics = true,
                WellIntervalM = 50,
                WellRateEach = 180000,
                WellName = "колодец",
                Materials = new()
                {
                    ["Пластик"] = (1800, 1.35),
                    ["Чугун"] = (3400, 1.25),
                    ["Железобетон"] = (2900, 1.20)
                },
                DefaultMaterial = "Пластик"
            },

            ["Водопровод"] = new()
            {
                Name = "Водопровод",
                DefaultDiameterMm = 200,
                MinDepthM = 1.5,
                MaxDepthM = 5.0,
                MinSlope = 0.001,
                MaxSlope = 0.30,
                RequiresHydraulics = true,
                IsPressure = true,
                WellIntervalM = 150,
                WellRateEach = 320000,
                WellName = "колодец с арматурой",
                HasChambers = true,
                ChamberIntervalM = 300,
                ChamberRateEach = 780000,
                NeedsCasingAtCrossings = true,
                Materials = new()
                {
                    ["Пластик"] = (2100, 1.30),
                    ["Сталь"] = (4200, 1.45),
                    ["Чугун"] = (3600, 1.30)
                },
                DefaultMaterial = "Пластик"
            },

            ["Теплосеть"] = new()
            {
                Name = "Теплосеть",
                DefaultDiameterMm = 250,
                MinDepthM = 0.8,
                MaxDepthM = 4.0,
                MinSlope = 0.002,
                MaxSlope = 0.20,
                RequiresHydraulics = false,
                IsPressure = true,
                WellIntervalM = 0,
                WellName = "камера",
                HasChambers = true,
                ChamberIntervalM = 150,
                ChamberRateEach = 1450000,
                HasCompensators = true,
                CompensatorIntervalM = 100,
                CompensatorRateEach = 320000,
                NeedsCasingAtCrossings = true,
                Materials = new()
                {
                    ["Сталь ППУ"] = (6800, 1.25),
                    ["Сталь в канале"] = (5400, 1.20)
                },
                DefaultMaterial = "Сталь ППУ"
            },

            ["Электроснабжение"] = new()
            {
                Name = "Электроснабжение",
                DefaultDiameterMm = 100,
                MinDepthM = 0.7,
                MaxDepthM = 3.0,
                MinSlope = 0.0,
                MaxSlope = 1.0,
                RequiresHydraulics = false,
                WellIntervalM = 150,
                WellRateEach = 240000,
                WellName = "кабельный колодец",
                HasChambers = true,
                ChamberIntervalM = 400,
                ChamberRateEach = 620000,
                Materials = new()
                {
                    ["Кабель в трубе"] = (2400, 1.10),
                    ["Кабель в блоке"] = (3100, 1.15),
                    ["Бронированный"] = (3600, 1.20)
                },
                DefaultMaterial = "Кабель в трубе"
            },

            ["Газопровод"] = new()
            {
                Name = "Газопровод",
                DefaultDiameterMm = 150,
                MinDepthM = 1.0,
                MaxDepthM = 4.0,
                MinSlope = 0.002,
                MaxSlope = 0.10,
                RequiresHydraulics = false,
                IsPressure = true,
                WellIntervalM = 0,
                WellName = "контрольная трубка",
                NeedsCasingAtCrossings = true,
                CasingRateEach = 340000,
                Materials = new()
                {
                    ["Полиэтилен"] = (2600, 1.20),
                    ["Сталь"] = (5100, 1.35)
                },
                DefaultMaterial = "Полиэтилен"
            },

            ["Связь"] = new()
            {
                Name = "Связь",
                DefaultDiameterMm = 100,
                MinDepthM = 0.8,
                MaxDepthM = 3.0,
                MinSlope = 0.0,
                MaxSlope = 1.0,
                RequiresHydraulics = false,
                WellIntervalM = 120,
                WellRateEach = 210000,
                WellName = "смотровой колодец",
                Materials = new()
                {
                    ["Пластик"] = (1600, 1.15),
                    ["Бетон"] = (2400, 1.20)
                },
                DefaultMaterial = "Пластик"
            }
        };

        public static IReadOnlyCollection<string> Names => Profiles.Keys;

        public static NetworkTypeProfile Get(string name)
        {
            if (Profiles.TryGetValue(name ?? string.Empty, out var p)) return p;
            return Profiles["Канализация"];
        }
    }
}
