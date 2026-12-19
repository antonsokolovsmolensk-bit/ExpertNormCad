using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Copies already-loaded media metadata into the project scene manifest.
    /// This class never scans disks, reads devices, imports files or starts reconstruction.
    /// </summary>
    public static class SpatialSceneSyncEngine
    {
        public static int SyncLoadedMedia(
            UnifiedProjectModel project,
            IEnumerable<FieldMediaItem>? loadedMedia,
            IEnumerable<GroundPanoramaFrame>? loadedPanoramas,
            IEnumerable<GroundTrackRecord>? loadedTracks = null)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            project.SpatialScene ??= new SpatialReconstructionScene();

            var byPath = project.SpatialScene.Sources
                .Where(x => !string.IsNullOrWhiteSpace(x.OriginalPath))
                .GroupBy(x => NormalizePath(x.OriginalPath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            int added = 0;
            foreach (var item in loadedMedia ?? Enumerable.Empty<FieldMediaItem>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath)) continue;
                string path = NormalizePath(item.FilePath);
                if (!byPath.TryGetValue(path, out var source))
                {
                    source = new SpatialSourceRecord
                    {
                        Id = BuildStableId(path),
                        OriginalPath = item.FilePath,
                        IsIncluded = false
                    };
                    project.SpatialScene.Sources.Add(source);
                    byPath[path] = source;
                    added++;
                }

                source.SourceKind = string.IsNullOrWhiteSpace(item.MediaType) ? "FieldMedia" : item.MediaType;
                source.DisplayName = string.IsNullOrWhiteSpace(item.FileName) ? Path.GetFileName(item.FilePath) : item.FileName;
                source.ImportAdapter = "ExistingFieldMediaIndex";
                source.ImportStatus = "LoadedInMemory";
                if (item.HasCoordinates && double.IsFinite(item.MskX) && double.IsFinite(item.MskY))
                {
                    source.HasPlanCoordinates = true;
                    source.Easting = item.MskX;
                    source.Northing = item.MskY;
                    source.CoordinateSystem = "МСК-25, зона 1";
                    if (double.IsFinite(item.AltitudeM)) source.HeightM = item.AltitudeM;
                    if (double.IsFinite(item.HeadingDeg)) source.HeadingDeg = item.HeadingDeg;
                    source.Notes = "Plan coordinates copied from the already-loaded field media index. Vertical datum of altitude is not confirmed.";
                }
                else
                {
                    source.HasPlanCoordinates = false;
                    source.CoordinateSystem = string.Empty;
                    source.Notes = "Media is loaded but has no confirmed plan coordinates.";
                }
                // Do not infer or assign a vertical datum from an EXIF/GNSS altitude value.
                source.VerticalDatum = string.Empty;
            }

            foreach (var frame in loadedPanoramas ?? Enumerable.Empty<GroundPanoramaFrame>())
            {
                if (frame == null || string.IsNullOrWhiteSpace(frame.FilePath)) continue;
                string path = NormalizePath(frame.FilePath);
                if (!byPath.TryGetValue(path, out var source))
                {
                    source = new SpatialSourceRecord
                    {
                        Id = BuildStableId(path),
                        OriginalPath = frame.FilePath,
                        IsIncluded = false
                    };
                    project.SpatialScene.Sources.Add(source);
                    byPath[path] = source;
                    added++;
                }

                source.SourceKind = frame.IsEquirectangular360 ? "Spherical360" : "GroundPhotoOrVideoFrame";
                source.DisplayName = string.IsNullOrWhiteSpace(frame.FileName) ? Path.GetFileName(frame.FilePath) : frame.FileName;
                source.ImportAdapter = "ExistingGroundMediaIndex";
                source.ImportStatus = "LoadedInMemory";
                if (frame.HasCoordinates && double.IsFinite(frame.MskE) && double.IsFinite(frame.MskN))
                {
                    source.HasPlanCoordinates = true;
                    source.Easting = frame.MskE;
                    source.Northing = frame.MskN;
                    source.CoordinateSystem = "МСК-25, зона 1";
                    if (double.IsFinite(frame.AltitudeM)) source.HeightM = frame.AltitudeM;
                    if (double.IsFinite(frame.PoseHeadingDeg)) source.HeadingDeg = frame.PoseHeadingDeg;
                    source.CaptureStartUtc = frame.CapturedAtUtc == default ? null : DateTime.SpecifyKind(frame.CapturedAtUtc, DateTimeKind.Utc);
                    source.Notes = "Plan coordinates copied from the already-loaded ground-media index. Altitude vertical datum is not confirmed.";
                }
                else
                {
                    source.HasPlanCoordinates = false;
                    source.CoordinateSystem = string.Empty;
                    source.Notes = "Panorama/frame is loaded but has no confirmed plan coordinates.";
                }
                source.VerticalDatum = string.Empty;
            }

            foreach (var track in loadedTracks ?? Enumerable.Empty<GroundTrackRecord>())
            {
                if (track == null || string.IsNullOrWhiteSpace(track.SourceFilePath)) continue;
                string path = NormalizePath(track.SourceFilePath);
                if (!byPath.TryGetValue(path, out var source))
                {
                    source = new SpatialSourceRecord
                    {
                        Id = BuildStableId(path),
                        OriginalPath = track.SourceFilePath,
                        IsIncluded = false
                    };
                    project.SpatialScene.Sources.Add(source);
                    byPath[path] = source;
                    added++;
                }

                source.SourceKind = "GroundVideoTrack";
                source.DisplayName = string.IsNullOrWhiteSpace(track.SourceFileName)
                    ? Path.GetFileName(track.SourceFilePath) : track.SourceFileName;
                source.ImportAdapter = "ExistingGroundTrackIndex";
                source.ImportStatus = "LoadedInMemory";
                source.Notes = $"Trajectory from existing {track.DeviceKind} telemetry; vertical datum is not confirmed.";
                source.VerticalDatum = string.Empty;

                var trajectoryId = source.Id + "-trajectory";
                var trajectory = project.SpatialScene.Trajectories.FirstOrDefault(x => x.Id == trajectoryId);
                if (trajectory == null)
                {
                    trajectory = new SpatialTrajectoryRecord
                    {
                        Id = trajectoryId,
                        SourceId = source.Id,
                        DeviceKind = track.DeviceKind,
                        CoordinateSystem = "МСК-25, зона 1"
                    };
                    project.SpatialScene.Trajectories.Add(trajectory);
                }

                trajectory.DeviceKind = track.DeviceKind;
                trajectory.CoordinateSystem = "МСК-25, зона 1";
                trajectory.VerticalDatum = string.Empty;
                trajectory.Samples = (track.Samples ?? new List<GpsTrackSample>())
                    .Where(s => double.IsFinite(s.MskE) && double.IsFinite(s.MskN))
                    .Select(s => new SpatialTrajectorySample
                    {
                        TimestampUtc = DateTime.SpecifyKind(s.TimestampUtc, DateTimeKind.Utc),
                        VideoOffsetSec = s.VideoOffsetSec,
                        Easting = s.MskE,
                        Northing = s.MskN,
                        HeightM = double.IsFinite(s.AltitudeM) ? s.AltitudeM : null,
                        HeadingDeg = s.HeadingDeg,
                        SpeedMps = s.SpeedMps,
                        FixQuality = s.FixQuality,
                        Dop = s.Dop
                    }).ToList();

                if (trajectory.Samples.Count > 0)
                {
                    source.HasPlanCoordinates = true;
                    source.Easting = trajectory.Samples[0].Easting;
                    source.Northing = trajectory.Samples[0].Northing;
                    source.CoordinateSystem = "МСК-25, зона 1";
                    source.CaptureStartUtc = trajectory.Samples.Min(x => x.TimestampUtc);
                    source.CaptureEndUtc = trajectory.Samples.Max(x => x.TimestampUtc);
                }
            }

            return added;
        }

        private static string NormalizePath(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return path.Trim(); }
        }

        private static string BuildStableId(string normalizedPath)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath.ToUpperInvariant()));
            return "media-" + Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
        }
    }
}
