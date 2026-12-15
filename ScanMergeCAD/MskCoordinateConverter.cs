using System;
using System.Collections.Generic;

namespace FrankenPlan
{
    public class MskZonePreset
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double CentralMeridianDeg { get; set; }
        public double FalseEasting { get; set; }
        public double FalseNorthing { get; set; }
        public double ScaleFactor { get; set; } = 1.0;

        // 7 параметров перехода (WGS-84 -> СК-42 / Красовский, ГОСТ 32453-2017 / LandStar)
        public double Dx { get; set; } = -23.57;
        public double Dy { get; set; } = 140.95;
        public double Dz { get; set; } = 79.80;
        public double RxSec { get; set; } = 0.0;
        public double RySec { get; set; } = 0.35;
        public double RzSec { get; set; } = 0.79;
        public double Ppm { get; set; } = 0.22;

        // Локализация в плане (опционально)
        public bool HasPlanCalibration { get; set; }
        public double OriginN { get; set; }
        public double OriginE { get; set; }
        public double ShiftDn { get; set; }
        public double ShiftDe { get; set; }
        public double RotationRad { get; set; }
        public double CalibScale { get; set; } = 1.0;

        public override string ToString() => Name;
        public static List<MskZonePreset> GetPresets() => MskCoordinateConverter.GetPresets();
        public (double lat, double lon) ToWgs84(double x, double y) => MskCoordinateConverter.MskToWgs84(x, y, this);

    }

    public static class MskCoordinateConverter
    {
        // Эллипсоид Красовского (1940)
        private const double KrassA = 6378245.0;
        private const double KrassInvF = 298.3;

        // Эллипсоид WGS-84
        private const double WgsA = 6378137.0;
        private const double WgsInvF = 298.257223563;

        public static List<MskZonePreset> GetPresets()
        {
            // Вращение -000°00'01.035997" в радианах
            double rotVladRad = -(1.0359970063 / 3600.0) * (Math.PI / 180.0);

            return new List<MskZonePreset>
            {
                new MskZonePreset
                {
                    Id = "MSK25_VLAD_PRIN",
                    Name = "МСК-25 Владивосток (PRIN-VLVS, L0=130°43', E0=1300000)",
                    CentralMeridianDeg = 130.0 + 43.0 / 60.0, // 130°43'00" E
                    FalseEasting = 1300000.0,
                    FalseNorthing = -4416586.44,
                    ScaleFactor = 1.0,
                    Dx = -23.57,
                    Dy = 140.95,
                    Dz = 79.80,
                    RxSec = 0.0,
                    RySec = 0.35,
                    RzSec = 0.79,
                    Ppm = 0.22,
                    HasPlanCalibration = true,
                    OriginN = 367554.536199,
                    OriginE = 1404793.978545,
                    ShiftDn = 3.023601,
                    ShiftDe = -0.040385,
                    RotationRad = rotVladRad,
                    CalibScale = 0.9999992114
                },
                new MskZonePreset
                {
                    Id = "MSK25_Z1_STD",
                    Name = "МСК-25 Зона 1 (стандарт Росреестр, L0=132°30')",
                    CentralMeridianDeg = 132.5,
                    FalseEasting = 1300000.0,
                    FalseNorthing = -4416586.44,
                    ScaleFactor = 1.0
                },
                new MskZonePreset
                {
                    Id = "MSK25_Z2_STD",
                    Name = "МСК-25 Зона 2 (стандарт Росреестр, L0=135°30')",
                    CentralMeridianDeg = 135.5,
                    FalseEasting = 2300000.0,
                    FalseNorthing = -4416586.44,
                    ScaleFactor = 1.0
                }
            };
        }

        /// <summary>
        /// Переводит плоские координаты чертежа (cadX = East, cadY = North) из МСК в геодезические WGS-84 (lat, lon).
        /// </summary>
        public static (double lat, double lon) MskToWgs84(double cadX_East, double cadY_North, MskZonePreset preset)
        {
            double east = cadX_East;
            double north = cadY_North;

            // 1. Обратная локализация в плане (если задана для местной сетки)
            if (preset.HasPlanCalibration)
            {
                double dn = north - preset.OriginN - preset.ShiftDn;
                double de = east - preset.OriginE - preset.ShiftDe;
                double invS = 1.0 / preset.CalibScale;
                double cosR = Math.Cos(-preset.RotationRad);
                double sinR = Math.Sin(-preset.RotationRad);

                double dn0 = invS * (dn * cosR - de * sinR);
                double de0 = invS * (dn * sinR + de * cosR);

                north = preset.OriginN + dn0;
                east = preset.OriginE + de0;
            }

            // 2. Обратная проекция Гаусса-Крюгера на эллипсоиде Красовского -> (B_krass, L_krass)
            var (bKrassRad, lKrassRad) = TransverseMercatorInverse(
                east,
                north,
                KrassA,
                KrassInvF,
                preset.CentralMeridianDeg * Math.PI / 180.0,
                preset.FalseEasting,
                preset.FalseNorthing,
                preset.ScaleFactor);

            // 3. Геодезические (B, L, H=0) на Красовском -> прямоугольные геоцентрические (X, Y, Z)
            var (xk, yk, zk) = GeodeticToEcef(bKrassRad, lKrassRad, 0.0, KrassA, KrassInvF);

            // 4. Обратное преобразование Гельмерта (Красовский -> WGS-84)
            // В LandStar параметры заданы для WGS-84 -> Красовский, поэтому при переходе в WGS-84 берём обратный знак
            double m = -preset.Ppm * 1e-6;
            double secToRad = Math.PI / (180.0 * 3600.0);
            double wx = -preset.RxSec * secToRad;
            double wy = -preset.RySec * secToRad;
            double wz = -preset.RzSec * secToRad;

            double dx = -preset.Dx;
            double dy = -preset.Dy;
            double dz = -preset.Dz;

            // Стандартное преобразование по ГОСТ 32453-2017 (Coordinate Frame Rotation)
            double xw = dx + (1.0 + m) * (xk + wz * yk - wy * zk);
            double yw = dy + (1.0 + m) * (-wz * xk + yk + wx * zk);
            double zw = dz + (1.0 + m) * (wy * xk - wx * yk + zk);

            // 5. Прямоугольные WGS-84 -> геодезические широта и долгота WGS-84 (градусы)
            var (latRad, lonRad, _) = EcefToGeodetic(xw, yw, zw, WgsA, WgsInvF);
            return (latRad * 180.0 / Math.PI, lonRad * 180.0 / Math.PI);
        }
        /// <summary>
        /// Обратный перевод геодезических координат WGS-84 (lat, lon) в плоские координаты чертежа (cadX = East, cadY = North).
        /// </summary>
        public static (double cadX, double cadY) Wgs84ToMsk(double latDeg, double lonDeg, MskZonePreset preset)
        {
            double latRad = latDeg * Math.PI / 180.0;
            double lonRad = lonDeg * Math.PI / 180.0;

            // 1. Геодезические WGS-84 -> прямоугольные геоцентрические (X, Y, Z)
            var (xw, yw, zw) = GeodeticToEcef(latRad, lonRad, 0.0, WgsA, WgsInvF);

            // 2. Прямое преобразование Гельмерта (WGS-84 -> Красовский по параметрам контроллера)
            double m = preset.Ppm * 1e-6;
            double secToRad = Math.PI / (180.0 * 3600.0);
            double wx = preset.RxSec * secToRad;
            double wy = preset.RySec * secToRad;
            double wz = preset.RzSec * secToRad;

            double xk = preset.Dx + (1.0 + m) * (xw + wz * yw - wy * zw);
            double yk = preset.Dy + (1.0 + m) * (-wz * xw + yw + wx * zw);
            double zk = preset.Dz + (1.0 + m) * (wy * xw - wx * yw + zw);

            // 3. Прямоугольные Красовский -> геодезические (B_krass, L_krass)
            var (bKrassRad, lKrassRad, _) = EcefToGeodetic(xk, yk, zk, KrassA, KrassInvF);

            // 4. Прямая проекция Гаусса-Крюгера -> (Easting, Northing)
            var (east, north) = TransverseMercatorForward(
                bKrassRad,
                lKrassRad,
                KrassA,
                KrassInvF,
                preset.CentralMeridianDeg * Math.PI / 180.0,
                preset.FalseEasting,
                preset.FalseNorthing,
                preset.ScaleFactor);

            // 5. Прямая локализация в плане (если задана для местной сетки)
            if (preset.HasPlanCalibration)
            {
                double dn0 = north - preset.OriginN;
                double de0 = east - preset.OriginE;
                double cosR = Math.Cos(preset.RotationRad);
                double sinR = Math.Sin(preset.RotationRad);

                double dn = preset.CalibScale * (dn0 * cosR - de0 * sinR);
                double de = preset.CalibScale * (dn0 * sinR + de0 * cosR);

                north = preset.OriginN + preset.ShiftDn + dn;
                east = preset.OriginE + preset.ShiftDe + de;
            }

            return (east, north);
        }

        private static (double easting, double northing) TransverseMercatorForward(
            double latRad, double lonRad,
            double a, double invF,
            double lon0Rad, double fe, double fn, double k0)
        {
            double f = 1.0 / invF;
            double e2 = 2.0 * f - f * f;
            double ePrime2 = e2 / (1.0 - e2);

            double sinLat = Math.Sin(latRad);
            double cosLat = Math.Cos(latRad);
            double tanLat = Math.Tan(latRad);

            double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);
            double t = tanLat * tanLat;
            double c = ePrime2 * cosLat * cosLat;
            double aCoeff = cosLat * (lonRad - lon0Rad);

            double m = a * (
                (1.0 - e2 / 4.0 - 3.0 * e2 * e2 / 64.0 - 5.0 * Math.Pow(e2, 3) / 256.0) * latRad
                - (3.0 * e2 / 8.0 + 3.0 * e2 * e2 / 32.0 + 45.0 * Math.Pow(e2, 3) / 1024.0) * Math.Sin(2.0 * latRad)
                + (15.0 * e2 * e2 / 256.0 + 45.0 * Math.Pow(e2, 3) / 1024.0) * Math.Sin(4.0 * latRad)
                - (35.0 * Math.Pow(e2, 3) / 3072.0) * Math.Sin(6.0 * latRad));

            double easting = fe + k0 * n * (
                aCoeff
                + (1.0 - t + c) * Math.Pow(aCoeff, 3) / 6.0
                + (5.0 - 18.0 * t + t * t + 72.0 * c - 58.0 * ePrime2) * Math.Pow(aCoeff, 5) / 120.0);

            double northing = fn + k0 * (
                m + n * tanLat * (
                    aCoeff * aCoeff / 2.0
                    + (5.0 - t + 9.0 * c + 4.0 * c * c) * Math.Pow(aCoeff, 4) / 24.0
                    + (61.0 - 58.0 * t + t * t + 600.0 * c - 330.0 * ePrime2) * Math.Pow(aCoeff, 6) / 720.0));

            return (easting, northing);
        }


        private static (double latRad, double lonRad) TransverseMercatorInverse(
            double easting, double northing,
            double a, double invF,
            double lon0Rad, double fe, double fn, double k0)
        {
            double f = 1.0 / invF;
            double e2 = 2.0 * f - f * f;
            double ePrime2 = e2 / (1.0 - e2);

            double x = easting - fe;
            double y = northing - fn;

            double m = y / k0;
            double e1 = (1.0 - Math.Sqrt(1.0 - e2)) / (1.0 + Math.Sqrt(1.0 - e2));

            double mu = m / (a * (1.0 - e2 / 4.0 - 3.0 * e2 * e2 / 64.0 - 5.0 * e2 * e2 * e2 / 256.0));

            double j1 = 3.0 * e1 / 2.0 - 27.0 * Math.Pow(e1, 3) / 32.0;
            double j2 = 21.0 * e1 * e1 / 16.0 - 55.0 * Math.Pow(e1, 4) / 32.0;
            double j3 = 151.0 * Math.Pow(e1, 3) / 96.0;
            double j4 = 1097.0 * Math.Pow(e1, 4) / 512.0;

            double fp = mu + j1 * Math.Sin(2.0 * mu) + j2 * Math.Sin(4.0 * mu)
                           + j3 * Math.Sin(6.0 * mu) + j4 * Math.Sin(8.0 * mu);

            double sinFp = Math.Sin(fp);
            double cosFp = Math.Cos(fp);
            double tanFp = Math.Tan(fp);

            double c1 = ePrime2 * cosFp * cosFp;
            double t1 = tanFp * tanFp;
            double r1 = a * (1.0 - e2) / Math.Pow(1.0 - e2 * sinFp * sinFp, 1.5);
            double n1 = a / Math.Sqrt(1.0 - e2 * sinFp * sinFp);
            double d = x / (n1 * k0);

            double q1 = n1 * tanFp / r1;
            double q2 = d * d / 2.0;
            double q3 = (5.0 + 3.0 * t1 + 10.0 * c1 - 4.0 * c1 * c1 - 9.0 * ePrime2) * Math.Pow(d, 4) / 24.0;
            double q4 = (61.0 + 90.0 * t1 + 298.0 * c1 + 45.0 * t1 * t1 - 252.0 * ePrime2 - 3.0 * c1 * c1) * Math.Pow(d, 6) / 720.0;
            double lat = fp - q1 * (q2 - q3 + q4);

            double q5 = d;
            double q6 = (1.0 + 2.0 * t1 + c1) * Math.Pow(d, 3) / 6.0;
            double q7 = (5.0 - 2.0 * c1 + 28.0 * t1 - 3.0 * c1 * c1 + 8.0 * ePrime2 + 24.0 * t1 * t1) * Math.Pow(d, 5) / 120.0;
            double lon = lon0Rad + (q5 - q6 + q7) / cosFp;

            return (lat, lon);
        }

        private static (double x, double y, double z) GeodeticToEcef(double latRad, double lonRad, double h, double a, double invF)
        {
            double f = 1.0 / invF;
            double e2 = 2.0 * f - f * f;
            double sinLat = Math.Sin(latRad);
            double cosLat = Math.Cos(latRad);
            double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);

            double x = (n + h) * cosLat * Math.Cos(lonRad);
            double y = (n + h) * cosLat * Math.Sin(lonRad);
            double z = (n * (1.0 - e2) + h) * sinLat;
            return (x, y, z);
        }

        private static (double latRad, double lonRad, double h) EcefToGeodetic(double x, double y, double z, double a, double invF)
        {
            double f = 1.0 / invF;
            double b = a * (1.0 - f);
            double e2 = 2.0 * f - f * f;
            double ep2 = (a * a - b * b) / (b * b);

            double p = Math.Sqrt(x * x + y * y);
            double th = Math.Atan2(a * z, b * p);
            double lon = Math.Atan2(y, x);
            double lat = Math.Atan2(
                z + ep2 * b * Math.Pow(Math.Sin(th), 3),
                p - e2 * a * Math.Pow(Math.Cos(th), 3));

            double sinLat = Math.Sin(lat);
            double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);
            double h = p / Math.Cos(lat) - n;
            return (lat, lon, h);
        }
    }
}
