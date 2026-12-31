using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Loss-preserving reader for the documented numeric camera.txt intrinsics.
/// k3-k6 are forwarded through COLMAP FULL_OPENCV; no extrinsics/lever-arm are inferred.
/// </summary>
public sealed record Hce600CameraCalibration(
    bool IsUsable, string Message, int Width, int Height,
    double Fx, double Fy, double Cx, double Cy,
    double K1, double K2, double P1, double P2,
    double K3, double K4, double K5, double K6,
    bool UseFullOpenCv)
{
    public const string AlgorithmVersion = "hce600-camera-intrinsics-full-opencv-v2";
    public string ColmapCameraModel => UseFullOpenCv ? "FULL_OPENCV" : "OPENCV";

    /// <summary>
    /// Stable compatibility identity for pooled camera grouping. Valid calibrations
    /// share a fingerprint only when every COLMAP camera parameter matches. Invalid
    /// or missing calibration is isolated by task identity rather than guessed compatible.
    /// </summary>
    public static string GetCompatibilityFingerprint(string cameraPath, string isolationKey)
    {
        Hce600CameraCalibration calibration = Read(cameraPath);
        string payload;
        if (calibration.IsUsable)
        {
            payload = string.Join("|", AlgorithmVersion, calibration.ColmapCameraModel,
                calibration.Width.ToString(CultureInfo.InvariantCulture),
                calibration.Height.ToString(CultureInfo.InvariantCulture),
                calibration.ToColmapParameters());
        }
        else
        {
            string sourceHash = File.Exists(cameraPath)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cameraPath)))
                : "MISSING";
            payload = "UNVERIFIED|" + (isolationKey ?? string.Empty) + "|" + sourceHash;
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public string ToColmapParameters()
    {
        var values = new List<double> { Fx, Fy, Cx, Cy, K1, K2, P1, P2 };
        if (UseFullOpenCv) values.AddRange(new[] { K3, K4, K5, K6 });
        return string.Join(",", values.Select(x => x.ToString("R", CultureInfo.InvariantCulture)));
    }

    public static Hce600CameraCalibration Read(string path)
    {
        if (!File.Exists(path)) return Invalid("camera.txt отсутствует");
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int split = line.IndexOfAny(new[] { ' ', '\t', '=', ':' });
                if (split <= 0) continue;
                string key = new string(line[..split].Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                string rawValue = line[(split + 1)..].Trim().TrimStart('=', ':').Trim();
                if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                    double.IsFinite(value)) values[key] = value;
            }
        }
        catch (Exception ex) { return Invalid("ошибка чтения: " + ex.Message); }

        double Get(string key) => values.TryGetValue(key, out double value) ? value : 0;
        int width = (int)Get("width"), height = (int)Get("height");
        double fx = Get("fx"), fy = Get("fy");
        double cx = values.TryGetValue("cx", out double cxValue) ? cxValue : Get("px");
        double cy = values.TryGetValue("cy", out double cyValue) ? cyValue : Get("py");
        if (width <= 0 || height <= 0 || fx <= 0 || fy <= 0 ||
            cx < 0 || cy < 0 || cx >= width || cy >= height)
            return Invalid("неполные или выходящие за размер кадра width/height/fx/fy/cx/cy");
        bool full = new[] { "k3", "k4", "k5", "k6" }.Any(values.ContainsKey);
        return new Hce600CameraCalibration(true, string.Empty, width, height, fx, fy, cx, cy,
            Get("k1"), Get("k2"), Get("p1"), Get("p2"),
            Get("k3"), Get("k4"), Get("k5"), Get("k6"), full);
    }

    private static Hce600CameraCalibration Invalid(string message) =>
        new(false, message, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false);
}
