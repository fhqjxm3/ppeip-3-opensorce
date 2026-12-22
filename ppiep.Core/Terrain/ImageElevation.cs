using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ElvBandRole { ELEVATION, RGB_TEXTURE, UNKNOWN }
public enum ElvEncoding { RAW_VALUE, SCALE_OFFSET }
public enum ElvMaskPolicy { NONE, SENTINEL_ONLY, MASK_ONLY, BOTH }
public enum ElvZeroFilter { KEEP, ZERO_AS_NODATA }

public sealed record ElvRaster(string AssetId, ElvBandRole Role, int Rows, int Cols,
    double PixelSizeX, double PixelSizeY, double OriginX, double OriginY,
    string Crs, string VerticalDatum, string Dtype);
public sealed record ElvSample(int Row, int Col, double X, double Y, double? Z, string State, string Detail);
public sealed record ElvReject(int Row, int Col, double? RawValue, string Kind, string Detail);
public sealed record ElvLoss(string Target, string Kind, string Detail);
public sealed record ElvResidual(string Kind, string Target, string Detail);

public sealed record ElvRequest(
    string SurfaceId, string ExpectedRevision, string ActualRevision,
    ElvRaster Raster, IReadOnlyList<double?> RawValues,
    ElvEncoding? Encoding, double Scale, double Offset, string Units,
    IReadOnlyList<double> SentinelValues, IReadOnlyList<double> MaskValues,
    ElvMaskPolicy? MaskPolicy, ElvZeroFilter? ZeroFilter,
    string OutputProfile, long MaxSamples, bool CreateConsented, double Epsilon);

public sealed record ElvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ElvSample> Samples,
    IReadOnlyList<ElvReject> Rejected, IReadOnlyList<ElvResidual> Residuals, IReadOnlyList<ElvLoss> Losses,
    int ValidCount, int InvalidCount, int HoleCount, int SampleCount,
    bool RgbNotElevation, bool RawValidityBeforeScaling, bool ZeroFilterAfterConversion,
    bool MaskConflictClassified, bool HolesPreserved, bool CapNotSilent,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ImageElevationEngine
{
    public static ElvResult Run(ElvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<ElvSample>();
        var rejects = new List<ElvReject>();
        var residuals = new List<ElvResidual>();
        var losses = new List<ElvLoss>();
        var raster = req.Raster;
        var raw = req.RawValues ?? new List<double?>();

        if (raster == null || string.IsNullOrWhiteSpace(raster.AssetId))
        { errors.Add("UNSUPPORTED: RasterPackage 없음."); return Refused(steps, errors, losses, residuals); }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: raster revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (raster.Role == ElvBandRole.UNKNOWN)
            errors.Add("BAND_ROLE_UNSPECIFIED: band 역할 미확인 — 표고로 간주하지 않음.");
        if (raster.Role == ElvBandRole.RGB_TEXTURE && req.Encoding == null)
            errors.Add("RGB_NOT_ELEVATION: RGB texture에 선언된 Z decoding 없음 — 표고 변환 거부.");
        if (req.Encoding == null)
            errors.Add("ENCODING_UNSPECIFIED: Z encoding(RAW_VALUE/SCALE_OFFSET) 미명시.");
        if (req.MaskPolicy == null)
            errors.Add("MASK_POLICY_UNSPECIFIED: mask/noData 정책 미명시(명시 profile 필요).");
        if (req.ZeroFilter == null)
            errors.Add("UNSUPPORTED: zero filter 정책 미명시.");
        if (string.IsNullOrWhiteSpace(raster.Crs) || string.IsNullOrWhiteSpace(raster.VerticalDatum))
            errors.Add("GEOREF_UNRESOLVED: band CRS/수직 datum 미확인.");
        if (string.IsNullOrWhiteSpace(req.OutputProfile))
            errors.Add("UNSUPPORTED: output profile 미지정.");
        if (raw.Count == 0) errors.Add("UNSUPPORTED: raster 값 없음.");
        long expectedCells = (long)raster.Rows * raster.Cols;
        if (raw.Count != expectedCells)
            errors.Add($"INVALID_GEOMETRY: 값 개수 {raw.Count} ≠ rows×cols {expectedCells}.");

        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var sentinels = req.SentinelValues ?? new List<double>();
        var masks = req.MaskValues ?? new List<double>();

        bool conflict = sentinels.Count > 0 && masks.Count > 0
            && req.MaskPolicy != ElvMaskPolicy.BOTH && req.MaskPolicy != ElvMaskPolicy.SENTINEL_ONLY
            && req.MaskPolicy != ElvMaskPolicy.MASK_ONLY;
        if (conflict)
            residuals.Add(new ElvResidual("MASK_SENTINEL_UNRESOLVED", "RASTER",
                "sentinel과 mask가 동시에 존재하나 정책 NONE — 분류 UNKNOWN"));

        long cap = req.MaxSamples;
        if (cap > 0 && raw.Count > cap)
        {
            errors.Add($"CAP_EXCEEDED: 표고점 {raw.Count} > 상한 {cap} — 경계/유효 표본 무단 누락 금지.");
            return Refused(steps, errors, losses, residuals);
        }

        int idx = 0;
        for (int r = 0; r < raster.Rows; r++)
            for (int c = 0; c < raster.Cols; c++, idx++)
            {
                double? rv = raw[idx];
                double x = raster.OriginX + (c + 0.5) * raster.PixelSizeX;
                double y = raster.OriginY + (r + 0.5) * raster.PixelSizeY;

                if (!rv.HasValue)
                {
                    rejects.Add(new ElvReject(r, c, null, "RAWDATA_NULL", "raw 값 없음(NoData)"));
                    samples.Add(new ElvSample(r, c, x, y, null, "NODATA", "raw null"));
                    continue;
                }
                double v = rv.Value;
                if (double.IsNaN(v) || double.IsInfinity(v))
                {
                    rejects.Add(new ElvReject(r, c, v, "RAWDATA_NON_FINITE", "NaN/Inf"));
                    samples.Add(new ElvSample(r, c, x, y, null, "NODATA", "non-finite"));
                    continue;
                }
                bool isSentinel = sentinels.Any(s => Math.Abs(s - v) <= eps);
                bool isMask = masks.Any(s => Math.Abs(s - v) <= eps);
                if (conflict && (isSentinel || isMask))
                {
                    rejects.Add(new ElvReject(r, c, v, "MASK_SENTINEL_UNKNOWN", "충돌 미해소 — UNKNOWN 분류"));
                    samples.Add(new ElvSample(r, c, x, y, null, "UNKNOWN", "mask/sentinel 충돌"));
                    continue;
                }
                if (isSentinel && (req.MaskPolicy == ElvMaskPolicy.SENTINEL_ONLY || req.MaskPolicy == ElvMaskPolicy.BOTH))
                {
                    rejects.Add(new ElvReject(r, c, v, "SENTINEL_NODATA", "sentinel 값"));
                    samples.Add(new ElvSample(r, c, x, y, null, "NODATA", "sentinel"));
                    continue;
                }
                if (isMask && (req.MaskPolicy == ElvMaskPolicy.MASK_ONLY || req.MaskPolicy == ElvMaskPolicy.BOTH))
                {
                    rejects.Add(new ElvReject(r, c, v, "MASK_NODATA", "mask 값"));
                    samples.Add(new ElvSample(r, c, x, y, null, "NODATA", "mask"));
                    continue;
                }

                double z = req.Encoding == ElvEncoding.SCALE_OFFSET ? v * req.Scale + req.Offset : v;

                if (z == 0.0 && req.ZeroFilter == ElvZeroFilter.ZERO_AS_NODATA)
                {
                    rejects.Add(new ElvReject(r, c, v, "ZERO_AFTER_CONVERSION", "변환 결과 0 — 정책상 NoData"));
                    samples.Add(new ElvSample(r, c, x, y, null, "NODATA", "zero after conversion"));
                    continue;
                }
                samples.Add(new ElvSample(r, c, x, y, z, "VALID", req.Encoding == ElvEncoding.SCALE_OFFSET
                    ? "raw " + v.ToString("G9", CultureInfo.InvariantCulture) + "→" + z.ToString("G9", CultureInfo.InvariantCulture)
                    : "raw " + v.ToString("G9", CultureInfo.InvariantCulture)));
            }

        int valid = samples.Count(s => s.State == "VALID");
        int invalid = samples.Count - valid;
        int holes = invalid;
        if (valid == 0)
        {
            errors.Add("NO_VALID_SAMPLE: 유효 표고 표본 0건 — 지형 생성 불가.");
            return Refused(steps, errors, losses, residuals);
        }

        steps.Add($"이미지지표면({req.SurfaceId}) · asset '{raster.AssetId}' · role {raster.Role} · {raster.Rows}×{raster.Cols} · dtype {raster.Dtype} · encoding {req.Encoding} · scale {req.Scale:G6}/offset {req.Offset:G6} · units {req.Units} · datum {raster.VerticalDatum} · mask {req.MaskPolicy} · zero {req.ZeroFilter}.");
        steps.Add("**band role·Z encoding/scale/unit/datum 확인** 후 RGB texture는 선언된 검증 decoding 없으면 거부.");
        steps.Add("**raw dtype·mask/sentinel 상태** 확인 후 **raw 유효성 검사를 먼저** 수행(스케일 이전).");
        steps.Add("**finite 및 물리 scale/offset 적용**, **zero filter는 변환 후** 별도 적용.");
        steps.Add("**표고 격자 산출** — 중심 좌표 기반 표본, source hole 보존, 분류 불가는 UNKNOWN으로 표시.");
        steps.Add($"valid {valid} · invalid/hole {holes} · rejects {rejects.Count} · 원본 raster 불변.");

        losses.Add(new ElvLoss("SEMANTICS", "RGB_TEXTURE_NOT_ELEVATION",
            "RGB texture는 선언된 Z decoding 없이는 표고가 아님"));
        losses.Add(new ElvLoss("RASTER", "SOURCE_HOLES_PRESERVED",
            "NoData/hole을 채우지 않고 보존"));
        losses.Add(new ElvLoss("RASTER", "CAP_NOT_SILENT",
            "cap 초과 시 부분 누락 없이 거부"));
        if (conflict) losses.Add(new ElvLoss("RASTER", "MASK_SENTINEL_CONFLICT_UNKNOWN",
            "mask/sentinel 동시 존재·정책 미해소 — UNKNOWN 분류"));

        string commitState = req.CreateConsented
            ? "NOT_APPLIED(elevation create plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-021 이미지지표면 PROVENANCE]");
        prov.AppendLine("rgb_texture_never_elevation_without_decoding=TRUE");
        prov.AppendLine("raw_validity_before_scaling=TRUE");
        prov.AppendLine("mask_sentinel_conflict_unknown_when_unresolved=TRUE");
        prov.AppendLine("zero_filter_applied_after_conversion=TRUE");
        prov.AppendLine("source_holes_preserved=TRUE");
        prov.AppendLine("cap_does_not_silently_drop_samples=TRUE");
        prov.AppendLine("source_raster_unmodified=TRUE");
        prov.AppendLine("write_scope=ELEVATION_SAMPLES_AND_DERIVED_SURFACE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-RASTER-001|TECH-TIN-001|T-11|TER-T01|TER-T02|TER-T04|TER-T05");

        var manifest = "[IMAGEELEV MANIFEST]\nsurface=" + req.SurfaceId + "\nasset=" + raster.AssetId +
            "\nrev=" + req.ActualRevision + "\nrole=" + raster.Role + "\ndtype=" + raster.Dtype +
            "\ngrid=" + raster.Rows + "x" + raster.Cols + "@" + raster.PixelSizeX.ToString("G9", CultureInfo.InvariantCulture) +
            "\norigin=" + raster.OriginX.ToString("G9", CultureInfo.InvariantCulture) + "," + raster.OriginY.ToString("G9", CultureInfo.InvariantCulture) +
            "\ncrs=" + raster.Crs + "\nvdatum=" + raster.VerticalDatum +            "\nunits=" + req.Units + "\noutput_profile=" + req.OutputProfile +
            "\nencoding=" + req.Encoding + "\nscale=" + req.Scale.ToString("G9", CultureInfo.InvariantCulture) +
            "\noffset=" + req.Offset.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmask_policy=" + req.MaskPolicy + "\nzero_filter=" + req.ZeroFilter +
            "\nsamples=" + string.Join(";", samples.Select(s2 => "S" + s2.Row + "," + s2.Col + ":" + s2.State +
                ":" + (s2.Z.HasValue ? s2.Z.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL"))) +
            "\nrejects=" + string.Join(";", rejects.Select(rj => rj.Kind + "@" + rj.Row + "," + rj.Col)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-021 이미지지표면 RECEIPT]\nvalid=" + valid + "\ninvalid=" + invalid +
            "\nholes=" + holes + "\nsamples=" + samples.Count +
            "\nrejected=" + rejects.Count +
            "\nsource_raster_modified=FALSE" +
            "\nwrite_scope=ELEVATION_SAMPLES_AND_DERIVED_SURFACE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_SURFACE_AND_REMOVE_BY_RECEIPT";

        return new ElvResult(steps, errors, samples, rejects, residuals, losses,
            valid, invalid, holes, samples.Count, true, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static ElvResult Refused(List<string> steps, List<string> errors, List<ElvLoss> losses,
        List<ElvResidual> residuals) =>
        new(steps, errors, new List<ElvSample>(), new List<ElvReject>(), residuals, losses,
            0, 0, 0, 0, true, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
