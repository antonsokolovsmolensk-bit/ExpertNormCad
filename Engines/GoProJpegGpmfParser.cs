using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Read-only summary of GoPro's APP6 "GoPro\0" GPMF block embedded in JPEG files.
    /// Raw quaternion/vector values are exposed for diagnostics; they are not treated as
    /// world orientation until the device coordinate convention has been validated.
    /// </summary>
    public sealed class GoProJpegGpmfSummary
    {
        public bool HasApp6 { get; internal set; }
        public int App6Segments { get; internal set; }
        public bool OrientationDataPresent { get; internal set; }
        public string AutoRotation { get; internal set; } = string.Empty;
        public int MediaType { get; internal set; } = -1;
        public int CameraOrientationRecords { get; internal set; }
        public int ImageOrientationRecords { get; internal set; }
        public int GravityRecords { get; internal set; }
        public int GyroRecords { get; internal set; }
        public int AccelerometerRecords { get; internal set; }
        public int MagnetometerRecords { get; internal set; }
        public bool HasGeocCalibration { get; internal set; }
        public bool HasBackLensCalibration { get; internal set; }
        public bool HasFrontLensCalibration { get; internal set; }
        public string CameraOrientationPreview { get; internal set; } = string.Empty;
        public string ImageOrientationPreview { get; internal set; } = string.Empty;
        public string GravityPreview { get; internal set; } = string.Empty;
        public string Error { get; internal set; } = string.Empty;
        public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

        public bool HasMaxCalibration =>
            HasGeocCalibration || HasBackLensCalibration || HasFrontLensCalibration ||
            Tags.Overlaps(new[] { "SHFX", "SHFY", "SHFZ", "ANGX", "ANGY", "ANGZ", "CALW", "CALH", "KLNS", "CTRX", "CTRY", "MFOV", "SFTR" });

        public string OrientationPreview =>
            string.Join("; ", new[]
            {
                string.IsNullOrWhiteSpace(CameraOrientationPreview) ? null : "CORI " + CameraOrientationPreview,
                string.IsNullOrWhiteSpace(ImageOrientationPreview) ? null : "IORI " + ImageOrientationPreview,
                string.IsNullOrWhiteSpace(GravityPreview) ? null : "GRAV " + GravityPreview
            }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    /// <summary>Minimal defensive APP6/GPMF reader for GoPro JPEG metadata.</summary>
    public static class GoProJpegGpmfParser
    {
        private const int MaxHeaderBytes = 256 * 1024;

        public static GoProJpegGpmfSummary Read(string imagePath)
        {
            var summary = new GoProJpegGpmfSummary();
            try
            {
                if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                    return summary;

                using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int length = (int)Math.Min(MaxHeaderBytes, fs.Length);
                if (length < 4) return summary;
                var data = new byte[length];
                int read = 0;
                while (read < length)
                {
                    int n = fs.Read(data, read, length - read);
                    if (n <= 0) break;
                    read += n;
                }

                ParseJpeg(data, read, summary);
            }
            catch (Exception ex)
            {
                summary.Error = ex.Message;
            }

            return summary;
        }

        private static void ParseJpeg(byte[] data, int length, GoProJpegGpmfSummary summary)
        {
            if (length < 4 || data[0] != 0xFF || data[1] != 0xD8) return;
            int pos = 2;

            while (pos + 4 <= length)
            {
                if (data[pos] != 0xFF)
                {
                    pos++;
                    continue;
                }

                while (pos < length && data[pos] == 0xFF) pos++;
                if (pos >= length) break;
                byte marker = data[pos++];

                if (marker == 0xD9 || marker == 0xDA) break; // EOI or start of compressed scan
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue; // standalone

                if (pos + 2 > length) break;
                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                if (segmentLength < 2 || pos + segmentLength > length) break;

                int payloadStart = pos + 2;
                int payloadLength = segmentLength - 2;
                if (marker == 0xE6 && payloadLength >= 6 &&
                    data[payloadStart] == (byte)'G' &&
                    data[payloadStart + 1] == (byte)'o' &&
                    data[payloadStart + 2] == (byte)'P' &&
                    data[payloadStart + 3] == (byte)'r' &&
                    data[payloadStart + 4] == (byte)'o' &&
                    data[payloadStart + 5] == 0)
                {
                    summary.HasApp6 = true;
                    summary.App6Segments++;
                    ParseRecords(data, payloadStart + 6, payloadLength - 6, summary, 0);
                }

                pos += segmentLength;
            }

            summary.OrientationDataPresent |= summary.CameraOrientationRecords > 0 ||
                                              summary.ImageOrientationRecords > 0 ||
                                              summary.GravityRecords > 0;
        }

        private static void ParseRecords(
            byte[] data, int start, int length, GoProJpegGpmfSummary summary, int depth)
        {
            if (depth > 12 || length < 8) return;
            int pos = start;
            int end = Math.Min(data.Length, start + length);

            while (pos + 8 <= end)
            {
                string tag = Encoding.ASCII.GetString(data, pos, 4);
                if (tag.Any(ch => !(ch == '-' || ch == '_' || ch == ' ' || (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))))
                    break;

                byte format = data[pos + 4];
                int elementSize = data[pos + 5];
                int repeat = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 6, 2));
                int valueLength = elementSize * repeat;
                int valueStart = pos + 8;
                if (valueLength < 0 || valueStart + valueLength > end) break;

                summary.Tags.Add(tag);
                if (format == 0)
                {
                    if (tag == "GEOC") summary.HasGeocCalibration = true;
                    if (tag == "BACK") summary.HasBackLensCalibration = true;
                    if (tag == "FRNT") summary.HasFrontLensCalibration = true;
                    ParseRecords(data, valueStart, valueLength, summary, depth + 1);
                }
                else
                {
                    ProcessTag(data, valueStart, valueLength, format, elementSize, repeat, tag, summary);
                }

                pos = valueStart + ((valueLength + 3) & ~3);
            }
        }

        private static void ProcessTag(
            byte[] data, int offset, int length, byte format, int elementSize, int repeat,
            string tag, GoProJpegGpmfSummary summary)
        {
            switch (tag)
            {
                case "ORDP":
                    string ordp = ReadText(data, offset, length);
                    summary.OrientationDataPresent |= ordp.Contains("Y", StringComparison.OrdinalIgnoreCase) ||
                                                       (length > 0 && data[offset] == 1);
                    break;
                case "OREN":
                    summary.AutoRotation = ReadText(data, offset, length);
                    break;
                case "MTYP":
                    if (length > 0) summary.MediaType = data[offset];
                    break;
                case "CORI":
                    summary.CameraOrientationRecords += Math.Max(1, repeat);
                    if (string.IsNullOrEmpty(summary.CameraOrientationPreview))
                        summary.CameraOrientationPreview = Preview(data, offset, length, format, elementSize, repeat);
                    break;
                case "IORI":
                    summary.ImageOrientationRecords += Math.Max(1, repeat);
                    if (string.IsNullOrEmpty(summary.ImageOrientationPreview))
                        summary.ImageOrientationPreview = Preview(data, offset, length, format, elementSize, repeat);
                    break;
                case "GRAV":
                    summary.GravityRecords += Math.Max(1, repeat);
                    if (string.IsNullOrEmpty(summary.GravityPreview))
                        summary.GravityPreview = Preview(data, offset, length, format, elementSize, repeat);
                    break;
                case "GYRO": summary.GyroRecords += Math.Max(1, repeat); break;
                case "ACCL": summary.AccelerometerRecords += Math.Max(1, repeat); break;
                case "MAGN": summary.MagnetometerRecords += Math.Max(1, repeat); break;
            }
        }

        private static string ReadText(byte[] data, int offset, int length)
        {
            if (length <= 0) return string.Empty;
            return Encoding.ASCII.GetString(data, offset, Math.Min(length, 64)).Trim('\0', ' ', '\t', '\r', '\n');
        }

        private static string Preview(byte[] data, int offset, int length, byte format, int elementSize, int repeat)
        {
            char type = (char)format;
            var values = new List<string>();
            int unit = type switch
            {
                'f' => 4, 'd' => 8, 's' or 'S' => 2, 'l' or 'L' => 4, 'b' or 'B' => 1,
                _ => 0
            };

            if (unit > 0)
            {
                int count = Math.Min(8, length / unit);
                for (int i = 0; i < count; i++)
                {
                    int p = offset + i * unit;
                    switch (type)
                    {
                        case 'f':
                            values.Add(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p, 4))).ToString("G9", System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'd':
                            values.Add(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(p, 8))).ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 's':
                            values.Add(BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(p, 2)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'S':
                            values.Add(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'l':
                            values.Add(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p, 4)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'L':
                            values.Add(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'b':
                            values.Add(unchecked((sbyte)data[p]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case 'B':
                            values.Add(data[p].ToString(System.Globalization.CultureInfo.InvariantCulture));
                            break;
                    }
                }
            }

            string payload = values.Count > 0
                ? "[" + string.Join(", ", values) + "]"
                : "hex=" + Convert.ToHexString(data.AsSpan(offset, Math.Min(length, 24)));
            return $"type={type}; elementSize={elementSize}; repeat={repeat}; {payload}";
        }
    }
}
