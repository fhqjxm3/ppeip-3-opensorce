using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum GpsInputMode { Exif, Explicit }
public enum GpsOrientationPolicy { KeepPixelStorage, RotateRaster }
public enum GpsOrthoPolicy { NotOrtho, OrthoDeclared }

public sealed record GpsCapturePoint(double LatDeg, double LonDeg, double? AltM, string LatRef, string LonRef);
public sealed record ExifGpsResult(bool Present, GpsCapturePoint? Point, int? Orientation, IReadOnlyList<string> Errors);

public sealed record GpsImageRequest(
    string DrawingRevision,
    string ImagePath,
    string ImageHash,
    GpsInputMode Mode,
    ExifGpsResult? Exif,
    GpsCapturePoint? ExplicitPoint,
    string Crs,
    string AxisOrder,
    string Units,
    double AnchorX,
    double AnchorY,
    double Width,
    double Height,
    int DisplayOrientation,
    GpsOrientationPolicy OrientationPolicy,
    GpsOrthoPolicy OrthoPolicy);

public sealed record ImageTransformTrace(string PipelineId, string Status, string Detail);
public sealed record ImageAssetBinding(
    string ImagePath, string ImageHash,
    double AnchorX, double AnchorY, double Width, double Height, double RotationRad,
    GpsCapturePoint? CaptureRaw, string CaptureRole, string FootprintNote,
    string OrthoStatus, ImageTransformTrace Trace, string OrientationNote);

public sealed record GpsImageResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    ImageAssetBinding? Binding,
    string Receipt);

public static class ExifGpsReader
{
    public static ExifGpsResult Read(byte[] jpeg)
    {
        var errors = new List<string>();
        if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            return new ExifGpsResult(false, null, null, new[] { "EXIF_INVALID: JPEG SOI 부재." });
        int pos = 2;
        while (pos + 4 < jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) { pos++; continue; }
            byte marker = jpeg[pos + 1];
            if (marker == 0xD9 || marker == 0xDA) break;
            int len = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            if (len < 2 || pos + 2 + len > jpeg.Length) return new ExifGpsResult(false, null, null, new[] { "EXIF_INVALID: 세그먼트 길이 손상." });
            if (marker == 0xE1 && len >= 8 && jpeg[pos + 4] == (byte)'E' && jpeg[pos + 5] == (byte)'x' && jpeg[pos + 6] == (byte)'i' && jpeg[pos + 7] == (byte)'f' && jpeg[pos + 8] == 0 && jpeg[pos + 9] == 0)
                return ParseTiff(jpeg, pos + 10, len - 8);
            pos += 2 + len;
        }
        return new ExifGpsResult(false, null, null, errors);
    }

    private static ExifGpsResult ParseTiff(byte[] b, int t, int segLen)
    {
        var errors = new List<string>();
        int end = t + segLen;
        if (t + 8 > end) return new ExifGpsResult(false, null, null, new[] { "EXIF_INVALID: TIFF 헤더 부족." });
        bool le = b[t] == (byte)'I' && b[t + 1] == (byte)'I';
        bool be = b[t] == (byte)'M' && b[t + 1] == (byte)'M';
        if (!le && !be) return new ExifGpsResult(false, null, null, new[] { "EXIF_INVALID: TIFF endian 미상." });
        Func<int, ushort> u16 = o => le ? (ushort)(b[o] | (b[o + 1] << 8)) : (ushort)((b[o] << 8) | b[o + 1]);
        Func<int, uint> u32 = o => le ? (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24))
                                      : (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
        if (u16(t + 2) != 42) return new ExifGpsResult(false, null, null, new[] { "EXIF_INVALID: TIFF magic 불일치." });
        int ifd0 = t + (int)u32(t + 4);
        int? orientation = null;
        int gpsIfd = -1;
        if (!ReadIfd0(b, t, end, ifd0, u16, u32, ref orientation, ref gpsIfd, errors))
            return new ExifGpsResult(false, null, orientation, errors);
        if (gpsIfd < 0) return new ExifGpsResult(false, null, orientation, errors);
        int g = t + gpsIfd;
        if (g + 2 > end) { errors.Add("EXIF_INVALID: GPS IFD 경계 초과."); return new ExifGpsResult(false, null, orientation, errors); }
        int n = u16(g);
        string? latRef = null, lonRef = null;
        double[]? lat = null, lon = null;
        double? alt = null;
        for (int i = 0; i < n; i++)
        {
            int e = g + 2 + i * 12;
            if (e + 12 > end) { errors.Add("EXIF_INVALID: GPS 엔트리 경계 초과."); break; }
            ushort tag = u16(e); ushort type = u16(e + 2); uint count = u32(e + 4);
            if (tag == 0x0001 && type == 2 && count >= 1 && count <= 4) latRef = ((char)b[e + 8]).ToString();
            else if (tag == 0x0003 && type == 2 && count >= 1 && count <= 4) lonRef = ((char)b[e + 8]).ToString();
            else if (tag == 0x0002 && type == 5 && count == 3) lat = ReadRationals(b, t, end, (int)u32(e + 8), 3, u32, errors);
            else if (tag == 0x0004 && type == 5 && count == 3) lon = ReadRationals(b, t, end, (int)u32(e + 8), 3, u32, errors);
            else if (tag == 0x0006 && type == 5 && count == 1)
            {
                var a = ReadRationals(b, t, end, (int)u32(e + 8), 1, u32, errors);
                if (a != null) alt = a[0];
            }
        }
        if (errors.Count > 0) return new ExifGpsResult(false, null, orientation, errors);
        if (latRef == null || lonRef == null || lat == null || lon == null)
        { errors.Add("EXIF_INVALID: GPS 필수 태그(LatRef/LonRef/Lat/Lon) 부재."); return new ExifGpsResult(false, null, orientation, errors); }
        if (latRef != "N" && latRef != "S") { errors.Add($"EXIF_INVALID: 위도 hemisphere '{latRef}' — N/S만 허용."); return new ExifGpsResult(false, null, orientation, errors); }
        if (lonRef != "E" && lonRef != "W") { errors.Add($"EXIF_INVALID: 경도 hemisphere '{lonRef}' — E/W만 허용."); return new ExifGpsResult(false, null, orientation, errors); }
        double latDeg = lat[0] + lat[1] / 60.0 + lat[2] / 3600.0;
        double lonDeg = lon[0] + lon[1] / 60.0 + lon[2] / 3600.0;
        if (latRef == "S") latDeg = -latDeg;
        if (lonRef == "W") lonDeg = -lonDeg;
        if (latDeg < -90 || latDeg > 90 || lonDeg < -180 || lonDeg > 180)
        { errors.Add("EXIF_INVALID: GPS 범위 초과."); return new ExifGpsResult(false, null, orientation, errors); }
        return new ExifGpsResult(true, new GpsCapturePoint(latDeg, lonDeg, alt, latRef, lonRef), orientation, Array.Empty<string>());
    }

    private static bool ReadIfd0(byte[] b, int t, int end, int ifd0, Func<int, ushort> u16, Func<int, uint> u32,
        ref int? orientation, ref int gpsIfd, List<string> errors)
    {
        if (ifd0 + 2 > end) { errors.Add("EXIF_INVALID: IFD0 경계 초과."); return false; }
        int n = u16(ifd0);
        for (int i = 0; i < n; i++)
        {
            int e = ifd0 + 2 + i * 12;
            if (e + 12 > end) { errors.Add("EXIF_INVALID: IFD0 엔트리 경계 초과."); return false; }
            ushort tag = u16(e); ushort type = u16(e + 2);
            if (tag == 0x0112 && type == 3) orientation = u16(e + 8);
            else if (tag == 0x8825 && type == 4) gpsIfd = (int)u32(e + 8);
        }
        return true;
    }

    private static double[]? ReadRationals(byte[] b, int t, int end, int off, int count, Func<int, uint> u32, List<string> errors)
    {
        int o = t + off;
        if (o < t || o + count * 8 > end) { errors.Add("EXIF_INVALID: rational 데이터 경계 초과."); return null; }
        var vals = new double[count];
        for (int i = 0; i < count; i++)
        {
            uint num = u32(o + i * 8), den = u32(o + i * 8 + 4);
            if (den == 0) { errors.Add("EXIF_INVALID: rational 분모 0."); return null; }
            vals[i] = (double)num / den;
        }
        return vals;
    }
}

public static class GpsImageEngine
{
    private static string F(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);

    public static GpsImageResult Run(GpsImageRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.DrawingRevision)) errors.Add("REVISION_REQUIRED: 도면 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.ImagePath) || string.IsNullOrWhiteSpace(req.ImageHash)) errors.Add("IMAGE_REF_REQUIRED: JPG 경로+해시 필수.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNKNOWN: CRS 명시 필수(임의 추정 금지).");
        if (req.AxisOrder != "XY" && req.AxisOrder != "YX") errors.Add("AXIS_UNKNOWN: 축 순서 XY/YX 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.Units)) errors.Add("UNIT_REQUIRED: 단위 명시 필수.");
        if (req.Width <= 0 || req.Height <= 0) errors.Add("SIZE_REQUIRED: 배치 폭/높이 양수 명시 필수.");
        if (req.DisplayOrientation < 1 || req.DisplayOrientation > 8) errors.Add("ORIENTATION_INVALID: 표시 orientation 1~8 명시 필수.");
        GpsCapturePoint? capture = null;
        if (req.Mode == GpsInputMode.Exif)
        {
            if (req.Exif == null || !req.Exif.Present || req.Exif.Point == null)
                errors.Add("GPS_MISSING: EXIF GPS 부재 — 명시 입력 모드만(암시 원점 금지).");
            else capture = req.Exif.Point;
        }
        else
        {
            if (req.ExplicitPoint == null) errors.Add("GPS_MISSING: Explicit 모드 명시 좌표 필수(암시 원점 금지).");
            else capture = req.ExplicitPoint;
        }
        if (req.OrthoPolicy == GpsOrthoPolicy.OrthoDeclared)
            errors.Add("NOT_ORTHO: 정사보정 근거 부재 — 촬영점은 footprint/정사보정 근거 아님(정사영상 취급 금지).");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");

        steps.Add($"이미지 {req.ImagePath} (해시 {req.ImageHash.Substring(0, Math.Min(16, req.ImageHash.Length))}…) · revision {req.DrawingRevision}");
        steps.Add($"모드 {req.Mode} · CRS {req.Crs} · 축 {req.AxisOrder} · 단위 {req.Units}");

        ImageTransformTrace trace;
        if (req.Mode == GpsInputMode.Exif)
        {
            trace = new ImageTransformTrace("lc310606-crs", "TRANSFORM_DEFERRED",
                "실 TM 변환 pipeline/grid 부재 — 촬영점 WGS84 원시 보존, 변환 좌표 미산출(ballpark 금지).");
            steps.Add($"촬영점 raw lat={F(capture!.LatDeg)} lon={F(capture.LonDeg)} ({capture.LatRef}/{capture.LonRef}) — 변환 보류(원시 보존).");
        }
        else
        {
            trace = new ImageTransformTrace("explicit-point-v1", "RECORDED",
                "명시 좌표 선언 값 그대로 기록 — 변환 없음(CRS/단위는 선언 기준).");
            steps.Add($"명시 좌표 lat={F(capture!.LatDeg)} lon={F(capture.LonDeg)} — 선언 값 기록(변환 없음).");
        }

        double rotation = 0;
        string orientNote;
        if (req.OrientationPolicy == GpsOrientationPolicy.KeepPixelStorage)
        {
            orientNote = $"표시 orientation {req.DisplayOrientation} 메타데이터만 — 픽셀 저장 불변·회전 없음.";
        }
        else
        {
            switch (req.DisplayOrientation)
            {
                case 1: rotation = 0; orientNote = "RotateRaster: orientation 1 → 회전 0."; break;
                case 3: rotation = Math.PI; orientNote = "RotateRaster: orientation 3 → 180°."; break;
                case 6: rotation = Math.PI / 2; orientNote = "RotateRaster: orientation 6 → 90°(폭/높이 해석 스왑)."; break;
                case 8: rotation = 3 * Math.PI / 2; orientNote = "RotateRaster: orientation 8 → 270°(폭/높이 해석 스왑)."; break;
                default:
                    errors.Add($"ORIENTATION_MIRROR: orientation {req.DisplayOrientation} 미러 계열 — 회전 유도 불가(픽셀 플립 별도).");
                    return Empty(steps, errors, "거절: 미러 orientation.");
            }
        }
        steps.Add(orientNote);

        string footprint = $"footprint=anchor({F(req.AnchorX)},{F(req.AnchorY)})+폭{F(req.Width)}×높이{F(req.Height)} — 촬영점은 origin/footprint 근거 아님.";
        var binding = new ImageAssetBinding(req.ImagePath, req.ImageHash, req.AnchorX, req.AnchorY, req.Width, req.Height,
            rotation, capture, "CAPTURE_POINT_ONLY", footprint, "NOT_ORTHO (일반 이미지 배치)", trace, orientNote);
        steps.Add(footprint);
        steps.Add("capability 확인 후 어댑터 삽입(def.Load 성공 전제) — 실패 시 삽입 없음·자동 재시도 없음.");
        return new GpsImageResult(steps, errors, binding, BuildReceipt(req, capture!, rotation));
    }

    private static GpsImageResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new GpsImageResult(steps, errors, null, "result=REFUSED");
    }

    private static string BuildReceipt(GpsImageRequest req, GpsCapturePoint capture, double rotation)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-244 GPSImage RECEIPT]");
        sb.AppendLine($"revision={req.DrawingRevision}");
        sb.AppendLine($"image={req.ImagePath}");
        sb.AppendLine($"image_hash={req.ImageHash}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"crs={req.Crs} axis={req.AxisOrder} units={req.Units}");
        sb.AppendLine($"capture_raw=({F(capture.LatDeg)},{F(capture.LonDeg)},{(capture.AltM.HasValue ? F(capture.AltM.Value) : "null")}) {capture.LatRef}/{capture.LonRef}");
        sb.AppendLine($"anchor=({F(req.AnchorX)},{F(req.AnchorY)})");
        sb.AppendLine($"size={F(req.Width)}x{F(req.Height)}");
        sb.AppendLine($"rotation_rad={F(rotation)}");
        sb.AppendLine($"orientation_policy={req.OrientationPolicy} display={req.DisplayOrientation}");
        sb.AppendLine("capture_point_never_footprint=TRUE");
        sb.AppendLine("no_implicit_origin=TRUE");
        sb.AppendLine("ortho_treatment=FORBIDDEN (정사보정 근거 부재)");
        sb.AppendLine("no_auto_projection=TRUE");
        sb.AppendLine("insert_after_capability_check=TRUE");
        sb.AppendLine("auto_retry=NONE");
        return sb.ToString();
    }
}