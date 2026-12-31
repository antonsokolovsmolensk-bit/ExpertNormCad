using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Registers an already-created spatial product in the active project.
    /// It does not scan folders, copy files, alter geometry or start reconstruction.
    /// Products are attached disabled; downstream consumers require an explicit include toggle.
    /// </summary>
    public static class SpatialGeometryProductAttachmentEngine
    {
        public static SpatialGeometryProductAttachmentResult Attach(
            UnifiedProjectModel project,
            string filePath,
            string displayName,
            string productKind,
            IEnumerable<string>? sourceIds = null,
            string coordinateSystem = "",
            string verticalDatum = "",
            string registrationId = "",
            string notes = "")
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Product file path is required.", nameof(filePath));
            if (string.IsNullOrWhiteSpace(displayName))
                throw new ArgumentException("Product display name is required.", nameof(displayName));
            if (string.IsNullOrWhiteSpace(productKind))
                throw new ArgumentException("Product kind is required.", nameof(productKind));

            string fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("Spatial product file was not found; nothing was attached.", fullPath);

            project.SpatialScene ??= new SpatialReconstructionScene();
            var ids = (sourceIds ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var knownSourceIds = new HashSet<string>(
                project.SpatialScene.Sources.Select(x => x.Id),
                StringComparer.Ordinal);
            var missingSourceIds = ids.Where(x => !knownSourceIds.Contains(x)).ToList();
            if (missingSourceIds.Count > 0)
                throw new InvalidOperationException(
                    "Product refers to source IDs that are not registered in this project: " +
                    string.Join(", ", missingSourceIds));

            if (!string.IsNullOrWhiteSpace(registrationId) &&
                !project.SpatialScene.Registrations.Any(x => x.Id == registrationId))
                throw new InvalidOperationException(
                    $"Registration '{registrationId}' is not present in the project spatial scene.");

            string sha256;
            using (var stream = System.IO.File.OpenRead(fullPath))
                sha256 = Convert.ToHexString(SHA256.HashData(stream));

            var existing = project.SpatialScene.GeometryProducts.FirstOrDefault(x =>
                string.Equals(NormalizePath(x.FilePath), NormalizePath(fullPath), StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                // A project product is identified by its canonical path. Re-attachment
                // refreshes the recorded fingerprint without creating a second layer.
                string previousHash = existing.Notes?.Split('|').FirstOrDefault()?.Trim() ?? string.Empty;
                if (!string.Equals(previousHash, "SHA256=" + sha256, StringComparison.OrdinalIgnoreCase))
                    existing.Notes = "SHA256=" + sha256 + " | Content fingerprint refreshed on re-attachment.";
                return new SpatialGeometryProductAttachmentResult(existing, false, sha256);
            }

            var product = new SpatialGeometryProduct
            {
                ProductKind = productKind.Trim(),
                DisplayName = displayName.Trim(),
                FilePath = fullPath,
                CoordinateSystem = coordinateSystem?.Trim() ?? string.Empty,
                VerticalDatum = verticalDatum?.Trim() ?? string.Empty,
                RegistrationId = registrationId?.Trim() ?? string.Empty,
                SourceIds = ids,
                IsIncluded = false,
                GeometryStatus = "Preview",
                Notes = "SHA256=" + sha256 +
                    (string.IsNullOrWhiteSpace(notes) ? string.Empty : " | " + notes.Trim())
            };

            project.SpatialScene.GeometryProducts.Add(product);
            return new SpatialGeometryProductAttachmentResult(product, true, sha256);
        }

        private static string NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public sealed class SpatialGeometryProductAttachmentResult
    {
        public SpatialGeometryProduct Product { get; }
        public bool Added { get; }
        public string Sha256 { get; }

        public SpatialGeometryProductAttachmentResult(
            SpatialGeometryProduct product, bool added, string sha256)
        {
            Product = product;
            Added = added;
            Sha256 = sha256;
        }
    }
}
