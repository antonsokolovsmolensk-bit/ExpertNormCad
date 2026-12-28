using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

public sealed record Hce600ColmapCameraCenter(string ImageName, double X, double Y, double Z);

/// <summary>
/// Estimates a robust horizontal similarity and a local-height plane from COLMAP
/// camera centres paired with the task's local Easting/Northing/Elevation observations.
/// The dense PLY is transformed into the task's local E/N/H coordinate frame.
/// </summary>
public static class Hce600ColmapGeoreference
{
    public const string AlgorithmVersion = "colmap-local-enh-control-plane-v5-centimetre-rtk-layers";

    /// <summary>
    /// Rewrites PLY point coordinates while preserving unrelated scalar and variable-length list properties.
    /// </summary>
    public static void TransformPlyCoordinates(
        string inputPath, string outputPath,
        Func<(double X, double Y, double Z), (double X, double Y, double Z)> transform,
        Func<(double X, double Y, double Z), (double X, double Y, double Z)> transformNormal)
    {
        ArgumentNullException.ThrowIfNull(transform);
        ArgumentNullException.ThrowIfNull(transformNormal);
        TransformPly(inputPath, outputPath,
            p => { var q = transform((p.X, p.Y, p.Z)); return new Vec3(q.X, q.Y, q.Z); },
            n => { var q = transformNormal((n.X, n.Y, n.Z)); return new Vec3(q.X, q.Y, q.Z); });
    }

    /// <summary>
    /// Applies COLMAP Sim3d::ToFile output (scale, qw, qx, qy, qz, tx, ty, tz)
    /// to a local dense cloud. Normals are rotated and renormalized, not scaled.
    /// </summary>
    public static void TransformPlyWithColmapSim3(
        string inputPath, string outputPath, string transformPath)
    {
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Local dense PLY is missing.", inputPath);
        if (!File.Exists(transformPath)) throw new FileNotFoundException("COLMAP Sim3 transform is missing.", transformPath);
        double[] values = File.ReadAllText(transformPath)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        if (values.Length != 8 || values.Any(value => !double.IsFinite(value)) || values[0] <= 0)
            throw new InvalidDataException("COLMAP Sim3 transform must contain eight finite values: scale qw qx qy qz tx ty tz.");
        double scale = values[0];
        double qw = values[1], qx = values[2], qy = values[3], qz = values[4];
        double norm = Math.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
        if (!double.IsFinite(norm) || norm < 1e-12)
            throw new InvalidDataException("COLMAP Sim3 transform has an invalid rotation quaternion.");
        qw /= norm; qx /= norm; qy /= norm; qz /= norm;
        double tx = values[5], ty = values[6], tz = values[7];

        (double X, double Y, double Z) Rotate((double X, double Y, double Z) v)
        {
            double xx = 1 - 2 * (qy * qy + qz * qz);
            double xy = 2 * (qx * qy - qz * qw);
            double xz = 2 * (qx * qz + qy * qw);
            double yx = 2 * (qx * qy + qz * qw);
            double yy = 1 - 2 * (qx * qx + qz * qz);
            double yz = 2 * (qy * qz - qx * qw);
            double zx = 2 * (qx * qz - qy * qw);
            double zy = 2 * (qy * qz + qx * qw);
            double zz = 1 - 2 * (qx * qx + qy * qy);
            return (xx * v.X + xy * v.Y + xz * v.Z,
                yx * v.X + yy * v.Y + yz * v.Z,
                zx * v.X + zy * v.Y + zz * v.Z);
        }

        TransformPlyCoordinates(inputPath, outputPath,
            point =>
            {
                var rotated = Rotate(point);
                return (scale * rotated.X + tx, scale * rotated.Y + ty, scale * rotated.Z + tz);
            },
            normal =>
            {
                var rotated = Rotate(normal);
                double length = Math.Sqrt(rotated.X * rotated.X + rotated.Y * rotated.Y + rotated.Z * rotated.Z);
                return length > 1e-12
                    ? (rotated.X / length, rotated.Y / length, rotated.Z / length)
                    : (0d, 0d, 0d);
            });
    }

    public static IReadOnlyList<string> ReadRegisteredImageNames(string colmapImagesTxt) =>
        ReadColmapCameraPoses(colmapImagesTxt).Select(camera => camera.ImageName).ToArray();

    /// <summary>Reads registered image names directly from COLMAP images.bin (COLMAP 3/4 format).</summary>
    public static IReadOnlyList<string> ReadRegisteredImageNamesFromBinary(string colmapImagesBin)
    {
        using var stream = File.OpenRead(colmapImagesBin);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
        ulong imageCount = reader.ReadUInt64();
        if (imageCount > 10_000_000)
            throw new InvalidDataException($"COLMAP images.bin has an unreasonable image count: {imageCount}.");

        var names = new List<string>(checked((int)imageCount));
        for (ulong i = 0; i < imageCount; i++)
        {
            _ = reader.ReadInt32(); // image_id
            for (int q = 0; q < 4; q++) _ = reader.ReadDouble(); // qvec
            for (int t = 0; t < 3; t++) _ = reader.ReadDouble(); // tvec
            _ = reader.ReadInt32(); // camera_id

            using var nameBytes = new MemoryStream();
            while (true)
            {
                int value = reader.ReadByte();
                if (value == 0) break;
                nameBytes.WriteByte((byte)value);
                if (nameBytes.Length > 1024 * 1024)
                    throw new InvalidDataException("COLMAP image name exceeds the 1 MiB safety limit.");
            }
            string name = Encoding.UTF8.GetString(nameBytes.ToArray());
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("COLMAP images.bin contains an empty image name.");
            names.Add(name);

            ulong pointCount = reader.ReadUInt64();
            if (pointCount > (ulong)((stream.Length - stream.Position) / 24))
                throw new InvalidDataException("COLMAP images.bin point observation count exceeds the remaining file length.");
            stream.Seek(checked((long)pointCount * 24L), SeekOrigin.Current);
        }

        if (stream.Position != stream.Length)
            throw new InvalidDataException("COLMAP images.bin contains unexpected trailing data.");
        return names;
    }

    public static IReadOnlyList<Hce600ColmapCameraCenter> ReadRegisteredCameraCenters(string colmapImagesTxt) =>
        ReadColmapCameraPoses(colmapImagesTxt).Select(camera =>
            new Hce600ColmapCameraCenter(camera.ImageName, camera.Center.X, camera.Center.Y, camera.Center.Z)).ToArray();

    public static Hce600GeoreferenceResult TryGeoreferenceBlock(
        string colmapImagesTxt,
        IReadOnlyList<string> sourceImages,
        string taskDirectory,
        string densePlyPath,
        string outputPlyPath,
        string reportPath,
        Hce600CameraAccuracyOptions? accuracyOptions = null,
        bool writeGeoreferencedPly = true)
    {
        var accuracy = accuracyOptions ?? Hce600CameraAccuracyOptions.Default;
        accuracy.Validate();
        var result = new Hce600GeoreferenceResult
        {
            PlanToleranceMeters = accuracy.PlanToleranceMeters,
            HeightToleranceMeters = accuracy.HeightToleranceMeters,
            PlanRejectToleranceMeters = accuracy.PlanRejectToleranceMeters,
            HeightRejectToleranceMeters = accuracy.HeightRejectToleranceMeters
        };
        try
        {
            string nePath = Path.Combine(taskDirectory, "posFile_NE.txt");
            if (!File.Exists(nePath))
                return Fail("posFile_NE.txt отсутствует; облако оставлено в локальной системе COLMAP.");

            var parsed = FieldPosNeFileParser.Parse(File.ReadAllText(nePath));
            var poseGroups = parsed.Records
                .Where(x => !string.IsNullOrWhiteSpace(x.ImageName))
                .GroupBy(x => Path.GetFileName(x.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);

            var imageMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sourceNameCounts = sourceImages.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            foreach (string sourceImage in sourceImages)
            {
                string relativeName = NormalizeImageName(Path.GetRelativePath(taskDirectory, sourceImage));
                if (!imageMap.ContainsKey(relativeName)) imageMap.Add(relativeName, sourceImage);
            }

            var cameras = ReadColmapCameraPoses(colmapImagesTxt);
            int sourceCoordinateRows = parsed.Records.Count(x => !string.IsNullOrWhiteSpace(x.ImageName));
            int sourceImagesCount = sourceImages.Count;
            int imagePathMatches = 0, poseNameMatches = 0, invalidPoseRows = 0, ambiguousPoseNames = 0;
            var pairs = new List<ControlPair>();
            foreach (var camera in cameras)
            {
                string key = NormalizeImageName(camera.ImageName);
                if (!imageMap.TryGetValue(key, out string? sourcePath))
                {
                    // Recovered task databases may store a task namespace prefix
                    // (for example task_16/frame.jpg), while posFile_NE and the
                    // source directory use only the original relative path. Fall
                    // back to basename only when that basename is unique in this block.
                    string basename = Path.GetFileName(key);
                    if (!sourceNameCounts.TryGetValue(basename, out int basenameCount) || basenameCount != 1)
                        continue;
                    sourcePath = sourceImages.SingleOrDefault(x =>
                        string.Equals(Path.GetFileName(x), basename, StringComparison.OrdinalIgnoreCase));
                    if (sourcePath == null) continue;
                }
                imagePathMatches++;
                string sourceName = Path.GetFileName(sourcePath);
                if (!sourceNameCounts.TryGetValue(sourceName, out int sourceNameCount) || sourceNameCount != 1)
                {
                    ambiguousPoseNames++;
                    continue;
                }
                if (!poseGroups.TryGetValue(sourceName, out var pose) || pose is null)
                {
                    ambiguousPoseNames++;
                    continue;
                }
                poseNameMatches++;
                if (!pose.Easting.HasValue || !pose.Northing.HasValue || !pose.Elevation.HasValue ||
                    !double.IsFinite(pose.Easting.Value) || !double.IsFinite(pose.Northing.Value) ||
                    !double.IsFinite(pose.Elevation.Value))
                {
                    invalidPoseRows++;
                    continue;
                }
                pairs.Add(new ControlPair(sourcePath, camera.Center, camera.Up, pose.Easting.Value, pose.Northing.Value, pose.Elevation.Value));
            }

            result.SourceCoordinateRows = sourceCoordinateRows;
            result.SourceImageCount = sourceImagesCount;
            result.RegisteredColmapCameras = cameras.Count;
            result.RegisteredImagePathMatches = imagePathMatches;
            result.PosFileNameMatches = poseNameMatches;
            result.ValidEnhPairs = pairs.Count;
            result.InvalidCoordinateRows = invalidPoseRows;
            result.AmbiguousImageNames = ambiguousPoseNames;
            result.MatchedCameraControls = pairs.Count;
            WriteMatchingDiagnostics(reportPath + ".matching.json", result);
            if (pairs.Count < 6)
                return Fail($"Недостаточно опорных COLMAP-поз для геопривязки: registered={cameras.Count}; image-name matches={imagePathMatches}; posFile_NE name matches={poseNameMatches}; valid E/N/H pairs={pairs.Count}; invalid coordinate rows={invalidPoseRows}; ambiguous names={ambiguousPoseNames}; требуется минимум 6. Dense cloud не изменён.");

            Vec3 centroid = Mean(pairs.Select(x => x.Center));
            double[,] covariance = Covariance(pairs.Select(x => x.Center), centroid);
            var eigen = SymmetricEigenvectors(covariance);
            var order = Enumerable.Range(0, 3).OrderByDescending(i => eigen.Values[i]).ToArray();
            Vec3 axisU = Normalize(Column(eigen.Vectors, order[0]));
            Vec3 upMean = Normalize(Mean(pairs.Select(x => x.Up)));
            bool verticalSignKnown = upMean.Length > 0.5;
            Vec3 axisV = verticalSignKnown ? Normalize(Cross(upMean, axisU)) : new Vec3(0, 0, 0);
            if (axisV.Length < 0.5)
            {
                verticalSignKnown = false;
                if (eigen.Values[order[1]] <= Math.Max(1e-12, eigen.Values[order[0]] * 1e-5))
                    return Fail("Траектория камер почти линейная, а надёжное направление камеры вверх не получено; привязка E/N неоднозначна.");
                axisV = Normalize(Column(eigen.Vectors, order[1]));
            }
            Vec3 normal = Normalize(Cross(axisU, axisV));
            if (verticalSignKnown && Dot(normal, upMean) < 0)
            {
                axisV = axisV * -1;
                normal = normal * -1;
            }

            var inliers = pairs.ToList();
            Similarity2D fit = FitSimilarity(inliers, centroid, axisU, axisV);
            for (int iteration = 0; iteration < 4; iteration++)
            {
                var residuals = inliers.Select(p => (Pair: p, Residual: Residual(p, fit, centroid, axisU, axisV))).ToList();
                double median = Median(residuals.Select(x => x.Residual).ToArray());
                double threshold = Math.Max(0.25, median * 3.0);
                var next = residuals.Where(x => x.Residual <= threshold).Select(x => x.Pair).ToList();
                if (next.Count < 6 || next.Count == inliers.Count) break;
                inliers = next;
                fit = FitSimilarity(inliers, centroid, axisU, axisV);
            }

            HeightPlane heightFit = FitHeightPlane(inliers, centroid, axisU, axisV);
            for (int iteration = 0; iteration < 4; iteration++)
            {
                var heightResiduals = inliers.Select(p => (Pair: p,
                    Residual: HeightResidual(p, heightFit, centroid, axisU, axisV))).ToList();
                double heightMedian = Median(heightResiduals.Select(x => x.Residual).ToArray());
                double heightThreshold = Math.Max(0.5, heightMedian * 3.0);
                var next = heightResiduals.Where(x => x.Residual <= heightThreshold)
                    .Select(x => x.Pair).ToList();
                if (next.Count < 6 || next.Count == inliers.Count) break;
                inliers = next;
                fit = FitSimilarity(inliers, centroid, axisU, axisV);
                heightFit = FitHeightPlane(inliers, centroid, axisU, axisV);
            }

            var finalResiduals = inliers.Select(p => Residual(p, fit, centroid, axisU, axisV)).ToArray();
            double rms = Math.Sqrt(finalResiduals.Average(x => x * x));
            double medianResidual = Median(finalResiduals);
            var finalHeightResiduals = inliers.Select(p => HeightResidual(p, heightFit, centroid, axisU, axisV)).ToArray();
            double rmsHeight = Math.Sqrt(finalHeightResiduals.Average(x => x * x));
            double medianHeightResidual = Median(finalHeightResiduals);
            var inlierNames = new HashSet<string>(inliers.Select(p => p.ImagePath), StringComparer.OrdinalIgnoreCase);
            result.CameraAccuracy = pairs.Select(p =>
            {
                Vec3 projected = TransformPoint(p.Center, centroid, axisU, axisV, normal, fit, heightFit);
                double deltaEn = Residual(p, fit, centroid, axisU, axisV);
                double deltaH = HeightResidual(p, heightFit, centroid, axisU, axisV);
                bool strictPass = deltaEn <= accuracy.PlanToleranceMeters &&
                    deltaH <= accuracy.HeightToleranceMeters;
                bool within = deltaEn <= accuracy.PlanRejectToleranceMeters &&
                    deltaH <= accuracy.HeightRejectToleranceMeters;
                bool borderline = within && !strictPass;
                return new Hce600CameraAccuracy(p.ImagePath, projected.X, projected.Y, projected.Z,
                    deltaEn, deltaH, inlierNames.Contains(p.ImagePath), within, borderline);
            }).ToArray();
            if (inliers.Count < 6 || !double.IsFinite(fit.Scale) || fit.Scale <= 0 ||
                rms > 1.0 || rmsHeight > 1.0)
                return Fail($"Привязка E/N/H неустойчива: inliers={inliers.Count}, RMS E/N={rms:F3}, RMS H={rmsHeight:F3}. Dense cloud не изменён.");
            if (!verticalSignKnown)
                return Fail("Не определено направление оси вверх по ориентации камер; высотная привязка остановлена, чтобы не перевернуть H.");

            if (!File.Exists(densePlyPath))
                return Fail("Dense PLY не найден; параметры привязки рассчитаны, но облако не преобразовано.");

            if (writeGeoreferencedPly)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPlyPath))!);
                TransformPly(densePlyPath, outputPlyPath,
                    point => TransformPoint(point, centroid, axisU, axisV, normal, fit, heightFit),
                    direction => TransformDirection(direction, axisU, axisV, normal, fit, heightFit));
                result.GeoreferencedPlyPath = outputPlyPath;
            }
            result.Success = true;
            result.InlierCameraControls = inliers.Count;
            result.RmsResidual = rms;
            result.MedianResidual = medianResidual;
            result.Scale = fit.Scale;
            result.VerticalSignKnown = verticalSignKnown;
            result.HeightApplied = true;
            result.RmsHeightResidual = rmsHeight;
            result.MedianHeightResidual = medianHeightResidual;
            result.Message = $"Локальная привязка E/N/H выполнена: кадров {inliers.Count}/{pairs.Count}; RMS E/N={rms:F3}; RMS H={rmsHeight:F3}; масштаб={fit.Scale:G8}.";
            WriteReports(reportPath, reportPath + ".json", pairs, inliers, centroid, axisU, axisV, normal, fit, heightFit, rms, medianResidual, rmsHeight, medianHeightResidual, verticalSignKnown, outputPlyPath, accuracy);
            return result;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(outputPlyPath)) File.Delete(outputPlyPath); } catch { }
            return Fail("Ошибка геопривязки; исходное облако сохранено: " + ex.Message);
        }

        Hce600GeoreferenceResult Fail(string message)
        {
            result.Success = false;
            result.Message = message;
            return result;
        }
    }

    private static void WriteMatchingDiagnostics(string path, Hce600GeoreferenceResult result)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var report = new
        {
            sourceImages = result.SourceImageCount,
            sourcePosFileCoordinateRows = result.SourceCoordinateRows,
            registeredColmapCameraPoses = result.RegisteredColmapCameras,
            registeredCameraToSourceImageMatches = result.RegisteredImagePathMatches,
            registeredCameraToPosFileNameMatches = result.PosFileNameMatches,
            validEnhPairs = result.ValidEnhPairs,
            invalidCoordinateRows = result.InvalidCoordinateRows,
            ambiguousImageNames = result.AmbiguousImageNames,
            minimumRequiredValidPairs = 6,
            note = "Source coordinate rows and registered COLMAP camera poses are independent populations; only valid matched E/N/H pairs enter georeference QA."
        };
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static string NormalizeImageName(string value) =>
        (value ?? string.Empty).Replace('\\', '/').TrimStart('/');

    private static List<CameraPose> ReadColmapCameraPoses(string path)
    {
        var result = new List<CameraPose>();
        if (!File.Exists(path)) return result;
        string[] lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10 || !int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) continue;
            if (!TryDouble(p[1], out double qw) || !TryDouble(p[2], out double qx) ||
                !TryDouble(p[3], out double qy) || !TryDouble(p[4], out double qz) ||
                !TryDouble(p[5], out double tx) || !TryDouble(p[6], out double ty) ||
                !TryDouble(p[7], out double tz)) continue;
            string imageName = string.Join(" ", p.Skip(9));
            double norm = Math.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
            if (norm < 1e-12) continue;
            qw /= norm; qx /= norm; qy /= norm; qz /= norm;
            double[,] r =
            {
                { 1 - 2*qy*qy - 2*qz*qz, 2*qx*qy - 2*qz*qw, 2*qx*qz + 2*qy*qw },
                { 2*qx*qy + 2*qz*qw, 1 - 2*qx*qx - 2*qz*qz, 2*qy*qz - 2*qx*qw },
                { 2*qx*qz - 2*qy*qw, 2*qy*qz + 2*qx*qw, 1 - 2*qx*qx - 2*qy*qy }
            };
            Vec3 center = new(
                -(r[0,0] * tx + r[1,0] * ty + r[2,0] * tz),
                -(r[0,1] * tx + r[1,1] * ty + r[2,1] * tz),
                -(r[0,2] * tx + r[1,2] * ty + r[2,2] * tz));
            // COLMAP camera coordinates use +Y down; world camera-up is R^T * (0,-1,0).
            Vec3 up = Normalize(new Vec3(-r[1,0], -r[1,1], -r[1,2]));
            result.Add(new CameraPose(imageName, center, up));
            if (i + 1 < lines.Length) i++; // skip the following 2D point observations line
        }
        return result;
    }

    private static bool HasExpectedLocalPrefix(double value, string prefix)
    {
        if (!double.IsFinite(value) || value < 0) return false;
        return Math.Truncate(value).ToString("0", CultureInfo.InvariantCulture)
            .StartsWith(prefix, StringComparison.Ordinal);
    }

    private static Vec3 TransformPoint(Vec3 p, Vec3 origin, Vec3 u, Vec3 v, Vec3 normal,
        Similarity2D fit, HeightPlane height)
    {
        Vec3 d = p - origin;
        double x = Dot(d, u), y = Dot(d, v), z = Dot(d, normal);
        double east = fit.MeanEast + fit.Scale * (fit.Cos * (x - fit.MeanU) - fit.Sin * (y - fit.MeanV));
        double north = fit.MeanNorth + fit.Scale * (fit.Sin * (x - fit.MeanU) + fit.Cos * (y - fit.MeanV));
        double localHeight = height.MeanHeight +
            height.SlopeU * (x - height.MeanU) +
            height.SlopeV * (y - height.MeanV) +
            fit.Scale * z;
        return new Vec3(east, north, localHeight);
    }

    private static Vec3 TransformDirection(Vec3 direction, Vec3 u, Vec3 v, Vec3 normal,
        Similarity2D fit, HeightPlane height)
    {
        // PLY normals are covectors: transform them by inverse-transpose(J),
        // not by the point/direction Jacobian J. J maps camera-plane coordinates
        // (u,v,n) to local (E,N,H), including the fitted height-plane slopes.
        double x = Dot(direction, u), y = Dot(direction, v), z = Dot(direction, normal);
        double scale = fit.Scale;
        if (!double.IsFinite(scale) || scale <= 0)
            throw new InvalidDataException("Некорректный масштаб при преобразовании нормалей.");
        double nx = (fit.Cos * x - fit.Sin * y) / scale -
            (fit.Cos * height.SlopeU - fit.Sin * height.SlopeV) * z / (scale * scale);
        double ny = (fit.Sin * x + fit.Cos * y) / scale -
            (fit.Sin * height.SlopeU + fit.Cos * height.SlopeV) * z / (scale * scale);
        double nz = z / scale;
        return Normalize(new Vec3(nx, ny, nz));
    }

    private static Similarity2D FitSimilarity(List<ControlPair> pairs, Vec3 origin, Vec3 u, Vec3 v)
    {
        var projected = pairs.Select(p =>
        {
            Vec3 d = p.Center - origin;
            return (U: Dot(d, u), V: Dot(d, v), E: p.East, N: p.North);
        }).ToList();
        double mu = projected.Average(x => x.U), mv = projected.Average(x => x.V);
        double me = projected.Average(x => x.E), mn = projected.Average(x => x.N);
        double a = 0, b = 0, denominator = 0;
        foreach (var p in projected)
        {
            double x = p.U - mu, y = p.V - mv, e = p.E - me, n = p.N - mn;
            a += x * e + y * n;
            b += x * n - y * e;
            denominator += x * x + y * y;
        }
        if (denominator < 1e-12) throw new InvalidDataException("Недостаточный разброс координат камер.");
        double magnitude = Math.Sqrt(a * a + b * b);
        if (magnitude < 1e-12) throw new InvalidDataException("Не удалось определить поворот и масштаб геопривязки.");
        return new Similarity2D(magnitude / denominator, a / magnitude, b / magnitude, mu, mv, me, mn);
    }

    private static double Residual(ControlPair p, Similarity2D fit, Vec3 origin, Vec3 u, Vec3 v)
    {
        Vec3 d = p.Center - origin;
        double x = Dot(d, u) - fit.MeanU, y = Dot(d, v) - fit.MeanV;
        double e = fit.MeanEast + fit.Scale * (fit.Cos * x - fit.Sin * y);
        double n = fit.MeanNorth + fit.Scale * (fit.Sin * x + fit.Cos * y);
        return Math.Sqrt((e - p.East) * (e - p.East) + (n - p.North) * (n - p.North));
    }

    private static HeightPlane FitHeightPlane(List<ControlPair> pairs, Vec3 origin, Vec3 u, Vec3 v)
    {
        var projected = pairs.Select(p =>
        {
            Vec3 d = p.Center - origin;
            return (U: Dot(d, u), V: Dot(d, v), H: p.Height);
        }).ToList();
        double meanU = projected.Average(p => p.U);
        double meanV = projected.Average(p => p.V);
        double meanH = projected.Average(p => p.H);
        double[,] a = new double[3,3];
        double[] b = new double[3];
        foreach (var p in projected)
        {
            double x = p.U - meanU, y = p.V - meanV, h = p.H - meanH;
            a[0,0] += x*x; a[0,1] += x*y; a[1,0] += x*y; a[1,1] += y*y;
            a[2,2] += 1;
            b[0] += x*h; b[1] += y*h;
        }
        if (!TrySolve3x3(a, b, out double[] coefficients))
        {
            // A straight road pass may have almost no spread across the camera path.
            // In that case fit H along the principal travel axis and keep cross-track slope zero.
            double denominator = projected.Sum(p => (p.U - meanU) * (p.U - meanU));
            if (denominator < 1e-10)
                throw new InvalidDataException("Недостаточный разброс кадров вдоль траектории для определения высоты H.");
            double slopeU = projected.Sum(p => (p.U - meanU) * (p.H - meanH)) / denominator;
            coefficients = new[] { slopeU, 0.0, 0.0 };
        }
        return new HeightPlane(meanU, meanV, meanH, coefficients[0], coefficients[1]);
    }

    private static double HeightResidual(ControlPair p, HeightPlane fit, Vec3 origin, Vec3 u, Vec3 v)
    {
        Vec3 d = p.Center - origin;
        double x = Dot(d, u), y = Dot(d, v);
        double predicted = fit.MeanHeight + fit.SlopeU * (x - fit.MeanU) +
            fit.SlopeV * (y - fit.MeanV);
        return Math.Abs(predicted - p.Height);
    }

    private static bool TrySolve3x3(double[,] source, double[] rhs, out double[] solution)
    {
        solution = new double[3];
        double[,] m = new double[3,4];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) m[i,j] = source[i,j];
            m[i,3] = rhs[i];
        }
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < 3; row++)
                if (Math.Abs(m[row,col]) > Math.Abs(m[pivot,col])) pivot = row;
            if (Math.Abs(m[pivot,col]) < 1e-10) return false;
            if (pivot != col)
                for (int j = col; j < 4; j++) (m[col,j], m[pivot,j]) = (m[pivot,j], m[col,j]);
            double divisor = m[col,col];
            for (int j = col; j < 4; j++) m[col,j] /= divisor;
            for (int row = 0; row < 3; row++)
            {
                if (row == col) continue;
                double factor = m[row,col];
                for (int j = col; j < 4; j++) m[row,j] -= factor * m[col,j];
            }
        }
        for (int i = 0; i < 3; i++) solution[i] = m[i,3];
        return solution.All(double.IsFinite);
    }

    private static void WriteReports(string csvPath, string jsonPath, List<ControlPair> all, List<ControlPair> inliers,
        Vec3 origin, Vec3 u, Vec3 v, Vec3 normal, Similarity2D fit, HeightPlane heightFit,
        double rms, double median, double rmsHeight, double medianHeight, bool verticalSignKnown, string outputPly,
        Hce600CameraAccuracyOptions accuracy)
    {
        var set = new HashSet<string>(inliers.Select(x => x.ImagePath), StringComparer.OrdinalIgnoreCase);
        var csv = new StringBuilder("ImagePath,COLMAP_CameraX,COLMAP_CameraY,COLMAP_CameraZ,Easting_source,Northing_source,Elevation_H_source,Residual_EN_m,Residual_H_m,Projected_E,Projected_N,Projected_H,Used,Within_1_500,Borderline_10pct,RTK_Status,WorkingEligible\r\n");
        foreach (var p in all)
        {
            double residual = Residual(p, fit, origin, u, v);
            double heightResidual = HeightResidual(p, heightFit, origin, u, v);
            Vec3 projected = TransformPoint(p.Center, origin, u, v, normal, fit, heightFit);
            bool used = set.Contains(p.ImagePath);
            bool strictPass = residual <= accuracy.PlanToleranceMeters &&
                heightResidual <= accuracy.HeightToleranceMeters;
            bool within = residual <= accuracy.PlanRejectToleranceMeters &&
                heightResidual <= accuracy.HeightRejectToleranceMeters;
            bool borderline = within && !strictPass;
            string status = !within ? "REJECT" : borderline ? "WARN" : "PASS";
            csv.AppendLine(string.Join(",", Q(p.ImagePath), N(p.Center.X), N(p.Center.Y), N(p.Center.Z),
                N(p.East), N(p.North), N(p.Height), N(residual), N(heightResidual),
                N(projected.X), N(projected.Y), N(projected.Z), used ? "1" : "0",
                strictPass ? "1" : "0", borderline ? "1" : "0", status, within ? "1" : "0"));
        }
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        var json = new
        {
            algorithm = AlgorithmVersion,
            coordinateFields = "Easting/Northing/Elevation copied from posFile_NE.txt as the task local E/N/H control frame",
            horizontal = new { fit.Scale, fit.Cos, fit.Sin, fit.MeanEast, fit.MeanNorth, rmsResidual = rms, medianResidual = median },
            vertical = new { mode = "local-height-plane-plus-camera-normal", source = "posFile_NE.txt:Elevation", signKnown = verticalSignKnown, rmsResidual = rmsHeight, medianResidual = medianHeight, meanHeight = heightFit.MeanHeight, slopeU = heightFit.SlopeU, slopeV = heightFit.SlopeV },
            cameraPlane = new { origin = new[] { origin.X, origin.Y, origin.Z }, axisU = new[] { u.X, u.Y, u.Z }, axisV = new[] { v.X, v.Y, v.Z }, normal = new[] { normal.X, normal.Y, normal.Z } },
            matched = all.Count,
            inliers = inliers.Count,
            rmsResidualENUnits = rms,
            medianResidualENUnits = median,
            outputPly,
            cameraAccuracy = new
            {
                planPassAtOrBelowMeters = accuracy.PlanToleranceMeters,
                heightPassAtOrBelowMeters = accuracy.HeightToleranceMeters,
                planRejectAboveMeters = accuracy.PlanRejectToleranceMeters,
                heightRejectAboveMeters = accuracy.HeightRejectToleranceMeters,
                warningRange = "PASS thresholds to REJECT thresholds; retained in WORKING and explicitly marked WARN"
            }
        };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private sealed record PlyVertexProperty(string Name, string Type, bool IsList, string CountType, string ItemType);

    private static void TransformPly(string inputPath, string outputPath, Func<Vec3, Vec3> transform, Func<Vec3, Vec3> transformNormal)
    {
        using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var headerBuffer = new MemoryStream();
        while (true)
        {
            int value = input.ReadByte();
            if (value < 0) throw new InvalidDataException("PLY header is truncated.");
            headerBuffer.WriteByte((byte)value);
            if (value == 10)
            {
                string last = Encoding.ASCII.GetString(headerBuffer.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                if (last.TrimEnd('\r', '\n') == "end_header") break;
            }
            if (headerBuffer.Length > 1024 * 1024) throw new InvalidDataException("PLY header is unexpectedly large.");
        }

        byte[] headerBytes = headerBuffer.ToArray();
        string header = Encoding.ASCII.GetString(headerBytes);
        string sourceHeader = header; // Decode the original binary payload using its original scalar widths.
        // Georeferenced E/N/H can be several million metres from the origin. Promote XYZ
        // to float64 in both the PLY header and binary payload; retaining float32 here
        // quantizes coordinates at decimetre scale even though the transform is double.
        header = System.Text.RegularExpressions.Regex.Replace(header,
            @"(?m)^(property\s+)\S+(\s+[xyz])\s*$", "$1double$2",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        headerBytes = Encoding.ASCII.GetBytes(header);
        string format = sourceHeader.Split('\n').FirstOrDefault(x => x.StartsWith("format ", StringComparison.Ordinal)) ?? "";
        int vertexCount = -1, xIndex = -1, yIndex = -1, zIndex = -1, nxIndex = -1, nyIndex = -1, nzIndex = -1;
        var properties = new List<PlyVertexProperty>();
        bool inVertex = false;
        foreach (string raw in sourceHeader.Split('\n'))
        {
            string[] p = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 3 && p[0] == "element")
            {
                inVertex = p[1] == "vertex";
                if (inVertex && (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out vertexCount) || vertexCount < 0))
                    throw new InvalidDataException("Invalid PLY vertex count.");
            }
            else if (inVertex && p.Length == 3 && p[0] == "property" && p[1] != "list")
            {
                string name = p[2].ToLowerInvariant();
                int index = properties.Count;
                if (name == "x") xIndex = index;
                if (name == "y") yIndex = index;
                if (name == "z") zIndex = index;
                if (name is "nx" or "normal_x") nxIndex = index;
                if (name is "ny" or "normal_y") nyIndex = index;
                if (name is "nz" or "normal_z") nzIndex = index;
                properties.Add(new PlyVertexProperty(name, p[1], false, "", ""));
            }
            else if (inVertex && p.Length == 5 && p[0] == "property" && p[1] == "list")
            {
                if (!IsIntegerPlyType(p[2])) throw new InvalidDataException("PLY list count type must be an integer.");
                properties.Add(new PlyVertexProperty(p[4].ToLowerInvariant(), p[3], true, p[2], p[3]));
                _ = TypeSize(p[2]); _ = TypeSize(p[3]);
            }
        }
        if (vertexCount < 0 || xIndex < 0 || yIndex < 0 || zIndex < 0)
            throw new InvalidDataException("PLY does not contain a valid vertex element with x/y/z.");

        // The destination may be a fresh WORKING folder during pooled recovery.
        // Create it here so every caller of the shared PLY transformer is safe.
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

        if (format.Contains("ascii", StringComparison.Ordinal))
        {
            using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            output.Write(headerBytes);
            using var writer = new StreamWriter(output, Encoding.ASCII, 65536, true);
            for (int i = 0; i < vertexCount; i++)
            {
                string? row = ReadAsciiLine(input);
                if (row is null) throw new InvalidDataException("PLY vertex data is truncated.");
                string[] values = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int cursor = 0;
                var scalarTokens = new string[properties.Count];
                for (int p = 0; p < properties.Count; p++)
                {
                    PlyVertexProperty property = properties[p];
                    if (property.IsList)
                    {
                        if (cursor >= values.Length) throw new InvalidDataException("PLY vertex list count is missing.");
                        long count = ParsePlyListCount(values[cursor++]);
                        if (count > 10_000_000 || count > values.Length - cursor)
                            throw new InvalidDataException("PLY vertex list is invalid or truncated.");
                        cursor += (int)count;
                    }
                    else
                    {
                        if (cursor >= values.Length) throw new InvalidDataException("Invalid ASCII PLY vertex row.");
                        scalarTokens[p] = values[cursor++];
                    }
                }
                if (cursor != values.Length) throw new InvalidDataException("ASCII PLY vertex has trailing values.");
                Vec3 point = new(Parse(scalarTokens[xIndex]), Parse(scalarTokens[yIndex]), Parse(scalarTokens[zIndex]));
                Vec3 moved = transform(point);
                scalarTokens[xIndex] = moved.X.ToString("R", CultureInfo.InvariantCulture);
                scalarTokens[yIndex] = moved.Y.ToString("R", CultureInfo.InvariantCulture);
                scalarTokens[zIndex] = moved.Z.ToString("R", CultureInfo.InvariantCulture);
                if (nxIndex >= 0 && nyIndex >= 0 && nzIndex >= 0)
                {
                    Vec3 normal = transformNormal(new Vec3(Parse(scalarTokens[nxIndex]), Parse(scalarTokens[nyIndex]), Parse(scalarTokens[nzIndex])));
                    scalarTokens[nxIndex] = normal.X.ToString("R", CultureInfo.InvariantCulture);
                    scalarTokens[nyIndex] = normal.Y.ToString("R", CultureInfo.InvariantCulture);
                    scalarTokens[nzIndex] = normal.Z.ToString("R", CultureInfo.InvariantCulture);
                }
                var rebuilt = new List<string>(values.Length);
                int sourceCursor = 0;
                for (int p = 0; p < properties.Count; p++)
                {
                    if (properties[p].IsList)
                    {
                        long count = ParsePlyListCount(values[sourceCursor]);
                        for (long k = 0; k <= count; k++) rebuilt.Add(values[sourceCursor++]);
                    }
                    else { rebuilt.Add(scalarTokens[p]); sourceCursor++; }
                }
                writer.WriteLine(string.Join(" ", rebuilt));
            }
            writer.Flush();
            input.CopyTo(output);
            return;
        }

        if (!format.Contains("binary_little_endian", StringComparison.Ordinal))
            throw new InvalidDataException("Only ASCII and binary_little_endian PLY are supported.");
        if (!IsFloatPlyType(properties[xIndex].Type) || !IsFloatPlyType(properties[yIndex].Type) || !IsFloatPlyType(properties[zIndex].Type))
            throw new InvalidDataException("PLY x/y/z must be float or double.");

        using (var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(headerBytes);
            for (int i = 0; i < vertexCount; i++)
            {
                var rawProperties = new List<byte[]>(properties.Count);
                for (int p = 0; p < properties.Count; p++)
                {
                    PlyVertexProperty property = properties[p];
                    if (!property.IsList)
                    {
                        rawProperties.Add(ReadPlyBytes(input, TypeSize(property.Type)));
                    }
                    else
                    {
                        byte[] countBytes = ReadPlyBytes(input, TypeSize(property.CountType));
                        long count = ReadPlyListCount(countBytes, property.CountType);
                        if (count < 0 || count > 10_000_000) throw new InvalidDataException("PLY vertex list count is invalid.");
                        long payloadLength = checked(count * TypeSize(property.ItemType));
                        if (payloadLength > int.MaxValue) throw new InvalidDataException("PLY vertex list exceeds supported size.");
                        byte[] payload = ReadPlyBytes(input, (int)payloadLength);
                        byte[] combined = new byte[countBytes.Length + payload.Length];
                        Buffer.BlockCopy(countBytes, 0, combined, 0, countBytes.Length);
                        Buffer.BlockCopy(payload, 0, combined, countBytes.Length, payload.Length);
                        rawProperties.Add(combined);
                    }
                }

                Vec3 point = new(ReadFloat(rawProperties[xIndex], 0, properties[xIndex].Type),
                    ReadFloat(rawProperties[yIndex], 0, properties[yIndex].Type),
                    ReadFloat(rawProperties[zIndex], 0, properties[zIndex].Type));
                Vec3 moved = transform(point);
                rawProperties[xIndex] = WriteDoubleBytes(moved.X);
                rawProperties[yIndex] = WriteDoubleBytes(moved.Y);
                rawProperties[zIndex] = WriteDoubleBytes(moved.Z);
                if (nxIndex >= 0 && nyIndex >= 0 && nzIndex >= 0 &&
                    IsFloatPlyType(properties[nxIndex].Type) && IsFloatPlyType(properties[nyIndex].Type) && IsFloatPlyType(properties[nzIndex].Type))
                {
                    Vec3 normal = transformNormal(new Vec3(ReadFloat(rawProperties[nxIndex], 0, properties[nxIndex].Type),
                        ReadFloat(rawProperties[nyIndex], 0, properties[nyIndex].Type),
                        ReadFloat(rawProperties[nzIndex], 0, properties[nzIndex].Type)));
                    WriteFloat(rawProperties[nxIndex], 0, properties[nxIndex].Type, normal.X);
                    WriteFloat(rawProperties[nyIndex], 0, properties[nyIndex].Type, normal.Y);
                    WriteFloat(rawProperties[nzIndex], 0, properties[nzIndex].Type, normal.Z);
                }
                foreach (byte[] propertyBytes in rawProperties) output.Write(propertyBytes);
            }
            input.CopyTo(output);
        }
    }

    private static bool IsIntegerPlyType(string type) => type is "char" or "int8" or "uchar" or "uint8" or "short" or "int16" or "ushort" or "uint16" or "int" or "int32" or "uint" or "uint32" or "long" or "int64" or "ulong" or "uint64";
    private static bool IsFloatPlyType(string type) => type is "float" or "float32" or "double" or "float64";
    private static long ParsePlyListCount(string value)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long count) || count < 0)
            throw new InvalidDataException("Invalid PLY list count.");
        return count;
    }
    private static long ReadPlyListCount(byte[] bytes, string type) => type switch
    {
        "char" or "int8" => (sbyte)bytes[0], "uchar" or "uint8" => bytes[0],
        "short" or "int16" => BinaryPrimitives.ReadInt16LittleEndian(bytes),
        "ushort" or "uint16" => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        "int" or "int32" => BinaryPrimitives.ReadInt32LittleEndian(bytes),
        "uint" or "uint32" => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        "long" or "int64" => BinaryPrimitives.ReadInt64LittleEndian(bytes),
        "ulong" or "uint64" => checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes)),
        _ => throw new InvalidDataException("Unsupported PLY list count type: " + type)
    };
    private static byte[] ReadPlyBytes(Stream input, int count)
    {
        byte[] bytes = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = input.Read(bytes, offset, count - offset);
            if (read == 0) throw new EndOfStreamException("PLY vertex data is truncated.");
            offset += read;
        }
        return bytes;
    }

    private static string? ReadAsciiLine(Stream stream)
    {
        using var buffer = new MemoryStream();
        int value;
        while ((value = stream.ReadByte()) >= 0)
        {
            if (value == 10) break;
            buffer.WriteByte((byte)value);
        }
        if (value < 0 && buffer.Length == 0) return null;
        return Encoding.ASCII.GetString(buffer.ToArray()).TrimEnd('\r');
    }

    private static int TypeSize(string t) => t switch
    {
        "char" or "int8" or "uchar" or "uint8" => 1,
        "short" or "int16" or "ushort" or "uint16" => 2,
        "int" or "int32" or "uint" or "uint32" or "float" or "float32" => 4,
        "long" or "int64" or "ulong" or "uint64" or "double" or "float64" => 8,
        _ => throw new InvalidDataException("Unsupported PLY property type: " + t)
    };
    private static bool IsFloat(string t) => t is "float" or "float32" or "double" or "float64";
    private static double ReadFloat(byte[] b, int o, string t) => t is "float" or "float32"
        ? BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o, 4))
        : BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(o, 8));
    private static void WriteFloat(byte[] b, int o, string t, double v)
    {
        if (t is "float" or "float32") BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o, 4), (float)v);
        else BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(o, 8), v);
    }
    private static byte[] WriteDoubleBytes(double value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
        return bytes;
    }
    private static void ReadExactly(Stream s, byte[] b)
    {
        int offset = 0;
        while (offset < b.Length)
        {
            int n = s.Read(b, offset, b.Length - offset);
            if (n == 0) throw new EndOfStreamException("PLY vertex data is truncated.");
            offset += n;
        }
    }
    private static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    private static bool TryDouble(string value, out double result) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result);
    private static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static string Q(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static double[,] Covariance(IEnumerable<Vec3> points, Vec3 mean)
    {
        var a = new double[3,3];
        foreach (var p in points)
        {
            Vec3 d = p - mean;
            double[] v = { d.X, d.Y, d.Z };
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) a[i,j] += v[i] * v[j];
        }
        return a;
    }
    private static (double[] Values, double[,] Vectors) SymmetricEigenvectors(double[,] source)
    {
        var a = (double[,])source.Clone();
        var v = new double[,] { {1,0,0}, {0,1,0}, {0,0,1} };
        for (int iteration = 0; iteration < 64; iteration++)
        {
            int p = 0, q = 1;
            double max = Math.Abs(a[0,1]);
            if (Math.Abs(a[0,2]) > max) { p = 0; q = 2; max = Math.Abs(a[0,2]); }
            if (Math.Abs(a[1,2]) > max) { p = 1; q = 2; max = Math.Abs(a[1,2]); }
            if (max < 1e-12) break;
            double angle = 0.5 * Math.Atan2(2 * a[p,q], a[q,q] - a[p,p]);
            double c = Math.Cos(angle), s = Math.Sin(angle);
            double app = c*c*a[p,p] - 2*s*c*a[p,q] + s*s*a[q,q];
            double aqq = s*s*a[p,p] + 2*s*c*a[p,q] + c*c*a[q,q];
            for (int k = 0; k < 3; k++)
            {
                if (k == p || k == q) continue;
                double akp = a[k,p], akq = a[k,q];
                a[k,p] = a[p,k] = c*akp - s*akq;
                a[k,q] = a[q,k] = s*akp + c*akq;
            }
            a[p,p] = app; a[q,q] = aqq; a[p,q] = a[q,p] = 0;
            for (int k = 0; k < 3; k++)
            {
                double vkp = v[k,p], vkq = v[k,q];
                v[k,p] = c*vkp - s*vkq;
                v[k,q] = s*vkp + c*vkq;
            }
        }
        return (new[] { a[0,0], a[1,1], a[2,2] }, v);
    }
    private static Vec3 Column(double[,] m, int c) => new(m[0,c], m[1,c], m[2,c]);
    private static Vec3 Mean(IEnumerable<Vec3> points)
    {
        var list = points.ToList();
        return list.Count == 0 ? new Vec3(0,0,0) :
            new Vec3(list.Average(x => x.X), list.Average(x => x.Y), list.Average(x => x.Z));
    }
    private static double Median(double[] values)
    {
        if (values.Length == 0) return double.PositiveInfinity;
        Array.Sort(values);
        int m = values.Length / 2;
        return values.Length % 2 == 0 ? (values[m-1] + values[m]) / 2 : values[m];
    }
    private static Vec3 Normalize(Vec3 v) => v.Length < 1e-12 ? new Vec3(0,0,0) : v * (1.0 / v.Length);
    private static double Dot(Vec3 a, Vec3 b) => a.X*b.X + a.Y*b.Y + a.Z*b.Z;
    private static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y*b.Z-a.Z*b.Y, a.Z*b.X-a.X*b.Z, a.X*b.Y-a.Y*b.X);

    private sealed record CameraPose(string ImageName, Vec3 Center, Vec3 Up);
    private sealed record ControlPair(string ImagePath, Vec3 Center, Vec3 Up, double East, double North, double Height);
    private sealed record HeightPlane(double MeanU, double MeanV, double MeanHeight, double SlopeU, double SlopeV);
    private sealed record Similarity2D(double Scale, double Cos, double Sin, double MeanU, double MeanV, double MeanEast, double MeanNorth);
    private readonly record struct Vec3(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(X*X + Y*Y + Z*Z);
        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public static Vec3 operator *(Vec3 a, double s) => new(a.X*s,a.Y*s,a.Z*s);
    }
}

public sealed record Hce600CameraAccuracyOptions(
    double PlanToleranceMeters = 0.05,
    double HeightToleranceMeters = 0.08,
    double BorderlineMultiplier = 1.10,
    double GuardRadiusMeters = 10.0,
    double PlanRejectToleranceMeters = 0.10,
    double HeightRejectToleranceMeters = 0.10,
    double GroundCorridorRadiusMeters = 10.0)
{
    public static Hce600CameraAccuracyOptions Default { get; } = new();
    public void Validate()
    {
        if (!double.IsFinite(PlanToleranceMeters) || PlanToleranceMeters <= 0 ||
            !double.IsFinite(HeightToleranceMeters) || HeightToleranceMeters <= 0 ||
            !double.IsFinite(BorderlineMultiplier) || BorderlineMultiplier < 1 || BorderlineMultiplier > 2 ||
            !double.IsFinite(GuardRadiusMeters) || GuardRadiusMeters < 0 ||
            !double.IsFinite(PlanRejectToleranceMeters) || PlanRejectToleranceMeters <= PlanToleranceMeters ||
            !double.IsFinite(HeightRejectToleranceMeters) || HeightRejectToleranceMeters <= HeightToleranceMeters ||
            !double.IsFinite(GroundCorridorRadiusMeters) || GroundCorridorRadiusMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(PlanToleranceMeters),
                "Допуски камер должны быть положительными; множитель пограничной зоны — от 1 до 2; защитный радиус — неотрицательный.");
    }
}

public sealed record Hce600CameraAccuracy(
    string ImagePath, double Easting, double Northing, double Height,
    double DeltaEnMeters, double DeltaHMeters, bool RobustFitInlier,
    bool WithinEngineeringTolerance, bool Borderline);

public sealed class Hce600GeoreferenceResult
{
    public IReadOnlyList<Hce600CameraAccuracy> CameraAccuracy { get; set; } = Array.Empty<Hce600CameraAccuracy>();
    public double PlanToleranceMeters { get; set; } = 0.05;
    public double HeightToleranceMeters { get; set; } = 0.08;
    public double PlanRejectToleranceMeters { get; set; } = 0.10;
    public double HeightRejectToleranceMeters { get; set; } = 0.10;
    public double BorderlineMultiplier { get; set; } = 1.10;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string GeoreferencedPlyPath { get; set; } = string.Empty;
    public int SourceImageCount { get; set; }
    public int SourceCoordinateRows { get; set; }
    public int RegisteredColmapCameras { get; set; }
    public int RegisteredImagePathMatches { get; set; }
    public int PosFileNameMatches { get; set; }
    public int ValidEnhPairs { get; set; }
    public int InvalidCoordinateRows { get; set; }
    public int AmbiguousImageNames { get; set; }
    public int MatchedCameraControls { get; set; }
    public int InlierCameraControls { get; set; }
    public double RmsResidual { get; set; }
    public double MedianResidual { get; set; }
    public double Scale { get; set; }
    public bool VerticalSignKnown { get; set; }
    public bool HeightApplied { get; set; }
    public double RmsHeightResidual { get; set; }
    public double MedianHeightResidual { get; set; }
}
