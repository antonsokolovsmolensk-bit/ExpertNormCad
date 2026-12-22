using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Assigns stable, high-contrast presentation colors to explicitly identified GNSS base stations.
    /// Colors never affect point accuracy assessment, coordinate weighting or registration.
    /// </summary>
    public static class SpatialBaseStationStyleEngine
    {
        private static readonly string[] Palette =
        {
            "#2F80ED", // blue
            "#F2994A", // orange
            "#27AE60", // green
            "#9B51E0", // violet
            "#00A6A6", // teal
            "#D65DB1", // magenta
            "#B8860B", // ochre
            "#EB5757"  // red
        };

        public static SpatialBaseStationAppearance GetOrCreate(
            SpatialReconstructionScene scene, string stationId, string? displayName = null)
        {
            if (scene == null) throw new ArgumentNullException(nameof(scene));
            if (string.IsNullOrWhiteSpace(stationId))
                throw new ArgumentException("Для раскраски требуется явный идентификатор базовой станции.", nameof(stationId));

            scene.BaseStationAppearances ??= new List<SpatialBaseStationAppearance>();
            var existing = scene.BaseStationAppearances.FirstOrDefault(
                x => string.Equals(x.StationId, stationId, StringComparison.Ordinal));
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(displayName)) existing.DisplayName = displayName;
                return existing;
            }

            var used = new HashSet<string>(
                scene.BaseStationAppearances.Select(x => x.ColorHex ?? string.Empty),
                StringComparer.OrdinalIgnoreCase);
            string color = Palette.FirstOrDefault(x => !used.Contains(x))
                ?? Palette[scene.BaseStationAppearances.Count % Palette.Length];

            var appearance = new SpatialBaseStationAppearance
            {
                StationId = stationId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? stationId : displayName,
                ColorHex = color,
                IsVisible = true
            };
            scene.BaseStationAppearances.Add(appearance);
            return appearance;
        }

        public static string? GetColor(SpatialReconstructionScene scene, string? stationId)
        {
            if (scene == null || string.IsNullOrWhiteSpace(stationId)) return null;
            return scene.BaseStationAppearances?
                .FirstOrDefault(x => string.Equals(x.StationId, stationId, StringComparison.Ordinal))
                ?.ColorHex;
        }
    }
}
