using System;
using System.Collections.Generic;
using System.Globalization;

namespace ppiep.Core;

public static class KoreaGeodeticTransform
{
    private enum CrsKind
    {
        Geographic,
        TransverseMercator,
        WebMercator
    }

    private enum DatumKind
    {
        Wgs84,
        Grs80,
        Korean1985Bessel
    }

    private sealed class Ellipsoid
    {
        public readonly double A;
        public readonly double F;
        public readonly double E2;
        public readonly double E;
        public readonly double N;
        public readonly double B;
        public readonly double[] Alpha;
        public readonly double[] Beta;

        public Ellipsoid(double a, double invF)
        {
            A = a;
            F = 1.0 / invF;
            E2 = F * (2.0 - F);
            E = Math.Sqrt(E2);
            N = F / (2.0 - F);
            double n2 = N * N;
            double n3 = n2 * N;
            double n4 = n3 * N;
            double n6 = n4 * n2;
            B = (A / (1.0 + N)) * (1.0 + n2 / 4.0 + n4 / 64.0 + n6 / 256.0);

            Alpha = new[]
            {
                0.0,
                0.5 * N - (2.0 / 3.0) * n2 + (5.0 / 16.0) * n3 + (41.0 / 180.0) * n4,
                (13.0 / 48.0) * n2 - (3.0 / 5.0) * n3 + (557.0 / 1440.0) * n4,
                (61.0 / 240.0) * n3 - (103.0 / 140.0) * n4,
                (49561.0 / 161280.0) * n4,
            };

            Beta = new[]
            {
                0.0,
                0.5 * N - (2.0 / 3.0) * n2 + (37.0 / 96.0) * n3 - (1.0 / 360.0) * n4,
                (1.0 / 48.0) * n2 + (1.0 / 15.0) * n3 - (437.0 / 1440.0) * n4,
                (17.0 / 480.0) * n3 - (37.0 / 840.0) * n4,
                (4397.0 / 161280.0) * n4,
            };
        }
    }

    private sealed class CrsDefinition
    {
        public string Code { get; }
        public string Name { get; }
        public CrsKind Kind { get; }
        public DatumKind Datum { get; }
        public string Unit { get; }
        public double Lat0Deg { get; }
        public double Lon0Deg { get; }
        public double Scale { get; }
        public double FalseEasting { get; }
        public double FalseNorthing { get; }

        public CrsDefinition(
            string code, string name, CrsKind kind, DatumKind datum, string unit,
            double lat0Deg = 0, double lon0Deg = 0, double scale = 1.0,
            double falseEasting = 0, double falseNorthing = 0)
        {
            Code = code;
            Name = name;
            Kind = kind;
            Datum = datum;
            Unit = unit;
            Lat0Deg = lat0Deg;
            Lon0Deg = lon0Deg;
            Scale = scale;
            FalseEasting = falseEasting;
            FalseNorthing = falseNorthing;
        }
    }

    private static readonly Ellipsoid Wgs84Ellipsoid = new(6378137.0, 298.257223563);
    private static readonly Ellipsoid Grs80Ellipsoid = new(6378137.0, 298.257222101);
    private static readonly Ellipsoid Bessel1841Ellipsoid = new(6377397.155, 299.1528128);

    private const double MbDx = -145.907;
    private const double MbDy = 505.034;
    private const double MbDz = 685.756;
    private const double MbRxArcSec = -1.162;
    private const double MbRyArcSec = 2.347;
    private const double MbRzArcSec = 1.592;
    private const double MbScalePpm = 6.342;
    private const double MbPx = -3159521.31;
    private const double MbPy = 4068151.32;
    private const double MbPz = 3748113.85;

    private const double WebMercatorRadius = 6378137.0;
    private const double MaxMercatorLatDeg = 85.0511287798066;

    private static readonly Dictionary<string, CrsDefinition> Registry =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["EPSG:4326"] = new("EPSG:4326", "WGS 84 Geographic", CrsKind.Geographic, DatumKind.Wgs84, "degree"),
            ["EPSG:4737"] = new("EPSG:4737", "Korea 2000 Geographic (GRS80)", CrsKind.Geographic, DatumKind.Grs80, "degree"),
            ["EPSG:3857"] = new("EPSG:3857", "WGS 84 / Pseudo-Mercator", CrsKind.WebMercator, DatumKind.Wgs84, "metre"),
            ["EPSG:5185"] = new("EPSG:5185", "Korea 2000 / West Belt 2010", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 125.0, 1.0, 200000.0, 600000.0),
            ["EPSG:5186"] = new("EPSG:5186", "Korea 2000 / Central Belt 2010", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 127.0, 1.0, 200000.0, 600000.0),
            ["EPSG:5187"] = new("EPSG:5187", "Korea 2000 / East Belt 2010", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 129.0, 1.0, 200000.0, 600000.0),
            ["EPSG:5188"] = new("EPSG:5188", "Korea 2000 / East Sea Belt 2010", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 131.0, 1.0, 200000.0, 600000.0),
            ["EPSG:5181"] = new("EPSG:5181", "Korea 2000 / Central Belt", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 127.0, 1.0, 200000.0, 500000.0),
            ["EPSG:5179"] = new("EPSG:5179", "Korea 2000 / Unified CS (UTM-K)", CrsKind.TransverseMercator, DatumKind.Grs80, "metre", 38.0, 127.5, 0.9996, 1000000.0, 2000000.0),
            ["EPSG:5174"] = new("EPSG:5174", "Korean 1985 / Modified Central Belt", CrsKind.TransverseMercator, DatumKind.Korean1985Bessel, "metre", 38.0, 127.002890277778, 1.0, 200000.0, 500000.0),
        };

    public static IReadOnlyList<string> SupportedCrsCodes { get; } = new[]
    {
        "EPSG:4326", "EPSG:4737", "EPSG:3857",
        "EPSG:5185", "EPSG:5186", "EPSG:5187", "EPSG:5188",
        "EPSG:5181", "EPSG:5179", "EPSG:5174"
    };

    public static string NormalizeCode(string crs)
    {
        if (string.IsNullOrWhiteSpace(crs)) return "";
        string t = crs.Trim().ToUpperInvariant();
        if (t.StartsWith("EPSG", StringComparison.Ordinal) && !t.StartsWith("EPSG:", StringComparison.Ordinal))
        {
            string rest = t.Substring(4).TrimStart(':', ' ', '-');
            if (rest.Length > 0) t = "EPSG:" + rest;
        }
        return Registry.TryGetValue(t, out var def) ? def.Code : t;
    }

    public static bool IsSupported(string crs)
    {
        string norm = NormalizeCode(crs);
        return !string.IsNullOrEmpty(norm) && Registry.ContainsKey(norm);
    }

    public static string ExpectedUnit(string crs)
    {
        string norm = NormalizeCode(crs);
        return Registry.TryGetValue(norm, out var def) ? def.Unit : "";
    }

    public static string Describe(string crs)
    {
        string norm = NormalizeCode(crs);
        return Registry.TryGetValue(norm, out var def) ? $"{def.Code} ({def.Name})" : crs ?? "";
    }

    public static bool TryTransform(
        string sourceCrs, string targetCrs, double x, double y,
        out double outX, out double outY, out string operationSummary, out string error)
    {
        outX = x;
        outY = y;
        operationSummary = "";
        error = "";

        if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
        {
            error = "COORD_NONFINITE: 유한하지 않은 좌표(NaN/Infinity).";
            return false;
        }

        string srcCode = NormalizeCode(sourceCrs);
        string tgtCode = NormalizeCode(targetCrs);
        if (!Registry.TryGetValue(srcCode, out var src))
        {
            error = $"CRS_UNSUPPORTED: '{sourceCrs}' 미지원 좌표계.";
            return false;
        }
        if (!Registry.TryGetValue(tgtCode, out var tgt))
        {
            error = $"CRS_UNSUPPORTED: '{targetCrs}' 미지원 좌표계.";
            return false;
        }

        if (src.Code == tgt.Code)
        {
            operationSummary = $"identity({src.Code})";
            return true;
        }

        if (!ToGeographic(src, x, y, out double lonDeg, out double latDeg, out error))
            return false;

        bool involvesBessel = src.Datum != tgt.Datum &&
            (src.Datum == DatumKind.Korean1985Bessel || tgt.Datum == DatumKind.Korean1985Bessel);
        if (src.Datum != tgt.Datum)
        {
            if (src.Datum == DatumKind.Korean1985Bessel)
            {
                BesselToWgs84(lonDeg, latDeg, out lonDeg, out latDeg);
            }
            if (tgt.Datum == DatumKind.Korean1985Bessel)
            {
                Wgs84ToBessel(lonDeg, latDeg, out lonDeg, out latDeg);
            }
        }

        if (!FromGeographic(tgt, lonDeg, latDeg, out outX, out outY, out error))
            return false;

        string datumStep = involvesBessel ? "Molodensky-Badekas(Bessel<->WGS84)+" : "";
        operationSummary = $"{src.Code}->{tgt.Code}({datumStep}Kruger-TM/Mercator)";
        return true;
    }

    private static Ellipsoid GetEllipsoid(DatumKind datum) => datum switch
    {
        DatumKind.Wgs84 => Wgs84Ellipsoid,
        DatumKind.Grs80 => Grs80Ellipsoid,
        DatumKind.Korean1985Bessel => Bessel1841Ellipsoid,
        _ => Wgs84Ellipsoid,
    };

    private static bool ToGeographic(CrsDefinition src, double x, double y, out double lonDeg, out double latDeg, out string error)
    {
        error = "";
        switch (src.Kind)
        {
            case CrsKind.Geographic:
                lonDeg = x;
                latDeg = y;
                if (latDeg < -90.0 || latDeg > 90.0 || lonDeg < -360.0 || lonDeg > 360.0)
                {
                    error = $"COORD_OUT_OF_RANGE: 위경도 범위 초과({lonDeg}, {latDeg}).";
                    return false;
                }
                return true;

            case CrsKind.WebMercator:
                lonDeg = (x / WebMercatorRadius) * (180.0 / Math.PI);
                latDeg = (2.0 * Math.Atan(Math.Exp(y / WebMercatorRadius)) - Math.PI / 2.0) * (180.0 / Math.PI);
                return true;

            case CrsKind.TransverseMercator:
                TransverseMercatorInverse(
                    GetEllipsoid(src.Datum), src.Lat0Deg, src.Lon0Deg, src.Scale,
                    src.FalseEasting, src.FalseNorthing, x, y, out lonDeg, out latDeg);
                return true;

            default:
                lonDeg = 0;
                latDeg = 0;
                error = "UNSUPPORTED_PROJECTION";
                return false;
        }
    }

    private static bool FromGeographic(CrsDefinition tgt, double lonDeg, double latDeg, out double x, out double y, out string error)
    {
        error = "";
        switch (tgt.Kind)
        {
            case CrsKind.Geographic:
                x = lonDeg;
                y = latDeg;
                return true;

            case CrsKind.WebMercator:
                double clampedLat = Math.Max(-MaxMercatorLatDeg, Math.Min(MaxMercatorLatDeg, latDeg));
                double lonRad = lonDeg * (Math.PI / 180.0);
                double latRad = clampedLat * (Math.PI / 180.0);
                x = WebMercatorRadius * lonRad;
                y = WebMercatorRadius * Math.Log(Math.Tan(Math.PI / 4.0 + latRad / 2.0));
                return true;

            case CrsKind.TransverseMercator:
                TransverseMercatorForward(
                    GetEllipsoid(tgt.Datum), tgt.Lat0Deg, tgt.Lon0Deg, tgt.Scale,
                    tgt.FalseEasting, tgt.FalseNorthing, lonDeg, latDeg, out x, out y);
                return true;

            default:
                x = 0;
                y = 0;
                error = "UNSUPPORTED_PROJECTION";
                return false;
        }
    }

    private static double Asinh(double v) =>
        v >= 0.0 ? Math.Log(v + Math.Sqrt(v * v + 1.0)) : -Math.Log(-v + Math.Sqrt(v * v + 1.0));

    private static double Atanh(double v) => 0.5 * Math.Log((1.0 + v) / (1.0 - v));

    private static double ConformalTauPrime(Ellipsoid el, double phiRad)
    {
        double tanPhi = Math.Tan(phiRad);
        double eSinPhi = el.E * Math.Sin(phiRad);
        double q = Asinh(tanPhi) - el.E * Atanh(eSinPhi);
        return Math.Sinh(q);
    }

    private static double MeridianXi(Ellipsoid el, double phiRad)
    {
        double tauPrime = ConformalTauPrime(el, phiRad);
        double xiPrime = Math.Atan(tauPrime);
        double xi = xiPrime;
        for (int j = 1; j <= 4; j++)
            xi += el.Alpha[j] * Math.Sin(2.0 * j * xiPrime);
        return xi;
    }

    private static void TransverseMercatorForward(
        Ellipsoid el, double lat0Deg, double lon0Deg, double k0, double fe, double fn,
        double lonDeg, double latDeg, out double easting, out double northing)
    {
        const double degToRad = Math.PI / 180.0;
        double phi = latDeg * degToRad;
        double phi0 = lat0Deg * degToRad;
        double dLam = (lonDeg - lon0Deg) * degToRad;
        while (dLam > Math.PI) dLam -= 2.0 * Math.PI;
        while (dLam < -Math.PI) dLam += 2.0 * Math.PI;

        double tauPrime = ConformalTauPrime(el, phi);
        double cosDLam = Math.Cos(dLam);
        double sinDLam = Math.Sin(dLam);

        double xiPrime = Math.Atan2(tauPrime, cosDLam);
        double etaPrime = Asinh(sinDLam / Math.Sqrt(tauPrime * tauPrime + cosDLam * cosDLam));

        double xi = xiPrime;
        double eta = etaPrime;
        for (int j = 1; j <= 4; j++)
        {
            double a = el.Alpha[j];
            double twoJ = 2.0 * j;
            xi += a * Math.Sin(twoJ * xiPrime) * Math.Cosh(twoJ * etaPrime);
            eta += a * Math.Cos(twoJ * xiPrime) * Math.Sinh(twoJ * etaPrime);
        }

        double m0 = el.B * MeridianXi(el, phi0);
        easting = fe + k0 * el.B * eta;
        northing = fn + k0 * (el.B * xi - m0);
    }

    private static void TransverseMercatorInverse(
        Ellipsoid el, double lat0Deg, double lon0Deg, double k0, double fe, double fn,
        double easting, double northing, out double lonDeg, out double latDeg)
    {
        const double degToRad = Math.PI / 180.0;
        const double radToDeg = 180.0 / Math.PI;
        double phi0 = lat0Deg * degToRad;
        double m0 = el.B * MeridianXi(el, phi0);

        double eta = (easting - fe) / (k0 * el.B);
        double xi = (northing - fn + k0 * m0) / (k0 * el.B);

        double xiPrime = xi;
        double etaPrime = eta;
        for (int j = 1; j <= 4; j++)
        {
            double b = el.Beta[j];
            double twoJ = 2.0 * j;
            xiPrime -= b * Math.Sin(twoJ * xi) * Math.Cosh(twoJ * eta);
            etaPrime -= b * Math.Cos(twoJ * xi) * Math.Sinh(twoJ * eta);
        }

        double sinhEta = Math.Sinh(etaPrime);
        double cosXi = Math.Cos(xiPrime);
        double tauPrime = Math.Sin(xiPrime) / Math.Sqrt(sinhEta * sinhEta + cosXi * cosXi);
        double dLam = Math.Atan2(sinhEta, cosXi);

        double q = Asinh(tauPrime);
        double phi = Math.Atan(tauPrime);
        for (int iter = 0; iter < 8; iter++)
        {
            double nextPhi = Math.Atan(Math.Sinh(q + el.E * Atanh(el.E * Math.Sin(phi))));
            if (Math.Abs(nextPhi - phi) < 1e-15)
            {
                phi = nextPhi;
                break;
            }
            phi = nextPhi;
        }

        latDeg = phi * radToDeg;
        lonDeg = lon0Deg + dLam * radToDeg;
    }

    private static void GeodeticToEcef(Ellipsoid el, double lonDeg, double latDeg, double h, out double x, out double y, out double z)
    {
        const double degToRad = Math.PI / 180.0;
        double lon = lonDeg * degToRad;
        double lat = latDeg * degToRad;
        double sinLat = Math.Sin(lat);
        double cosLat = Math.Cos(lat);
        double nu = el.A / Math.Sqrt(1.0 - el.E2 * sinLat * sinLat);
        x = (nu + h) * cosLat * Math.Cos(lon);
        y = (nu + h) * cosLat * Math.Sin(lon);
        z = (nu * (1.0 - el.E2) + h) * sinLat;
    }

    private static void EcefToGeodetic(Ellipsoid el, double x, double y, double z, out double lonDeg, out double latDeg)
    {
        const double radToDeg = 180.0 / Math.PI;
        double p = Math.Sqrt(x * x + y * y);
        double lon = Math.Atan2(y, x);
        double lat = Math.Atan2(z, p * (1.0 - el.E2));
        for (int i = 0; i < 8; i++)
        {
            double sinLat = Math.Sin(lat);
            double nu = el.A / Math.Sqrt(1.0 - el.E2 * sinLat * sinLat);
            double nextLat = Math.Atan2(z + el.E2 * nu * sinLat, p);
            if (Math.Abs(nextLat - lat) < 1e-14)
            {
                lat = nextLat;
                break;
            }
            lat = nextLat;
        }
        lonDeg = lon * radToDeg;
        latDeg = lat * radToDeg;
    }

    private static void BesselToWgs84(double lonDeg, double latDeg, out double outLonDeg, out double outLatDeg)
    {
        GeodeticToEcef(Bessel1841Ellipsoid, lonDeg, latDeg, 0.0, out double x, out double y, out double z);
        const double arcSecToRad = Math.PI / (180.0 * 3600.0);
        double rx = MbRxArcSec * arcSecToRad;
        double ry = MbRyArcSec * arcSecToRad;
        double rz = MbRzArcSec * arcSecToRad;
        double m = 1.0 + MbScalePpm * 1e-6;

        double u = x - MbPx;
        double v = y - MbPy;
        double w = z - MbPz;

        double xw = MbPx + MbDx + m * (u + rz * v - ry * w);
        double yw = MbPy + MbDy + m * (-rz * u + v + rx * w);
        double zw = MbPz + MbDz + m * (ry * u - rx * v + w);

        EcefToGeodetic(Wgs84Ellipsoid, xw, yw, zw, out outLonDeg, out outLatDeg);
    }

    private static void Wgs84ToBessel(double lonDeg, double latDeg, out double outLonDeg, out double outLatDeg)
    {
        GeodeticToEcef(Wgs84Ellipsoid, lonDeg, latDeg, 0.0, out double xw, out double yw, out double zw);
        const double arcSecToRad = Math.PI / (180.0 * 3600.0);
        double rx = MbRxArcSec * arcSecToRad;
        double ry = MbRyArcSec * arcSecToRad;
        double rz = MbRzArcSec * arcSecToRad;
        double m = 1.0 + MbScalePpm * 1e-6;

        double ax = (xw - MbPx - MbDx) / m;
        double ay = (yw - MbPy - MbDy) / m;
        double az = (zw - MbPz - MbDz) / m;

        double c00 = 1.0 + rx * rx;
        double c01 = -rz + rx * ry;
        double c02 = ry + rx * rz;
        double c10 = rz + rx * ry;
        double c11 = 1.0 + ry * ry;
        double c12 = -rx + ry * rz;
        double c20 = -ry + rx * rz;
        double c21 = rx + ry * rz;
        double c22 = 1.0 + rz * rz;
        double det = 1.0 + rx * rx + ry * ry + rz * rz;

        double u = (c00 * ax + c01 * ay + c02 * az) / det;
        double v = (c10 * ax + c11 * ay + c12 * az) / det;
        double w = (c20 * ax + c21 * ay + c22 * az) / det;

        EcefToGeodetic(Bessel1841Ellipsoid, MbPx + u, MbPy + v, MbPz + w, out outLonDeg, out outLatDeg);
    }
}
